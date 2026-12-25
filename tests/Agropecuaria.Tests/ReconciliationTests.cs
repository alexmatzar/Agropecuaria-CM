using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Npgsql;
using Xunit;

namespace Agropecuaria.Tests;

// ADR 006, group A: what happens to the events of somebody who lost a permission while the terminal was offline.
[Trait("Category", "Supabase")]
public sealed class ReconciliationTests : IDisposable
{
    private readonly Shop shop = new();
    public void Dispose() => shop.Dispose();

    // An open drawer already in the center, then "count" cash sales of Q5.00 without a connection.
    private async Task<(Membership Staff, OperatorIdentity Cashier, Guid Shift, ProductView Product, List<SaleResult> Sales)> OfflineSales(int count, int limit = 0, DiscountPlan? discount = null)
    {
        var staff = shop.Staff("cashier", limit: limit); var product = shop.Product(); var cashier = shop.Login(staff);
        var shift = shop.Store.OpenShift(new(Guid.NewGuid(), 5000), cashier).OperationId;
        await shop.Sync.RunOnceAsync(); Assert.Equal("UpToDate", shop.Sync.Status.State);
        shop.Network.Down = true;
        var sales = Enumerable.Range(0, count).Select(_ => shop.Sell(cashier, shift, product, payment: new(1000), discount: discount)).ToList();
        await shop.Sync.RunOnceAsync(); Assert.Equal("Offline", shop.Sync.Status.State);
        shop.Network.Down = false;
        return (staff, cashier, shift, product, sales);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    public async Task SalesOfARevokedCashierAreKeptShownAndAppliedOnlyAfterADecisionOnEachOne(int count)
    {
        var (staff, _, _, product, sales) = await OfflineSales(count);
        shop.Change(staff, "Cashier", active: false);
        await shop.Sync.RunOnceAsync();

        // Received is not accepted: nothing in the books, nothing acknowledged, nothing lost.
        Assert.Equal(("AttentionRequired", SyncCodes.OperatorRevoked, (long)count), (shop.Sync.Status.State, shop.Sync.Status.ErrorCode, shop.Sync.Status.PendingCount));
        Assert.Equal(0, shop.Count("cloud_sales")); Assert.Equal(2, shop.Count("cloud_events"));
        Assert.Equal(500_000_000, shop.Central<long>("SELECT stock_base FROM cloud_products WHERE {here}"));
        var held = shop.Reviews();
        Assert.Equal(count, held.Count);
        Assert.All(held, r => Assert.Equal((ReviewStates.RequiresReview, SyncCodes.OperatorRevoked, (Guid?)staff.Id, 500L, true), (r.State, r.Code, r.OperatorId, r.AmountMinor, r.FromActiveWriter)));
        Assert.Equal(sales.Select(s => (Guid?)s.SaleId), held.Select(r => r.SaleId));
        Assert.All(held, r => { Assert.Equal(1000, r.Payment!.CashTenderedMinor); Assert.Equal(product.Id, Assert.Single(r.Products).ProductId); Assert.NotNull(r.OperatorChangedAtUtc); });
        Assert.Null(held[0].DependsOnEventId); Assert.Equal(count - 1, held[0].Blocks);
        if (count > 1) Assert.Equal(held[0].EventId, held[1].DependsOnEventId);
        Assert.All(shop.Store.SyncOperations(shop.Login(shop.Owner)).Where(o => o.Kind == CashLedger.Paid), o => Assert.Equal(ReviewStates.RequiresReview, o.State));

        // The queue is not sent again and again while it waits.
        shop.Network.Requests = 0;
        for (var i = 0; i < 3; i++) await shop.Sync.RunOnceAsync();
        Assert.Equal(6, shop.Network.Requests);
        Assert.Equal(count, shop.Store.PendingCount());

        // Only what the administrator names is applied.
        if (count > 1)
        {
            var one = Assert.Single(shop.Decide(ReviewActions.Regularize, [held[0].EventId]));
            Assert.Equal(ReviewStates.Regularized, one.State);
            Assert.Equal(1, shop.Count("cloud_sales"));
            Assert.Equal(count - 1, shop.Reviews().Count);
        }
        var rest = shop.Reviews().Select(r => r.EventId).ToList();
        Assert.All(shop.Decide(ReviewActions.Regularize, rest), r => Assert.Equal(ReviewStates.Regularized, r.State));
        await shop.Sync.RunOnceAsync();
        Assert.Equal(("UpToDate", 0L), (shop.Sync.Status.State, shop.Sync.Status.PendingCount));
        shop.AssertSameBooks();
        Assert.Equal(count, shop.Count("cloud_sales"));
        // Independent arithmetic: count pounds at Q5.00 leave the shelf and Q5.00 each stay in the drawer.
        Assert.Equal(500_000_000 - count * 1_000_000L, shop.Central<long>("SELECT stock_base FROM cloud_products WHERE {here}"));
        Assert.Equal(5000 + count * 500L, shop.Central<long>("SELECT (entry_json->'Shift'->>'ExpectedMinor')::bigint FROM cloud_cash_entries WHERE {here} ORDER BY revision DESC LIMIT 1"));

        // The author never changes, and the decision is a separate record of another person.
        Assert.Equal(count, shop.Count("cloud_sales", $"operator_id='{staff.Id}'"));
        foreach (var item in shop.Reviews(all: true))
        {
            Assert.Equal(new[] { "Received", ReviewActions.Regularize, "Applied" }, item.History.Select(h => h.Action));
            var decision = item.History[1];
            Assert.Equal((shop.Owner.Id, Shop.Reason, staff.Id), (decision.ActorId!.Value, decision.Reason, item.OperatorId!.Value));
        }
        Assert.All(shop.Store.SyncOperations(shop.Login(shop.Owner)).Where(o => o.Kind == CashLedger.Paid), o => Assert.Equal(ReviewStates.Regularized, o.State));
    }

    [Fact]
    public async Task ChangedRoleAndReducedDiscountLimitAreDifferentReasonsAndNeverChangeThePrice()
    {
        var plan = new DiscountPlan("Cliente frecuente", new(BasisPoints: 1000));
        var (staff, cashier, shift, product, _) = await OfflineSales(1, limit: 1000, discount: plan);
        shop.Sell(cashier, shift, product);
        shop.Change(staff, "Cashier", true, 500);
        await shop.Sync.RunOnceAsync();
        var items = shop.Reviews();
        Assert.Equal([SyncCodes.DiscountLimit, null], items.Select(i => i.Code)); // The sale without a discount only waits.
        Assert.Equal([ReviewStates.RequiresReview, ReviewStates.Waiting], items.Select(i => i.State));
        Assert.Equal(SyncCodes.AlreadyResolved, Assert.Throws<OperationConflict>(() => shop.Decide(ReviewActions.Regularize, [items[1].EventId])).Code);

        shop.Change(staff, "Viewer", true);
        var both = shop.Decide(ReviewActions.Regularize, [items[0].EventId]);
        Assert.Equal(ReviewStates.Regularized, Assert.Single(both).State);
        var second = Assert.Single(shop.Reviews()); // The queue moved, and the second sale met the new role.
        Assert.Equal((ReviewStates.RequiresReview, SyncCodes.RoleChanged), (second.State, second.Code));
        shop.Decide(ReviewActions.Regularize, [second.EventId]);
        await shop.Sync.RunOnceAsync(); shop.AssertSameBooks();
        Assert.Equal(50, shop.Central<long>("SELECT sum(discount_minor)::bigint FROM cloud_sales WHERE {here}"));
        Assert.Equal(950, shop.Central<long>("SELECT sum(total_minor)::bigint FROM cloud_sales WHERE {here}"));
    }

    [Fact]
    public async Task ASaleMadeAfterTheRevocationWasUnknownOfflineIsReviewedLikeTheOthers()
    {
        var (staff, cashier, shift, product, _) = await OfflineSales(1);
        shop.Change(staff, "Cashier", active: false);
        await Task.Delay(20);
        shop.Sell(cashier, shift, product); // The terminal is still offline and holds a valid grant.
        await shop.Sync.RunOnceAsync();
        var items = shop.Reviews();
        Assert.Equal(2, items.Count); Assert.All(items, i => Assert.Equal(ReviewStates.RequiresReview, i.State));
        // The administrator sees both clocks. The one declared by the terminal decided nothing.
        Assert.True(items[0].DeclaredAtUtc < items[0].OperatorChangedAtUtc && items[1].DeclaredAtUtc > items[1].OperatorChangedAtUtc);
    }

    [Fact]
    public async Task OnlyAnActiveAdministratorOfTheSameStoreCanReadOrDecide()
    {
        var (staff, _, _, _, _) = await OfflineSales(1); shop.Change(staff, "Cashier", active: false);
        var second = shop.Staff("second-admin", "Admin"); var cashier = shop.Staff("other-cashier");
        await shop.Sync.RunOnceAsync();
        var id = Assert.Single(shop.Reviews()).EventId;
        using var sibling = new Shop("sibling", shop.Database, shop.Owner.TenantId); using var foreign = new Shop("foreign", shop.Database);
        foreach (var intruder in new[] { cashier, staff, shop.Change(second, "Viewer", true) })
        {
            Assert.Throws<AccessDenied>(() => shop.Decide(ReviewActions.Regularize, [id], admin: intruder));
            Assert.Throws<AccessDenied>(() => shop.Reviews(admin: intruder));
        }
        foreach (var other in new[] { sibling, foreign })
        {
            Assert.Empty(other.Reviews(all: true));
            Assert.Throws<RuleViolation>(() => other.Decide(ReviewActions.Regularize, [id]));
            // A valid administrator who writes the scope of another store in the request.
            Assert.Throws<AccessDenied>(() => shop.Decide(ReviewActions.Regularize, [id], admin: other.Owner with { TenantId = shop.Owner.TenantId, StoreId = shop.Owner.StoreId }));
        }
        Assert.Equal(ReviewStates.RequiresReview, Assert.Single(shop.Reviews()).State);
        Assert.Equal(0, shop.Count("cloud_sales"));
        // Another store of the same business keeps working while this one waits.
        var admin = sibling.Login(sibling.Owner); var product = sibling.Product();
        sibling.Sell(admin, sibling.Store.OpenShift(new(Guid.NewGuid(), 0), admin).OperationId, product);
        await sibling.Sync.RunOnceAsync(); Assert.Equal("UpToDate", sibling.Sync.Status.State); sibling.AssertSameBooks();
    }

    [Fact]
    public async Task TwoAdministratorsAtTheSameTimeProduceOneDecisionAndOneEffect()
    {
        var (staff, _, _, _, _) = await OfflineSales(5); shop.Change(staff, "Cashier", active: false);
        var second = shop.Staff("second-admin", "Admin"); await shop.Sync.RunOnceAsync();
        var ids = shop.Reviews().Select(r => r.EventId).ToList();
        using var start = new Barrier(8);
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            try { shop.Decide(i % 2 == 0 ? ReviewActions.Regularize : ReviewActions.Contest, ids, admin: i % 2 == 0 ? shop.Owner : second); return null; }
            catch (OperationConflict ex) { return ex.Code; }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
        Assert.Single(outcomes, o => o == null); Assert.Equal(7, outcomes.Count(o => o == SyncCodes.AlreadyResolved));
        Assert.Equal(5, shop.Count("cloud_sales"));
        Assert.Equal(5, shop.Count("cloud_review_steps", "actor_id IS NOT NULL"));
        Assert.Single(shop.Reviews(all: true).Select(r => r.State).Distinct());
        await shop.Sync.RunOnceAsync(); shop.AssertSameBooks();
    }

    [Fact]
    public async Task RepeatedDecisionReturnsTheSameResultAndAReusedOperationIsAConflict()
    {
        var (staff, _, _, _, _) = await OfflineSales(2); shop.Change(staff, "Cashier", active: false); await shop.Sync.RunOnceAsync();
        var ids = shop.Reviews().Select(r => r.EventId).ToList(); var operation = Guid.NewGuid();
        var second = shop.Staff("second-admin", "Admin");
        var first = shop.Decide(ReviewActions.Regularize, ids, operation); // The answer never arrives and the administrator retries.
        var again = shop.Decide(ReviewActions.Regularize, Enumerable.Reverse(ids), operation);
        Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(again));
        Assert.Equal(2, shop.Count("cloud_sales")); Assert.Equal(2, shop.Count("cloud_review_steps", $"operation_id='{operation}'"));
        foreach (var attempt in new Action[]
        {
            () => shop.Decide(ReviewActions.Contest, ids, operation), () => shop.Decide(ReviewActions.Regularize, [ids[0]], operation),
            () => shop.Decide(ReviewActions.Regularize, ids, operation, reason: "Otro motivo distinto"), () => shop.Decide(ReviewActions.Regularize, ids, operation, admin: second)
        }) Assert.Equal(SyncCodes.ContentMismatch, Assert.Throws<OperationConflict>(attempt).Code);
        // The attempts without effect leave a trace too, with who tried and with the operation that relates them.
        string Tried(string action) => $"action='{action}' AND operation_id='{operation}' AND actor_uid='{(action == "ReviewRefused" ? second : shop.Owner).Uid}'";
        Assert.Equal(1, shop.Count("cloud_account_audit", Tried("ReviewRegularize"))); Assert.Equal(1, shop.Count("cloud_account_audit", Tried("ReviewRepeated")));
        Assert.Equal(1, shop.Count("cloud_account_audit", Tried("ReviewRefused"))); Assert.Equal(4, shop.Count("cloud_account_audit", "action='ReviewRefused'"));
        foreach (var reason in new[] { "", "   ", "no", "línea\nfalsa", new string('x', 201) })
            Assert.Throws<RuleViolation>(() => shop.Decide(ReviewActions.Examine, ids, reason: reason));
        // More would take longer than the terminal waits for the answer.
        Assert.Contains("1 a 100", Assert.Throws<RuleViolation>(() => shop.Decide(ReviewActions.Examine, Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()))).Message);
        await shop.Sync.RunOnceAsync(); shop.AssertSameBooks();
    }

    [Fact]
    public async Task ASaleAlreadyAcceptedIsAcknowledgedAgainEvenIfItsCashierWasRevokedMeanwhile()
    {
        var (staff, cashier, shift, product, _) = await OfflineSales(1);
        shop.Network.LoseAnswers = 1; await shop.Sync.RunOnceAsync();
        Assert.Equal(("Offline", 1L), (shop.Sync.Status.State, shop.Sync.Status.PendingCount));
        Assert.Equal(1, shop.Count("cloud_sales"));
        shop.Change(staff, "Cashier", active: false);
        var sent = Assert.Single(shop.Store.ReadPending(10));
        Assert.True(shop.Cloud.Submit(shop.Network.Actor, sent).Duplicate);
        Assert.Equal(SyncCodes.ContentMismatch, Assert.Throws<OperationConflict>(() => shop.Cloud.Submit(shop.Network.Actor, sent with { Payload = sent.Payload.Replace("500", "501", StringComparison.Ordinal) })).Code);
        shop.Restart(); await shop.Sync.RunOnceAsync();
        Assert.Equal(("UpToDate", 0L), (shop.Sync.Status.State, shop.Sync.Status.PendingCount));
        Assert.Empty(shop.Reviews(all: true)); shop.AssertSameBooks();
        shop.Sell(cashier, shift, product); await shop.Sync.RunOnceAsync(); // A new sale is a different question.
        Assert.Equal(ReviewStates.RequiresReview, Assert.Single(shop.Reviews()).State);
    }

    [Fact]
    public async Task HeldContentCannotBeReplacedAndAnInvalidBalanceCannotBeApproved()
    {
        var (staff, _, _, _, _) = await OfflineSales(2); shop.Change(staff, "Cashier", active: false);
        var pending = shop.Store.ReadPending(10); var actor = shop.Network.Actor;
        Assert.Equal(SyncCodes.SequenceConflict, Assert.Throws<OperationConflict>(() => shop.Cloud.Submit(actor, pending[1])).Code); // Nothing is skipped.
        Assert.Throws<EventHeld>(() => shop.Cloud.Submit(actor, pending[0]));
        var cheaper = pending[0] with { Payload = pending[0].Payload.Replace("\"CashTenderedMinor\":1000", "\"CashTenderedMinor\":500", StringComparison.Ordinal) };
        for (var i = 0; i < 3; i++) Assert.Equal(SyncCodes.ContentMismatch, Assert.Throws<OperationConflict>(() => shop.Cloud.Submit(actor, cheaper)).Code);
        Assert.Equal(1, shop.Count("cloud_review_steps", "action='ContentConflict'"));

        // The second sale arrives with an impossible drawer. It is kept, explained, and no decision can push it into the books.
        var broken = pending[1] with { Payload = pending[1].Payload.Replace("\"ExpectedMinor\":6000", "\"ExpectedMinor\":600000", StringComparison.Ordinal) };
        Assert.NotEqual(pending[1], broken);
        Assert.Throws<EventHeld>(() => shop.Cloud.Submit(actor, broken));
        var ids = shop.Reviews().Select(r => r.EventId).ToList();
        Assert.Equal([ReviewStates.Regularized, ReviewStates.Blocked], shop.Decide(ReviewActions.Regularize, ids).Select(r => r.State));
        var stuck = Assert.Single(shop.Reviews()); Assert.Equal(SyncCodes.LedgerMismatch, stuck.Code); Assert.NotNull(stuck.Explanation);
        foreach (var action in new[] { ReviewActions.Regularize, ReviewActions.Contest, ReviewActions.Close })
            Assert.Equal(SyncCodes.LedgerMismatch, Assert.Throws<OperationConflict>(() => shop.Decide(action, [stuck.EventId])).Code);
        Assert.Equal(1, shop.Count("cloud_sales")); Assert.Equal(499_000_000, shop.Central<long>("SELECT stock_base FROM cloud_products WHERE {here}"));
        var unknown = pending[1] with { EventId = Guid.NewGuid(), SchemaVersion = 2 };
        Assert.Equal(SyncCodes.UnsupportedEvent, Assert.Throws<RuleViolation>(() => shop.Cloud.Submit(actor, unknown)).Code);
    }

    [Fact]
    public async Task AnOperatorWhoNeverBelongedToTheStoreCannotBeRegularized()
    {
        var (_, _, _, _, _) = await OfflineSales(1);
        var sale = Assert.Single(shop.Store.ReadPending(5));
        var payload = BusinessEvents.Payload<SaleCompletedPayload>(sale); var ghost = Guid.NewGuid();
        var forged = sale with { Payload = JsonSerializer.Serialize(payload with { OperatorId = ghost, Cash = payload.Cash! with { OperatorId = ghost, Role = "Admin" } }) };
        Assert.Equal(SyncCodes.OperatorUnknown, Assert.Throws<EventHeld>(() => shop.Cloud.Submit(shop.Network.Actor, forged)).Reason);
        Assert.Equal(SyncCodes.OperatorUnknown, Assert.Throws<OperationConflict>(() => shop.Decide(ReviewActions.Regularize, [sale.EventId])).Code);
    }

    [Fact]
    public async Task RestoredPermissionReleasesTheQueueWithoutADecisionAndLeavesATrace()
    {
        var (staff, _, _, _, _) = await OfflineSales(3); shop.Change(staff, "Cashier", active: false); await shop.Sync.RunOnceAsync();
        shop.Change(staff, "Cashier", active: true);
        await shop.Sync.RunOnceAsync(); shop.AssertSameBooks();
        var items = shop.Reviews(all: true);
        Assert.All(items, i => { Assert.Equal(ReviewStates.Accepted, i.State); Assert.DoesNotContain(i.History, h => h.ActorId != null); });
        Assert.Equal(3, items.Count);
    }

    [Fact]
    public async Task AContestedSaleStaysInTheBooksUntilARealCompensationIsReferenced()
    {
        var (staff, _, shift, product, sales) = await OfflineSales(2); shop.Change(staff, "Cashier", active: false); await shop.Sync.RunOnceAsync();
        var ids = shop.Reviews().Select(r => r.EventId).ToList();
        Assert.All(shop.Decide(ReviewActions.Examine, ids), r => Assert.Equal(ReviewStates.RequiresReview, r.State));
        Assert.All(shop.Decide(ReviewActions.Contest, ids), r => Assert.Equal(ReviewStates.Contested, r.State));
        await shop.Sync.RunOnceAsync(); shop.AssertSameBooks(); // Contesting moves neither money nor goods.
        Assert.Equal(498_000_000, shop.Central<long>("SELECT stock_base FROM cloud_products WHERE {here}"));
        Assert.Equal(2, shop.Reviews().Count); // Still open work for a person, although the queue is free.

        var admin = shop.Login(shop.Owner);
        var back = shop.Store.AdjustSale(sales[0].SaleId, new(Guid.NewGuid(), shift, 3, "Venta no reconocida", new(500)), admin, voidSale: true);
        await shop.Sync.RunOnceAsync();
        Assert.Throws<RuleViolation>(() => shop.Decide(ReviewActions.Close, [ids[1]], reference: back.Cash.OperationId)); // The void of another sale.
        Assert.Throws<RuleViolation>(() => shop.Decide(ReviewActions.Close, [ids[0]], reference: Guid.NewGuid()));
        Assert.Throws<RuleViolation>(() => shop.Decide(ReviewActions.Close, [ids[0]], reference: ids[1])); // A sale returns nothing.
        Assert.Equal(ReviewStates.Compensated, Assert.Single(shop.Decide(ReviewActions.Close, [ids[0]], reference: back.Cash.OperationId)).State);
        Assert.Equal(ReviewStates.Closed, Assert.Single(shop.Decide(ReviewActions.Close, [ids[1]], reason: "El dinero sí ingresó a caja")).State);
        Assert.Equal(SyncCodes.AlreadyResolved, Assert.Throws<OperationConflict>(() => shop.Decide(ReviewActions.Close, [ids[1]])).Code);
        Assert.Empty(shop.Reviews()); shop.AssertSameBooks();
        Assert.Equal(499_000_000, shop.Central<long>("SELECT stock_base FROM cloud_products WHERE {here}"));
        Assert.Equal(back.Cash.OperationId, shop.Reviews(all: true)[0].History[^1].ReferenceEventId);
        shop.Store.CountCash(new(Guid.NewGuid(), shift, 4, 5500, "Cajero dado de baja"), admin, close: true);
        await shop.Sync.RunOnceAsync(); shop.AssertSameBooks();
    }

    [Fact]
    public async Task PurchasesAndRefundsOfADemotedAdministratorNeedTheirOwnDecision()
    {
        var manager = shop.Staff("manager", "Admin"); var product = shop.Product(); var actor = shop.Login(manager);
        var shift = shop.Store.OpenShift(new(Guid.NewGuid(), 5000), actor).OperationId;
        var sale = shop.Sell(actor, shift, product, 4); await shop.Sync.RunOnceAsync();
        shop.Store.RecordInventory(new(Guid.NewGuid(), "Purchase", [new(product.Id, "Arroba", 1, 9000)], "Finca", "F-1"), actor);
        shop.Store.AdjustSale(sale.SaleId, new(Guid.NewGuid(), shift, 2, "Sobrante", new(500), [new(1, "Pound", 1, true)]), actor, false);
        shop.Store.MoveCash(new(Guid.NewGuid(), shift, 3, "Withdrawal", 1000, "Banco"), actor);
        shop.Change(manager, "Cashier", true); await shop.Sync.RunOnceAsync();
        var held = shop.Reviews();
        Assert.Equal([Inventory.Event, SaleAdjustments.Returned, CashLedger.Moved], held.Select(h => h.Kind));
        Assert.All(held, h => Assert.Equal((ReviewStates.RequiresReview, SyncCodes.RoleChanged), (h.State, h.Code)));
        // A decision on a later event waits for the earlier ones. It never jumps the queue.
        Assert.Equal(ReviewStates.Decided, Assert.Single(shop.Decide(ReviewActions.Regularize, [held[2].EventId])).State);
        Assert.Equal(0, shop.Count("cloud_cash_entries", "kind='CashMoved'"));
        shop.Decide(ReviewActions.Regularize, [held[0].EventId, held[1].EventId]);
        Assert.Equal(1, shop.Count("cloud_cash_entries", "kind='CashMoved'"));
        await shop.Sync.RunOnceAsync(); shop.AssertSameBooks();
        Assert.Equal(500_000_000 - 4_000_000 + 25_000_000 + 1_000_000, shop.Central<long>("SELECT stock_base FROM cloud_products WHERE {here}"));
    }

    [Fact]
    public async Task ALostTerminalKeepsItsReviewsAndItsDecisionsOnTheNewOne()
    {
        var (staff, cashier, shift, product, _) = await OfflineSales(3); var backup = shop.Backup();
        shop.Sell(cashier, shift, product, 2); // After the backup: only the center will know this one.
        shop.Change(staff, "Cashier", active: false); await shop.Sync.RunOnceAsync();
        var held = shop.Reviews(); Assert.Equal(4, held.Count);
        shop.Decide(ReviewActions.Contest, [held[1].EventId]); // Decided before the terminal broke, still behind the first.
        var oldDevice = shop.Identity.DeviceId; var oldActor = shop.Network.Actor; var late = shop.Store.ReadPending(10)[^1];
        shop.ReplaceTerminal(backup);
        Assert.Throws<AccessDenied>(() => shop.Cloud.Submit(oldActor, late));
        Assert.All(shop.Reviews(), r => Assert.False(r.FromActiveWriter));
        await shop.Sync.RunOnceAsync(); // Compares with the center, then submits the same events under the new writer.
        await shop.Sync.RunOnceAsync();
        Assert.False(shop.Store.IsReady());
        var moved = shop.Reviews();
        Assert.Equal([ReviewStates.RequiresReview, ReviewStates.Decided, ReviewStates.RequiresReview, ReviewStates.RequiresReview], moved.Select(r => r.State));
        Assert.Equal([true, true, true, false], moved.Select(r => r.FromActiveWriter)); Assert.All(moved, r => Assert.Equal(oldDevice, r.SourceDeviceId));
        shop.Decide(ReviewActions.Regularize, [held[0].EventId, held[2].EventId]);
        await shop.Sync.RunOnceAsync(); Assert.True(shop.Store.IsReady()); shop.AssertSameBooks();
        Assert.Equal([ReviewStates.Regularized, ReviewStates.Contested, ReviewStates.Regularized, ReviewStates.RequiresReview], shop.Reviews(all: true).Select(r => r.State));

        // The sale that no terminal has any more is not invented in the books. The administrator records the real difference and references it.
        var admin = shop.Login(shop.Owner);
        var loss = shop.Store.RecordInventory(new(Guid.NewGuid(), "Decrease", [new(product.Id, "Pound", 2)], Reason: "Venta del equipo dañado"), admin);
        await shop.Sync.RunOnceAsync();
        Assert.Equal(ReviewStates.Compensated, Assert.Single(shop.Decide(ReviewActions.Close, [held[3].EventId], reference: loss.OperationId)).State);
        Assert.Equal([held[1].EventId], shop.Reviews().Select(r => r.EventId));
        Assert.Equal(3, shop.Count("cloud_sales")); shop.AssertSameBooks();
    }

    [Fact]
    public async Task DatabaseItselfProtectsTheOriginalTheHistoryAndTheOtherStores()
    {
        var (staff, _, _, _, _) = await OfflineSales(1); shop.Change(staff, "Cashier", active: false); await shop.Sync.RunOnceAsync();
        var id = Assert.Single(shop.Reviews()).EventId; using var other = new Shop("other", shop.Database);
        string Attempt(Membership scope, string sql)
        {
            using var db = shop.Database.Open(); using var tx = db.BeginTransaction();
            using var command = new NpgsqlCommand($"SELECT set_config('app.tenant_id','{scope.TenantId}',true),set_config('app.store_id','{scope.StoreId}',true)", db); command.ExecuteNonQuery();
            command.CommandText = sql;
            try { return (command.ExecuteScalar() ?? "none").ToString()!; } catch (PostgresException ex) { return ex.SqlState; }
        }
        foreach (var table in new[] { "cloud_reviews", "cloud_review_steps" })
        {
            Assert.Equal("1", Attempt(shop.Owner, "SELECT count(*) FROM " + table));
            Assert.Equal("0", Attempt(other.Owner, "SELECT count(*) FROM " + table));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, Attempt(shop.Owner, "DELETE FROM " + table));
        }
        foreach (var sql in new[] { "UPDATE cloud_reviews SET envelope_json='{}'", "UPDATE cloud_reviews SET operator_id=NULL", "UPDATE cloud_reviews SET received_at=now()", "UPDATE cloud_reviews SET source_device_id=device_id",
            "UPDATE cloud_review_steps SET reason='x'", $"INSERT INTO cloud_review_steps(tenant_id,store_id,event_id,step,action) VALUES('{other.Owner.TenantId}','{other.Owner.StoreId}','{id}',9,'x')" })
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, Attempt(shop.Owner, sql));
        // Without a decision, "Regularized" is not a state that the table accepts.
        Assert.Equal(PostgresErrorCodes.CheckViolation, Attempt(shop.Owner, "UPDATE cloud_reviews SET state='Regularized'"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Attempt(shop.Owner, $"INSERT INTO cloud_review_steps(tenant_id,store_id,event_id,step,action) VALUES('{shop.Owner.TenantId}','{shop.Owner.StoreId}','{id}',1,'x')"));
    }
}

