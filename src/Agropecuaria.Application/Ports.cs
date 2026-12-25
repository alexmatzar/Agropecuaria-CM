using Agropecuaria.Contracts;

namespace Agropecuaria.Application;

public sealed record InstallationIdentity(Guid TenantId, Guid StoreId, Guid DeviceId, string Currency);

public interface IPosStore
{
    void Initialize();
    InventoryDocument RecordInventory(InventoryRequest request, OperatorIdentity actor);
    IReadOnlyList<InventoryDocument> ListInventory(OperatorIdentity actor, int limit = 100);
    ProductView CreateProduct(CreateProductRequest request, OperatorIdentity? actor = null);
    IReadOnlyList<ProductView> ListProducts();
    SaleQuote QuoteSale(QuoteSaleRequest request, OperatorIdentity actor);
    SaleDetails SaleDetails(Guid saleId, OperatorIdentity actor);
    ReturnQuote QuoteReturn(Guid saleId, List<ReturnItem> lines, OperatorIdentity actor);
    SaleAdjustment AdjustSale(Guid saleId, SaleAdjustmentRequest request, OperatorIdentity actor, bool voidSale);
    SaleResult CompleteSale(CreateSaleRequest request, OperatorIdentity actor);
    CashEntry OpenShift(OpenShiftRequest request, OperatorIdentity actor);
    CashEntry CountCash(CashCountRequest request, OperatorIdentity actor, bool close);
    CashEntry MoveCash(CashMovementRequest request, OperatorIdentity actor);
    CashHistory CashHistory(OperatorIdentity actor);
    IReadOnlyList<CashEntry> CashEntries(Guid shiftId, long afterRevision, OperatorIdentity actor);
}

public interface IOutbox
{
    IReadOnlyList<SyncEnvelope> ReadPending(int limit);
    void Acknowledge(Guid eventId, DateTimeOffset atUtc, string? review = null);
    // The center keeps it, or refused it, and it is still pending here. Only Acknowledge ends that.
    void Hold(Guid eventId, string state, string? code);
    // Pending events that the center has never received.
    IReadOnlyList<SyncEnvelope> ReadUnreceived(int limit);
    long PendingCount();
    (long Held, DateTimeOffset? OldestPendingUtc) PendingReview();
    DateTimeOffset? LastSuccessUtc();
}

public enum DeliveryOutcome { Accepted, Unavailable, Unauthorized, Rejected, Held }
// Review is the state that the center gave to the event, when it went through a review.
public sealed record Delivery(DeliveryOutcome Outcome, string? Code = null, string? Review = null);
public interface ISyncTransport
{
    bool IsConfigured { get; }
    Task<DeliveryOutcome> ProbeAsync(CancellationToken cancellationToken);
    Task<DeliveryOutcome> SendAsync(SyncEnvelope envelope, CancellationToken cancellationToken);
    async Task<Delivery> DeliverAsync(SyncEnvelope envelope, CancellationToken cancellationToken) => new(await SendAsync(envelope, cancellationToken));
}

// Advanced: this cycle delivered something before it stopped, so the next wait starts short again.
public sealed record SyncRun(bool Healthy, TimeSpan? RetryAfter = null, bool Advanced = false);

