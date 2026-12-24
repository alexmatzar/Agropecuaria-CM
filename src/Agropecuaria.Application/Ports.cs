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
    void Acknowledge(Guid eventId, DateTimeOffset atUtc);
    long PendingCount();
    DateTimeOffset? LastSuccessUtc();
}

public enum DeliveryOutcome { Accepted, Unavailable, Unauthorized, Rejected }
public interface ISyncTransport
{
    bool IsConfigured { get; }
    Task<DeliveryOutcome> ProbeAsync(CancellationToken cancellationToken);
    Task<DeliveryOutcome> SendAsync(SyncEnvelope envelope, CancellationToken cancellationToken);
}

public sealed record SyncRun(bool Healthy, TimeSpan? RetryAfter = null);

// A cycle is serialized even if manually triggered while the background worker is running.
public sealed class SyncCoordinator(IOutbox outbox, ISyncTransport transport, IReplicationStore? replica = null)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private string state = "Starting";
    private string? errorCode;
    private long? members;
    // A role change or a revocation is noticed by the ordinary pull, so the operator session needs no polling of its own.
    public SyncSignal MembersChanged { get; } = new();

    public SyncStatus Status => new(Volatile.Read(ref state), outbox.PendingCount(),
        outbox.LastSuccessUtc(), Volatile.Read(ref errorCode));

    public async Task<SyncRun> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!transport.IsConfigured) { Set(replica?.EnrollmentPending() == true ? "AttentionRequired" : "NotConfigured", replica?.EnrollmentPending() == true ? "enrollment_pending" : null); return new(true); }
            Set("Syncing", null);
            var reachable = await transport.ProbeAsync(cancellationToken);
            if (reachable != DeliveryOutcome.Accepted) return Stop(reachable);
            // Finishing a recovery comparison queues events, so look at the outbox again after pulling.
            do
            {
                var outcome = await DrainAsync(cancellationToken);
                if (outcome != DeliveryOutcome.Accepted) return Stop(outcome);
                if (transport is IChangeTransport changes && replica != null) await CatchUpAsync(changes, replica, cancellationToken);
            }
            while (outbox.ReadPending(1).Count > 0);
            Set(outbox.PendingCount() == 0 ? "UpToDate" : replica?.IsReady() == false ? "Restoring" : "Pending", null);
            return new(true);
        }
        catch (CloudUnavailable ex) { Set("Offline", ex.Code); return new(false, ex.RetryAfter); }
        catch (CloudIdentityRejected) { return Stop(DeliveryOutcome.Unauthorized); }
        catch (ReplicationRejected) { return Stop(DeliveryOutcome.Rejected); }
        catch (Exception ex) when (ex is Agropecuaria.Domain.RuleViolation or Agropecuaria.Domain.OperationConflict or System.Text.Json.JsonException or OverflowException)
        { MembersChanged.Raise(); Set("AttentionRequired", "integrity_error"); return new(false); } // Received data contradicts the local ledger.
        finally { gate.Release(); }
    }

    // Preserve per-device ordering; stop at the first failed event.
    private async Task<DeliveryOutcome> DrainAsync(CancellationToken ct)
    {
        while (outbox.ReadPending(100) is { Count: > 0 } batch)
        {
            foreach (var envelope in batch)
            {
                var outcome = await transport.SendAsync(envelope, ct);
                if (outcome != DeliveryOutcome.Accepted) return outcome;
                outbox.Acknowledge(envelope.EventId, DateTimeOffset.UtcNow);
            }
        }
        return DeliveryOutcome.Accepted;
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

    private SyncRun Stop(DeliveryOutcome outcome)
    {
        if (outcome == DeliveryOutcome.Unauthorized && transport is IChangeTransport) replica?.SuspendWrites();
        // No pull follows a rejected event, and a deactivated operator is one reason to reject it.
        if (outcome == DeliveryOutcome.Rejected) MembersChanged.Raise();
        Set(outcome == DeliveryOutcome.Unavailable ? "Offline" : "AttentionRequired", outcome switch
        {
            DeliveryOutcome.Unauthorized => "device_revoked", DeliveryOutcome.Unavailable => CloudUnavailable.Authority, _ => "sync_rejected"
        });
        return new(false);
    }

    private void Set(string next, string? error)
    {
        Volatile.Write(ref errorCode, error);
        Volatile.Write(ref state, next);
    }
}