// ADR 006, group B: the whole drawer. Expected values come from a tally kept by the test, never from the system.
[Trait("Category", "Supabase")]
public sealed class FinancialReconciliationTests : IDisposable
{
    private const long Pound = 1_000_000; // Micropounds, the base unit of weight.
    private readonly Shop shop = new();
    public void Dispose() => shop.Dispose();

    [Fact]
    public async Task AShiftWithFiftyOfflineSalesADiscountAReturnAndItsCloseIsRegularizedInOrder()
    {
        var staff = shop.Staff("cashier", limit: 1000); var cashier = shop.Login(staff);
        var corn = shop.Product(); // 5 quintals at Q5.00 a pound.
        var feed = shop.Product("Comedero", "Count", "Piece", 80, new PriceInput("Piece", 1250));
        await shop.Sync.RunOnceAsync(); var before = shop.Count("cloud_events");
        shop.Network.Down = true;
        const long opening = 20_000; long sold = 0, discounts = 0, cash = 0, card = 0, transfer = 0, change = 0, pounds = 0, units = 0;
        var shift = shop.Store.OpenShift(new(Guid.NewGuid(), opening), cashier).OperationId; var sales = new List<SaleResult>();
        for (var i = 0; i < 50; i++)
        {
            if (i == 10) // Ten pounds with 10 % off.
            { sales.Add(shop.Sell(cashier, shift, corn, 10, new(5000), new("Cliente frecuente", new(BasisPoints: 1000)))); pounds += 10; sold += 4500; discounts += 500; cash += 4500; change += 500; }
            else if (i % 5 == 0) // Card, transfer and cash in one sale.
            { sales.Add(shop.Sell(cashier, shift, feed, 2, new(1000, 1000, 600, $"VOU{i:00}", $"TRF{i:00}"))); units += 2; sold += 2500; card += 1000; transfer += 600; cash += 900; change += 100; }
            else { sales.Add(shop.Sell(cashier, shift, corn, 2, new(2000))); pounds += 2; sold += 1000; cash += 1000; change += 1000; }
        }
        // One of the two feeders comes back and returns to the shelf. An administrator authorizes it on the same terminal.
        var admin = shop.Login(shop.Owner);
        var refund = shop.Store.AdjustSale(sales[5].SaleId, new(Guid.NewGuid(), shift, 51, "Comedero equivocado", new(900, 350, CardReference: "DEV00"), [new(1, "Piece", 1, true)]), admin, false);
        units -= 1; cashier = shop.Login(staff);
        shop.Store.CountCash(new(Guid.NewGuid(), shift, 52, opening + cash - 900), cashier, close: false);
        shop.Store.CountCash(new(Guid.NewGuid(), shift, 53, opening + cash - 900 - 25, "Falta vuelto"), cashier, close: true);
        Assert.Equal(54, shop.Store.PendingCount());
        shop.Change(staff, "Cashier", active: false);
        shop.Network.Down = false; await shop.Sync.RunOnceAsync();

        // Everything arrived for review in its order: the shift, the sales, the refund of the administrator and both counts.
        var held = shop.Reviews();
        Assert.Equal(54, held.Count); Assert.Equal(before, shop.Count("cloud_events")); Assert.Equal(54, shop.Store.PendingCount());
        Assert.Equal(CashLedger.Opened, held[0].Kind); Assert.All(held.Skip(1).Take(50), h => Assert.Equal(CashLedger.Paid, h.Kind));
        Assert.Equal([SaleAdjustments.Returned, CashLedger.Counted, CashLedger.Closed], held.Skip(51).Select(h => h.Kind));
        Assert.All(held, h => Assert.Equal(shift, h.ShiftId)); Assert.Equal((shop.Owner.Id, ReviewStates.Waiting), (held[51].OperatorId!.Value, held[51].State));
        Assert.Equal(53, held[0].Blocks);

        // Deciding on the close first changes nothing: it depends on everything before it.
        shop.Decide(ReviewActions.Regularize, [held[53].EventId]); Assert.Equal(before, shop.Count("cloud_events"));
        shop.Decide(ReviewActions.Regularize, held.Take(26).Select(h => h.EventId));
        Assert.Equal(before + 26, shop.Count("cloud_events")); shop.Restart(); await shop.Sync.RunOnceAsync();
        Assert.Equal(28, shop.Store.PendingCount());
        shop.Decide(ReviewActions.Regularize, shop.Reviews().Where(h => h.State == ReviewStates.RequiresReview).Select(h => h.EventId));
        await shop.Sync.RunOnceAsync(); Assert.Equal(("UpToDate", 0L), (shop.Sync.Status.State, shop.Sync.Status.PendingCount));
        shop.AssertSameBooks();

        long Shift(string part, Guid? id = null) => shop.Central<long>($"SELECT (entry_json->'Shift'->>'{part}')::bigint FROM cloud_cash_entries WHERE {{here}} AND shift_id='{id ?? shift}' ORDER BY revision DESC LIMIT 1");
        Assert.Equal((sold, discounts, cash, card, transfer, change), (Shift("SalesMinor"), Shift("DiscountMinor"), Shift("NetCashMinor"), Shift("CardMinor"), Shift("TransferMinor"), Shift("ChangeMinor")));
        Assert.Equal((opening + cash - 900, 900, 350, 50, 54), (Shift("ExpectedMinor"), Shift("RefundedCashMinor"), Shift("RefundedCardMinor"), Shift("SalesCount"), Shift("Revision")));
        Assert.Equal(-25, shop.Central<long>("SELECT (entry_json->'Shift'->'Closing'->>'DifferenceMinor')::bigint FROM cloud_cash_entries WHERE {here} ORDER BY revision DESC LIMIT 1"));
        Assert.Equal(500 * Pound - pounds * Pound, shop.Central<long>($"SELECT stock_base FROM cloud_products WHERE {{here}} AND id='{corn.Id}'"));
        Assert.Equal(80 - units, shop.Central<long>($"SELECT stock_base FROM cloud_products WHERE {{here}} AND id='{feed.Id}'"));
        Assert.Equal((50, 1), (shop.Count("cloud_sales"), shop.Count("cloud_sale_adjustments")));
        Assert.Equal(before + 54, shop.Count("cloud_events"));
        // The permission of the administrator was still valid, so the refund entered by the ordinary check, without a decision.
        var all = shop.Reviews(all: true);
        Assert.Equal(ReviewStates.Accepted, all.Single(r => r.EventId == refund.Cash.OperationId).State);
        Assert.Equal(53, all.Count(r => r.State == ReviewStates.Regularized));
        // After the close, a correction is a new movement of a new shift. The closed one keeps its difference.
        admin = shop.Login(shop.Owner);
        var next = shop.Store.OpenShift(new(Guid.NewGuid(), 10_000), admin).OperationId;
        shop.Store.AdjustSale(sales[0].SaleId, new(Guid.NewGuid(), next, 1, "Venta duplicada en papel", new(900, 1000, 600, "DEV01", "DEV02"), [new(1, "Piece", 2, true)]), admin, voidSale: false);
        await shop.Sync.RunOnceAsync(); shop.AssertSameBooks();
        Assert.Equal(80 - units + 2, shop.Central<long>($"SELECT stock_base FROM cloud_products WHERE {{here}} AND id='{feed.Id}'"));
        Assert.Equal((9_100, opening + cash - 900), (Shift("ExpectedMinor", next), Shift("ExpectedMinor")));
    }

