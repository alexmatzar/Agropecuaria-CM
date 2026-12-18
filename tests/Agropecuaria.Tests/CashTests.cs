using System.Security.Cryptography;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Agropecuaria.Infrastructure;
using Xunit;

namespace Agropecuaria.Tests;

public sealed class CashTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "pos-cash-" + Guid.NewGuid().ToString("N"));
    private readonly InstallationIdentity identity = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "GTQ");
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private readonly Guid product = Guid.NewGuid(), shift = Guid.NewGuid();
    private readonly SqlitePosStore db;
    private readonly OperatorIdentity owner;
    private SqlitePosStore Reopen()
    {
        var store = new SqlitePosStore(Path.Combine(folder, "pos.db"), identity, key);
        store.Initialize();
        return store;
    }
    public CashTests()
    {
        db = Reopen();
        owner = CashFixture.Login(db, identity, Guid.NewGuid());
        db.CreateProduct(new(Guid.NewGuid(), product, "Concentrado", "Weight", "Quintal", 5, [new("Pound", 500)]));
    }
    private CreateSaleRequest Sale(PaymentInput? payment = null) =>
        new(Guid.NewGuid(), [new(product, "Pound", 18)], shift, payment ?? new(10_000));
    private CashShift Current() => Assert.Single(db.CashHistory(owner).Shifts);
    private CashEntry Open(long opening = 5000) => db.OpenShift(new(shift, opening), owner);

    [Fact]
    public void MixedTenderAndTwoCountsSurviveRestartWithoutChangingBalancesOnRetry()
    {
        Assert.Equal(Open(), Open());
        var request = Sale(new(10_000, 2000, 1000, "C-1234", "T-2345"));
        var receipt = db.CompleteSale(request, owner);
        Assert.Equal(4000, receipt.ChangeMinor);
        var counted = db.CountCash(new(Guid.NewGuid(), shift, 2, 10_950, "Recuento pendiente"), owner, false);
        Assert.Equal(-50, counted.Count!.DifferenceMinor);
        Assert.Equal(11_000, counted.Shift.ExpectedMinor);
        Assert.Null(counted.Shift.ClosedAtUtc);
        var next = Reopen();
        var second = next.CompleteSale(Sale(new(0, 9000, CardReference: "C-1235")), owner);
        Assert.Equal(0, second.ChangeMinor);
        var close = new CashCountRequest(Guid.NewGuid(), shift, 4, 11_025, "Sobrante en monedas");
        var final = next.CountCash(close, owner, true);
        Assert.Equal(25, final.Shift.Closing!.DifferenceMinor);
        Assert.Equal(11_000, final.Shift.ExpectedMinor);
        Assert.Equal(18_000, final.Shift.SalesMinor);
        Assert.Equal(6000, final.Shift.NetCashMinor);
        Assert.Equal(4000, final.Shift.ChangeMinor);
        Assert.Equal(11_000, final.Shift.CardMinor);
        Assert.Equal(1000, final.Shift.TransferMinor);
        Assert.Equal(2, final.Shift.SalesCount);
        Assert.False(db.CashHistory(owner).Occupied);
        Assert.Equal(final, db.CountCash(close, owner, true));
        Assert.Equal(receipt, db.CompleteSale(request, owner));
        Assert.Equal(final.Shift, Current());
        Assert.Equal(5, db.CashEntries(shift, 0, owner).Count);
        Assert.Equal(final, Assert.Single(db.CashEntries(shift, 4, owner)));
        Assert.Throws<OperationConflict>(() => db.CountCash(close with { CountedMinor = 11000 }, owner, true));
        Assert.Throws<OperationConflict>(() => db.CompleteSale(Sale(), owner));
        Assert.Equal(6, db.PendingCount());
        db.OpenShift(new(Guid.NewGuid(), 11025), owner);
        Assert.Throws<OperationConflict>(() => db.CompleteSale(Sale(), owner));
        Assert.Equal(464_000_000, Assert.Single(db.ListProducts()).StockBase);
    }

    [Fact]
    public void InvalidAndDuplicatePaymentsUndoTheWholeSale()
    {
        Assert.Throws<OperationConflict>(() => db.CompleteSale(Sale(), owner));
        Assert.Throws<RuleViolation>(() => Open(-1));
        Open();
        foreach (var payment in new PaymentInput[] { new(8999), new(-1), new(0, -1), new(0, 0, -1),
            new(0, 9000), new(0, 0, 9000), new(9000, CardReference: "C-999"), new(0, 9001, CardReference: "C-999"),
            new(1, 9000, CardReference: "C-999"), new(0, 9000, CardReference: "1234567890123456"),
            new(0, 0, 9000, TransferReference: "Ref con espacios") })
            Assert.Throws<RuleViolation>(() => db.CompleteSale(Sale(payment), owner));
        Assert.Throws<RuleViolation>(() => db.CompleteSale(Sale() with { Payment = null! }, owner));
        Assert.Throws<OverflowException>(() => db.CompleteSale(Sale(new(0, long.MaxValue, 1, "C-33", "T-33")), owner));
        Assert.Empty(db.ListSales());
        Assert.Equal(500_000_000, Assert.Single(db.ListProducts()).StockBase);
        var sale = Sale(new(0, 3000, 6000, "C-999", "T-999"));
        db.CompleteSale(sale, owner);
        Assert.Throws<OperationConflict>(() => db.CompleteSale(sale with { Payment = new(9000) }, owner));
        Assert.Throws<OperationConflict>(() => db.CompleteSale(Sale(new(0, 9000, CardReference: "C-999")), owner));
        Assert.Throws<OperationConflict>(() => db.CompleteSale(Sale(new(0, 0, 9000, TransferReference: "T-999")), owner));
        Assert.Single(db.ListSales());
        Assert.Equal(482_000_000, Assert.Single(db.ListProducts()).StockBase);
        Assert.Equal(5000, Current().ExpectedMinor);
        Assert.Equal(3, db.PendingCount());
    }

    [Fact]
    public void ReplacedSessionAndOtherCashiersCannotControlTheDrawer()
    {
        Open();
        var request = Sale();
        db.CompleteSale(request, owner);
        var other = CashFixture.Login(db, identity, Guid.NewGuid());
        var count = new CashCountRequest(Guid.NewGuid(), shift, 2, 14000);
        Assert.Throws<AccessDenied>(() => db.CompleteSale(request, owner));
        Assert.Throws<AccessDenied>(() => db.CashHistory(owner));
        Assert.True(db.CashHistory(other).Occupied);
        Assert.Empty(db.CashHistory(other).Shifts);
        var redacted = Assert.Single(db.ListSales(viewer: other));
        Assert.Null(redacted.ChangeMinor);
        Assert.Null(redacted.ShiftId);
        Assert.Throws<AccessDenied>(() => db.CashEntries(shift, 0, other));
        Assert.Throws<OperationConflict>(() => db.OpenShift(new(shift, 5000), other));
        Assert.Throws<OperationConflict>(() => db.CompleteSale(request, other));
        Assert.Throws<AccessDenied>(() => db.CompleteSale(Sale(), other));
        Assert.Throws<AccessDenied>(() => db.CountCash(count, other, false));
        Assert.Throws<AccessDenied>(() => db.CountCash(count, other, true));
        var viewer = CashFixture.Login(db, identity, Guid.NewGuid(), "Viewer");
        Assert.Throws<AccessDenied>(() => db.CashHistory(viewer));
        Assert.Throws<AccessDenied>(() => db.OpenShift(new(Guid.NewGuid(), 0), viewer));
        var admin = CashFixture.Login(db, identity, Guid.NewGuid(), "Admin");
        Assert.Throws<AccessDenied>(() => db.CompleteSale(Sale(), admin));
        Assert.Throws<AccessDenied>(() => db.CountCash(count, admin, false));
        Assert.Throws<RuleViolation>(() => db.CountCash(count, admin, true));
        var closed = db.CountCash(count with { Reason = "Salida por emergencia" }, admin, true);
        Assert.Equal(owner.Id, closed.Shift.CashierId);
        Assert.Equal(admin.Id, closed.OperatorId);
        Assert.Equal(closed, db.CashEntries(shift, 0, admin)[^1]);
        Assert.Single(db.Audit(admin), x => x.Action == CashLedger.Closed && x.ActorId == admin.Id);
    }

    [Fact]
    public void MovesNeedAdministratorReasonAvailableFundsAndFreshRevision()
    {
        Open();
        var deposit = new CashMovementRequest(Guid.NewGuid(), shift, 1, "Deposit", 505, "Fondo extra");
        Assert.Throws<AccessDenied>(() => db.MoveCash(deposit, owner));
        var admin = CashFixture.Login(db, identity, Guid.NewGuid(), "Admin");
        Assert.Throws<RuleViolation>(() => db.MoveCash(deposit with { Reason = " " }, admin));
        Assert.Throws<RuleViolation>(() => db.MoveCash(deposit with { AmountMinor = -1 }, admin));
        Assert.Throws<RuleViolation>(() => db.MoveCash(deposit with { Direction = "Other" }, admin));
        Assert.Equal(db.MoveCash(deposit, admin), db.MoveCash(deposit, admin));
        var withdrawal = deposit with { OperationId = Guid.NewGuid(), Direction = "Withdrawal", AmountMinor = 5506 };
        Assert.Throws<OperationConflict>(() => db.MoveCash(withdrawal, admin));
        withdrawal = withdrawal with { ExpectedRevision = 2 };
        Assert.Throws<RuleViolation>(() => db.MoveCash(withdrawal, admin));
        var state = db.MoveCash(withdrawal with { AmountMinor = 5500 }, admin).Shift;
        Assert.Equal(505, state.DepositsMinor);
        Assert.Equal(5500, state.WithdrawalsMinor);
        Assert.Equal(5, state.ExpectedMinor);
        Assert.Equal(0, state.SalesMinor);
        Assert.Equal(4, db.PendingCount());
    }

    [Fact]
    public void CountAndCloseRequireReasonForAnyDifferenceAndCannotUseStaleRevision()
    {
        Open();
        var count = new CashCountRequest(Guid.NewGuid(), shift, 1, 5000);
        Assert.Throws<RuleViolation>(() => db.CountCash(count with { CountedMinor = -1 }, owner, true));
        Assert.Throws<RuleViolation>(() => db.CountCash(count with { CountedMinor = 4999 }, owner, false));
        Assert.Throws<RuleViolation>(() => db.CountCash(count with { CountedMinor = 5001 }, owner, true));
        db.CompleteSale(Sale(), owner);
        Assert.Throws<OperationConflict>(() => db.CountCash(count, owner, true));
        Assert.Equal(2, Current().Revision);
        Assert.Null(Current().Closing);
    }

    [Fact]
    public void CheckedBalanceOverflowDoesNotLeaveInventoryOrMoneyPartiallyApplied()
    {
        Open(long.MaxValue);
        Assert.Throws<OverflowException>(() => db.CompleteSale(Sale(), owner));
        Assert.Empty(db.ListSales());
        Assert.Equal(500_000_000, Assert.Single(db.ListProducts()).StockBase);
        Assert.Equal(1, Current().Revision);
        Assert.Equal(2, db.PendingCount());
    }

    [Fact]
    public async Task SimultaneousOpenPaymentAndCloseSerializeAtTheDrawer()
    {
        static bool Try(Action action)
        {
            try { action(); return true; }
            catch (OperationConflict) { return false; }
        }
        var opens = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            Try(() => db.OpenShift(new(Guid.NewGuid(), 0), owner)))));
        Assert.Single(opens, x => x);
        var id = Current().ShiftId;
        var payment = Sale() with { ShiftId = id };
        var results = await Task.WhenAll(
            Task.Run(() => Try(() => db.CompleteSale(payment, owner))),
            Task.Run(() => Try(() => db.CountCash(new(Guid.NewGuid(), id, 1, 0), owner, true))));
        Assert.Single(results, x => x);
        Assert.Equal(results[0] ? 9000 : 0, Current().ExpectedMinor);
        Assert.Equal(results[1], Current().ClosedAtUtc != null);
        Assert.Equal(results[0] ? 482_000_000 : 500_000_000, Assert.Single(db.ListProducts()).StockBase);
        Assert.Equal(3, db.PendingCount());
    }

    [Fact]
    public void CorruptCashSummaryAbortsEntireRestoreAndNeverBecomesVisible()
    {
        Open();
        db.CompleteSale(Sale(), owner);
        db.CountCash(new(Guid.NewGuid(), shift, 2, 14000), owner, true);
        var page = db.ReadPending(10).Select(e => new CloudChange(e.Sequence, e)).ToList();
        var last = page[^1].Envelope;
        var final = BusinessEvents.Payload<CashEntry>(last);
        var wrong = final with { Shift = final.Shift with { ExpectedMinor = 13999 } };
        page[^1] = new(4, last with { Payload = JsonSerializer.Serialize(wrong) });
        var id = identity with { DeviceId = Guid.NewGuid() };
        var replica = new SqlitePosStore(Path.Combine(folder, "reader.db"), id, key);
        replica.Initialize();
        replica.EnrollDevice(new(id.DeviceId, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), false, 4));
        var reader = CashFixture.Login(replica, id, owner.Id);
        Assert.Throws<RuleViolation>(() => replica.ApplyPage(new(0, 4, 4, page)));
        Assert.Equal(0, replica.CloudCursor());
        Assert.Empty(replica.ListSales());
        Assert.Throws<OperationConflict>(() => replica.CashHistory(reader));
        page[^1] = new(4, last);
        replica.ApplyPage(new(0, 4, 4, page));
        Assert.Equal(final.Shift, Assert.Single(replica.CashHistory(reader).Shifts));
        Assert.Equal(0, replica.PendingCount());
    }

    public void Dispose() { Directory.Delete(folder, true); CryptographicOperations.ZeroMemory(key); }
}