// A cycle is serialized even if manually triggered while the background worker is running.
public sealed class SyncCoordinator(IOutbox outbox, ISyncTransport transport, IReplicationStore? replica = null)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private string state = "Starting";
    private string? errorCode;
    private long? members;
    private int failed;
    private bool advanced;
    // A role change or a revocation is noticed by the ordinary pull, so the operator session needs no polling of its own.
    public SyncSignal MembersChanged { get; } = new();

    public SyncStatus Status => new(Volatile.Read(ref state), outbox.PendingCount(),
        outbox.LastSuccessUtc(), Volatile.Read(ref errorCode));
    public SyncHealth Health()
    {
        var (held, oldest) = outbox.PendingReview();
        return new(Status, held, oldest, Volatile.Read(ref failed));
    }

    public async Task<SyncRun> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        var run = await CycleAsync(cancellationToken) with { Advanced = advanced };
        if (run.Healthy) Volatile.Write(ref failed, 0); else Interlocked.Increment(ref failed);
        return run;
    }

    private async Task<SyncRun> CycleAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            advanced = false;
            if (!transport.IsConfigured) { Set(replica?.EnrollmentPending() == true ? "AttentionRequired" : "NotConfigured", replica?.EnrollmentPending() == true ? "enrollment_pending" : null); return new(true); }
            Set("Syncing", null);
            var reachable = await transport.ProbeAsync(cancellationToken);
            if (reachable != DeliveryOutcome.Accepted) return Stop(new(reachable));
            Delivery sent;
            // Finishing a recovery comparison queues events, so look at the outbox again after pulling.
            do
            {
                sent = await DrainAsync(cancellationToken);
                if (sent.Outcome is not (DeliveryOutcome.Accepted or DeliveryOutcome.Held)) return Stop(sent);
                if (transport is IChangeTransport changes && replica != null) await CatchUpAsync(changes, replica, cancellationToken);
            }
            while (sent.Outcome != DeliveryOutcome.Held && outbox.ReadPending(1).Count > 0);
            // A person must decide. The store keeps selling and the ordinary pace is enough to notice the decision.
            if (sent.Outcome == DeliveryOutcome.Held) { Set("AttentionRequired", sent.Code); return new(true); }
            Set(outbox.PendingCount() == 0 ? "UpToDate" : replica?.IsReady() == false ? "Restoring" : "Pending", null);
            return new(true);
        }
        catch (CloudUnavailable ex) { Set("Offline", ex.Code); return new(false, ex.RetryAfter); }
        catch (CloudIdentityRejected ex) { return Stop(new(DeliveryOutcome.Unauthorized, ex.Code)); }
        catch (ReplicationRejected) { return Stop(new(DeliveryOutcome.Rejected)); }
        catch (Exception ex) when (ex is Agropecuaria.Domain.RuleViolation or Agropecuaria.Domain.OperationConflict or System.Text.Json.JsonException or OverflowException)
        { MembersChanged.Raise(); Set("AttentionRequired", "integrity_error"); return new(false); } // Received data contradicts the local ledger.
        finally { gate.Release(); }
    }

    // Preserve per-device ordering; stop at the first failed event.
    private async Task<Delivery> DrainAsync(CancellationToken ct)
    {
        while (outbox.ReadPending(100) is { Count: > 0 } batch)
        {
            foreach (var envelope in batch)
            {
                var sent = await transport.DeliverAsync(envelope, ct);
                if (sent.Outcome == DeliveryOutcome.Accepted) { outbox.Acknowledge(envelope.EventId, DateTimeOffset.UtcNow, sent.Review); advanced = true; continue; }
                if (sent.Code != null && sent.Outcome is DeliveryOutcome.Held or DeliveryOutcome.Rejected) outbox.Hold(envelope.EventId, sent.Review ?? ReviewStates.Blocked, sent.Code);
                return sent.Outcome == DeliveryOutcome.Held ? await SubmitRestAsync(ct) ?? sent : sent;
            }
        }
        return new(DeliveryOutcome.Accepted);
    }

    // The first event waits for a person. The center receives the ones behind it once, so that person sees the whole queue
    // and the sales survive the loss of this terminal. Later cycles only ask again about the first.
    private async Task<Delivery?> SubmitRestAsync(CancellationToken ct)
    {
        while (outbox.ReadUnreceived(100) is { Count: > 0 } batch)
            foreach (var envelope in batch)
            {
                var sent = await transport.DeliverAsync(envelope, ct);
                // Accepted means that the decision arrived in between. The next cycle acknowledges everything in order.
                if (sent.Outcome == DeliveryOutcome.Accepted) return null;
                if (sent.Outcome != DeliveryOutcome.Held) return sent;
                outbox.Hold(envelope.EventId, sent.Review!, sent.Code); advanced = true;
            }
        return null;
    }

    private async Task CatchUpAsync(IChangeTransport changes, IReplicationStore store, CancellationToken ct)
    {
        var cursor = store.CloudCursor();
        while (true)
        {
            var page = await changes.PullAsync(cursor, ct);
            store.ApplyPage(page);
            if (page.MembersVersion != members) { members = page.MembersVersion; MembersChanged.Raise(); }
            if (page.ThroughCursor == page.HeadCursor) return;
            var next = store.CloudCursor();
            if (next <= cursor) throw new ReplicationRejected(); // Never spin on a server that does not advance.
            cursor = next;
            if (!store.IsReady()) Set("Restoring", null);
        }
    }

    private SyncRun Stop(Delivery sent)
    {
        var outcome = sent.Outcome;
        if (outcome == DeliveryOutcome.Unauthorized && transport is IChangeTransport) replica?.SuspendWrites();
        // No pull follows a rejected event, and a deactivated operator is one reason to reject it.
        if (outcome == DeliveryOutcome.Rejected) MembersChanged.Raise();
        Set(outcome == DeliveryOutcome.Unavailable ? "Offline" : "AttentionRequired", outcome switch
        {
            DeliveryOutcome.Unauthorized => sent.Code == SyncCodes.WriterReplaced ? sent.Code : SyncCodes.DeviceRevoked,
            DeliveryOutcome.Unavailable => CloudUnavailable.Authority, _ => sent.Code ?? "sync_rejected"
        });
        return new(false);
    }

    private void Set(string next, string? error)
    {
        Volatile.Write(ref errorCode, error);
        Volatile.Write(ref state, next);
    }
}