    [Fact]
    public async Task ReviewsAndDecisionsSurviveABackupMadeWhileTheyWereOpenWithoutASecondEffect()
    {
        var staff = shop.Staff("cashier"); var product = shop.Product(); var cashier = shop.Login(staff);
        var shift = shop.Store.OpenShift(new(Guid.NewGuid(), 1000), cashier).OperationId; await shop.Sync.RunOnceAsync();
        shop.Network.Down = true; for (var i = 0; i < 4; i++) shop.Sell(cashier, shift, product);
        shop.Change(staff, "Cashier", false); shop.Network.Down = false; await shop.Sync.RunOnceAsync();
        var backup = shop.Backup(); var held = shop.Reviews();
        shop.Decide(ReviewActions.Regularize, held.Select(h => h.EventId)); // The center finished, and the backup does not know it.
        shop.ReplaceTerminal(backup); await shop.Sync.RunOnceAsync(); await shop.Sync.RunOnceAsync();
        Assert.True(shop.Store.IsReady()); shop.AssertSameBooks();
        Assert.Equal(4, shop.Count("cloud_sales")); Assert.Equal(4, shop.Reviews(all: true).Count);
        Assert.Equal(3000, shop.Central<long>("SELECT (entry_json->'Shift'->>'ExpectedMinor')::bigint FROM cloud_cash_entries WHERE {here} ORDER BY revision DESC LIMIT 1"));
        var admin = shop.Login(shop.Owner); // The new terminal continues from the restored drawer: an administrator closes it and opens another.
        shop.Store.CountCash(new(Guid.NewGuid(), shift, 5, 3000, "Cajero dado de baja"), admin, close: true);
        shop.Sell(admin, shop.Store.OpenShift(new(Guid.NewGuid(), 0), admin).OperationId, product);
        await shop.Sync.RunOnceAsync(); shop.AssertSameBooks(); Assert.Equal(5, shop.Count("cloud_sales"));
    }

    [Fact]
    public async Task BothDatabasesOfThePreviousVersionUpgradeWithAPendingQueueAndKeepEveryRow()
    {
        var staff = shop.Staff("cashier"); var product = shop.Product(); var cashier = shop.Login(staff);
        var shift = shop.Store.OpenShift(new(Guid.NewGuid(), 1000), cashier).OperationId; shop.Sell(cashier, shift, product); await shop.Sync.RunOnceAsync();
        shop.Network.Down = true; shop.Sell(cashier, shift, product); shop.Sell(cashier, shift, product); shop.Change(staff, "Cashier", false);
        var queue = shop.Store.ReadPending(10).Select(e => e.EventId).ToList();

        // Exactly what the released migrations 001 to 009 produce, compared with a schema created only by them.
        shop.Database.Execute("DROP TABLE cloud_admin_factors; DROP TABLE cloud_review_steps; DROP TABLE cloud_reviews; DELETE FROM cloud_schema_migrations WHERE version>9");
        using var reference = new PostgresFixture(migrate: false); reference.MigrateTo(9);
        const string shape = "SELECT string_agg(table_name||'.'||column_name||':'||data_type||':'||is_nullable,',' ORDER BY table_name,column_name) FROM information_schema.columns WHERE table_schema=current_schema()";
        Assert.Equal(reference.Scalar<string>(shape), shop.Database.Scalar<string>(shape));
        string Digest() => string.Join('|', new[] { "cloud_events", "cloud_sales", "cloud_cash_entries", "cloud_products", "cloud_devices", "cloud_replication", "cloud_memberships", "cloud_accounts_audit" }
            .Where(t => shop.Database.Scalar<bool>($"SELECT to_regclass(current_schema()||'.{t}') IS NOT NULL"))
            .Select(t => shop.Database.Scalar<string>($"SELECT count(*)||':'||md5(COALESCE(string_agg(t::text,'|' ORDER BY t::text),'')) FROM {t} t")));
        var before = Digest();
        using (var db = shop.Database.Open()) Assert.ThrowsAny<Exception>(() => CloudSchema.Verify(db)); // The new server does not start over the old schema.
        using (var db = shop.Database.OpenOwner()) CloudSchema.Migrate(db);
        using (var db = shop.Database.Open()) CloudSchema.Verify(db);
        Assert.Equal(before, Digest());

        shop.Edit("DROP TABLE event_reviews; DROP TABLE clock_state; PRAGMA user_version=9"); shop.Restart();
        Assert.Equal(queue, shop.Store.ReadPending(10).Select(e => e.EventId));
        shop.Network.Down = false; await shop.Sync.RunOnceAsync();
        Assert.Equal(queue, shop.Reviews().Select(r => r.EventId));
        shop.Decide(ReviewActions.Regularize, queue); await shop.Sync.RunOnceAsync(); shop.AssertSameBooks();
    }
}
