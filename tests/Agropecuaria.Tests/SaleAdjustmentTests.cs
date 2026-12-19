using System.Security.Cryptography;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Agropecuaria.Infrastructure;
using Xunit;

namespace Agropecuaria.Tests;

public sealed class SaleAdjustmentTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "pos-adjust-" + Guid.NewGuid().ToString("N"));
    private readonly InstallationIdentity identity = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "GTQ");
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private readonly Guid feed = Guid.NewGuid(), shift = Guid.NewGuid();
    private readonly SqlitePosStore db;
    private readonly OperatorIdentity admin;
    private SqlitePosStore Open()
    {
        var store = new SqlitePosStore(Path.Combine(folder, "pos.db"), identity, key);
        store.Initialize();
        return store;
    }
    public SaleAdjustmentTests()
    {
        db = Open();
        admin = CashFixture.Login(db, identity, Guid.NewGuid(), "Admin");
        db.CreateProduct(new(Guid.NewGuid(), feed, "Alimento", "Weight", "Quintal", 5, [new("Pound", 500)]), admin);
        db.OpenShift(new(shift, 5000), admin);
    }
    private CreateSaleRequest Sale(DiscountPlan? discount = null) =>
        new(Guid.NewGuid(), [new(feed, "Pound", 18)], shift, new(10000), discount);
    private SaleAdjustmentRequest Refund(long cash, long revision, params ReturnItem[] items) =>
        new(Guid.NewGuid(), shift, revision, "Corrección con recibo", new(cash), items.Length == 0 ? null : items.ToList());
    private long Stock() => Assert.Single(db.ListProducts()).StockBase;
    private CashShift Current() => db.CashHistory(admin).Shifts[0];

    [Fact]
    public void OrderDiscountFollowsLineDiscountAndOriginalReceiptSurvivesRestart()
    {
        var plan = new DiscountPlan("Campaña de temporada", new(BasisPoints: 1000), [new(1, new(500))]);
        var request = Sale(plan) with { Lines = [new(feed, "Pound", 10), new(feed, "Pound", 8)] };
        var quote = db.QuoteSale(new(request.Lines, plan), admin);
        Assert.Equal(9000, quote.GrossMinor);
        Assert.Equal(1350, quote.DiscountMinor);
        Assert.Equal(7650, quote.TotalMinor);
        Assert.Equal(new long[] { 4050, 3600 }, quote.Lines.Select(l => l.NetMinor));
        Assert.Equal(2, db.PendingCount());
        var receipt = db.CompleteSale(request, admin);
        Assert.Equal(7650, receipt.TotalMinor);
        Assert.Equal(2350, receipt.ChangeMinor);
        Assert.Equal(1350, Current().DiscountMinor);
        Assert.Equal(12650, Current().ExpectedMinor);
        var next = Open();
        Assert.Equal(receipt, Assert.Single(next.ListSales()));
        Assert.Equal(receipt, next.CompleteSale(request, admin));
        Assert.Equal(quote.Lines, next.SaleDetails(receipt.SaleId, admin).Original.Lines);
        Assert.Throws<OperationConflict>(() => db.CompleteSale(request with { Discount = null }, admin));
        Assert.Equal(482_000_000, Stock());
    }

    [Fact]
    public void LargestRemainderIsStableAndAmountsAreCheckedWithoutFloatingPoint()
    {
        var quote = db.QuoteSale(new([new(feed, "Pound", 1), new(feed, "Pound", 1), new(feed, "Pound", 1)],
            new("Promoción", new(2))), admin);
        Assert.Equal(new long[] { 499, 499, 500 }, quote.Lines.Select(l => l.NetMinor));
        var high = SalePricing.Price([new(feed, "Alimento", "Pound", 1, 1000000, long.MaxValue, long.MaxValue)],
            new("Mitad", new(BasisPoints: 5000)));
        Assert.Equal(long.MaxValue / 2, high.TotalMinor);
    }

    [Fact]
    public void InvalidDiscountsDoNotTouchStockOrPayments()
    {
        foreach (var plan in new DiscountPlan[] {
            new("   ", new(500)), new("Motivo"), new("Motivo", new(-1)), new("Motivo", new(9000)),
            new("Motivo", new(BasisPoints: 10000)), new("Motivo", new(1, 100)),
            new("Motivo", Lines: [new(0, new(1))]), new("Motivo", Lines: [new(1, new(10)), new(1, new(1))]) })
            Assert.Throws<RuleViolation>(() => db.CompleteSale(Sale(plan), admin));
        Assert.Equal(500_000_000, Stock());
        Assert.Equal(5000, Current().ExpectedMinor);
        Assert.Empty(db.ListSales());
        Assert.Equal(2, db.PendingCount());
    }

    [Fact]
    public void VoidReversesDiscountedMixedPaymentOnceAndPreservesOriginal()
    {
        var sale = db.CompleteSale(Sale(new("Oferta", new(1000))) with
            { Payment = new(10000, 2000, 1000, "C-123", "T-234") }, admin);
        var request = Refund(5000, 2) with { Refund = new(5000, 2000, 1000, "RC-123", "RT-234") };
        Assert.Throws<OperationConflict>(() => db.AdjustSale(sale.SaleId, request with { Refund = new(8000) }, admin, true));
        Assert.Throws<RuleViolation>(() => db.AdjustSale(sale.SaleId, request with { Reason = "" }, admin, true));
        Assert.Throws<OperationConflict>(() => db.AdjustSale(sale.SaleId,
            request with { Refund = request.Refund with { CardReference = "C-123" } }, admin, true));
        var doc = db.AdjustSale(sale.SaleId, request, admin, true);
        Assert.Equal(8000, doc.TotalMinor);
        Assert.Equal(500_000_000, Stock());
        Assert.Equal(5000, Current().ExpectedMinor);
        Assert.Equal(5000, Current().RefundedCashMinor);
        Assert.Equal(2000, Current().RefundedCardMinor);
        Assert.Equal(1000, Current().RefundedTransferMinor);
        Assert.Equal(sale, Assert.Single(db.ListSales()));
        Assert.Equal(doc.Cash, Open().AdjustSale(sale.SaleId, request, admin, true).Cash);
        Assert.Throws<OperationConflict>(() => db.AdjustSale(sale.SaleId, request with { OperationId = Guid.NewGuid(), ExpectedRevision = 3 }, admin, true));
        Assert.Throws<OperationConflict>(() => db.AdjustSale(sale.SaleId, Refund(500, 3, new ReturnItem(1, "Pound", 1, true)), admin, false));
        Assert.True(db.SaleDetails(sale.SaleId, admin).Voided);
        Assert.Single(db.Audit(admin), a => a.Action == SaleAdjustments.Voided && a.ActorId == admin.Id);
        Assert.Equal(4, db.PendingCount());
    }

    [Fact]
    public void RepeatedFractionalReturnsRespectDiscountAndDispositionDownToLastCent()
    {
        var sale = db.CompleteSale(Sale(new("Promoción", new(100))) with { Lines = [new(feed, "Pound", 3)] }, admin);
        var amounts = new long[] { 467, 466, 467 };
        for (int i = 0; i < amounts.Length; i++)
        {
            var item = new ReturnItem(1, "Ounce", 16, i != 1);
            var quote = db.QuoteReturn(sale.SaleId, [item], admin);
            Assert.Equal(amounts[i], quote.TotalMinor);
            var request = Refund(quote.TotalMinor, 2 + i, item);
            var doc = db.AdjustSale(sale.SaleId, request, admin, false);
            Assert.Equal(quote.Lines, doc.Lines);
            Assert.Equal(doc.Cash, db.AdjustSale(sale.SaleId, request, admin, false).Cash);
            Assert.Throws<OperationConflict>(() => db.AdjustSale(sale.SaleId, Refund(1400, 3 + i), admin, true));
        }
        var details = db.SaleDetails(sale.SaleId, admin);
        Assert.Equal(0, details.Available.CashMinor);
        Assert.Equal(1400, Current().RefundedCashMinor);
        Assert.Equal(5000, Current().ExpectedMinor);
        Assert.Equal(499_000_000, Stock());
        Assert.Equal(3, details.Adjustments.Count);
        Assert.Throws<OperationConflict>(() => db.QuoteReturn(sale.SaleId, [new(1, "Ounce", 1, true)], admin));
    }

    [Fact]
    public void ClosedOriginalRequiresReturnInNewDrawerWithEnoughCash()
    {
        var sale = db.CompleteSale(Sale(), admin);
        var closed = db.CountCash(new(Guid.NewGuid(), shift, 2, 14000), admin, true);
        var next = db.OpenShift(new(Guid.NewGuid(), 400), admin);
        var request = Refund(500, 1, new ReturnItem(1, "Pound", 1, true)) with { ShiftId = next.OperationId };
        Assert.Throws<OperationConflict>(() => db.AdjustSale(sale.SaleId, request, admin, false));
        Assert.Throws<OperationConflict>(() => db.AdjustSale(sale.SaleId, Refund(9000, 1) with { ShiftId = next.OperationId }, admin, true));
        db.MoveCash(new(Guid.NewGuid(), next.OperationId, 1, "Deposit", 100, "Fondo adicional"), admin);
        Assert.Throws<OperationConflict>(() => db.AdjustSale(sale.SaleId, request, admin, false));
        var doc = db.AdjustSale(sale.SaleId, request with { ExpectedRevision = 2 }, admin, false);
        Assert.Equal(0, doc.Cash.Shift.ExpectedMinor);
        Assert.Equal(closed.Shift, db.CashHistory(admin).Shifts[1]);
        Assert.Equal(483_000_000, Stock());
    }

    [Fact]
    public void InvalidOrRepeatedLinesAndWrongRefundFailAtomically()
    {
        var id = db.CompleteSale(Sale(), admin).SaleId;
        var line = new ReturnItem(1, "Pound", 1, true);
        foreach (var request in new SaleAdjustmentRequest[] { Refund(500, 2), Refund(501, 2, line),
            Refund(500, 2, line with { LineNumber = 2 }), Refund(500, 2, line with { Quantity = -1 }),
            Refund(500, 2, line with { Unit = "Piece" }), Refund(1000, 2, line, line) })
            Assert.Throws<RuleViolation>(() => db.AdjustSale(id, request, admin, false));
        Assert.Throws<OperationConflict>(() => db.AdjustSale(id, Refund(9500, 2, line with { Quantity = 19 }), admin, false));
        Assert.Equal(482_000_000, Stock());
        Assert.Equal(2, Current().Revision);
        Assert.Empty(db.SaleDetails(id, admin).Adjustments);
    }

    [Fact]
    public void CashierViewerAndReplacedAdminCannotRefundOrAuthorizeLargeDiscounts()
    {
        var sale = db.CompleteSale(Sale(), admin);
        db.CountCash(new(Guid.NewGuid(), shift, 2, 14000), admin, true);
        var cashier = CashFixture.Login(db, identity, Guid.NewGuid());
        var drawer = db.OpenShift(new(Guid.NewGuid(), 5000), cashier);
        var request = Refund(500, 1, new ReturnItem(1, "Pound", 1, true)) with { ShiftId = drawer.OperationId };
        Assert.Throws<AccessDenied>(() => db.CompleteSale(Sale(new("Rebaja", new(6000))) with { ShiftId = drawer.OperationId }, cashier));
        Assert.Throws<AccessDenied>(() => db.AdjustSale(sale.SaleId, request, admin, false));
        Assert.Throws<AccessDenied>(() => db.AdjustSale(sale.SaleId, request, cashier, false));
        Assert.Throws<AccessDenied>(() => db.SaleDetails(sale.SaleId, cashier));
        var viewer = CashFixture.Login(db, identity, Guid.NewGuid(), "Viewer");
        Assert.Throws<AccessDenied>(() => db.AdjustSale(sale.SaleId, request, viewer, true));
        Assert.Equal(482_000_000, Stock());
    }

    [Fact]
    public void OfflineCashierLimitAppliesToCombinedPerLineDiscountsAndCannotBeForged()
    {
        db.CountCash(new(Guid.NewGuid(), shift, 1, 5000), admin, true);
        var now = DateTimeOffset.UtcNow;
        var user = new UserView(Guid.NewGuid(), "staff@example.test", "Staff", "Cashier", true, false, 500, 1);
        var grant = new CloudGrant(identity.TenantId, identity.StoreId, "staff", user, 1, now, now.AddHours(1));
        var login = db.BeginCloudSession(grant, "test");
        var cashier = db.AuthenticateCloudSession(login.AccessToken)!;
        var drawer = db.OpenShift(new(Guid.NewGuid(), 0), cashier);
        var sale = Sale(new("Promoción", new(BasisPoints: 500))) with { ShiftId = drawer.OperationId };
        var excessive = sale with { Discount = new("Promoción", new(451)) };
        Assert.Throws<AccessDenied>(() => db.CompleteSale(excessive, cashier));
        Assert.Throws<AccessDenied>(() => db.CompleteSale(excessive, cashier with { MaxDiscountBasisPoints = 10000 }));
        var stacked = new DiscountPlan("Promoción", new(BasisPoints: 300), [new(1, new(BasisPoints: 300))]);
        Assert.Throws<AccessDenied>(() => db.QuoteSale(new([new(feed, "Pound", 1), new(feed, "Pound", 17)], stacked), cashier));
        Assert.Throws<AccessDenied>(() => db.CompleteSale(sale with { Discount = stacked }, cashier));
        var receipt = Open().CompleteSale(sale, cashier);
        Assert.Equal(8550, receipt.TotalMinor);
        Assert.Equal(500, db.CashEntries(drawer.OperationId, 1, cashier).Single().DiscountLimitBasisPoints);
        db.RenewCloudSession(db.GetCloudSession(login.AccessToken)!, grant with
            { User = user with { MaxDiscountBasisPoints = 0, Version = 2 }, MembershipVersion = 2 }, "next");
        Assert.Throws<AccessDenied>(() => db.CompleteSale(sale with { OperationId = Guid.NewGuid() }, cashier));
        var latest = db.AuthenticateCloudSession(login.AccessToken)!;
        Assert.Throws<AccessDenied>(() => db.CompleteSale(sale with { OperationId = Guid.NewGuid() }, latest));
        Assert.Equal(482_000_000, Stock());
    }

    [Fact]
    public async Task SimultaneousRefundsCannotPayOutTwice()
    {
        var id = db.CompleteSale(Sale(), admin).SaleId;
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() =>
        {
            try { db.AdjustSale(id, Refund(9000, 2, new ReturnItem(1, "Pound", 18, true)), admin, false); return true; }
            catch (OperationConflict) { return false; }
        })));
        Assert.Single(results, ok => ok);
        Assert.Equal(500_000_000, Stock());
        Assert.Equal(5000, Current().ExpectedMinor);
        Assert.Equal(4, db.PendingCount());
    }

    [Fact]
    public void VersionSixUpgradeKeepsPaidReceiptsAndPendingEventsEligibleForReturn()
    {
        var request = Sale();
        var sale = db.CompleteSale(request, admin);
        var before = db.ReadPending(10);
        using (var connection = SqliteDatabase.Open(Path.Combine(folder, "pos.db"), key))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                DROP TABLE product_images; DROP TABLE image_objects; DROP TABLE recovery_events; DROP TABLE recovery_state; DROP TABLE sale_adjustments;
                ALTER TABLE operators DROP COLUMN max_discount_bps;
                ALTER TABLE sales DROP COLUMN discount_json;
                ALTER TABLE sales DROP COLUMN discount_minor;
                PRAGMA user_version=6;
                """;
            command.ExecuteNonQuery();
        }
        var upgraded = Open();
        Assert.Equal(before.ToArray(), upgraded.ReadPending(10).ToArray());
        Assert.Equal(sale, upgraded.CompleteSale(request, admin));
        var refund = Refund(500, 2, new ReturnItem(1, "Pound", 1, true));
        upgraded.AdjustSale(sale.SaleId, refund, admin, false);
        Assert.Equal(483_000_000, Stock());
        Assert.Equal(8500, upgraded.SaleDetails(sale.SaleId, admin).Available.CashMinor);
    }

    [Fact]
    public void RestoreRollsBackAnAlteredRefundAndReplaysTheOriginalWithoutEcho()
    {
        var id = db.CompleteSale(Sale(new("Rebaja", new(900))), admin).SaleId;
        var request = Refund(450, 2, new ReturnItem(1, "Pound", 1, true));
        var refund = db.AdjustSale(id, request, admin, false);
        var page = db.ReadPending(10).Select(e => new CloudChange(e.Sequence, e)).ToList();
        var last = page[^1];
        page[^1] = last with { Envelope = last.Envelope with { Payload = JsonSerializer.Serialize(refund with { TotalMinor = 451 }) } };
        var copy = identity with { DeviceId = Guid.NewGuid() };
        var target = new SqlitePosStore(Path.Combine(folder, "copy.db"), copy, key);
        target.Initialize();
        target.EnrollDevice(new(copy.DeviceId, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), true, 4));
        var actor = CashFixture.Login(target, copy, admin.Id, "Admin");
        Assert.Throws<RuleViolation>(() => target.ApplyPage(new(0, 4, 4, page)));
        Assert.Equal(0, target.CloudCursor());
        Assert.Empty(target.ListProducts());
        page[^1] = last;
        target.ApplyPage(new(0, 4, 4, page));
        Assert.Equal(refund.Cash, target.AdjustSale(id, request, actor, false).Cash);
        Assert.Equal(483_000_000, Assert.Single(target.ListProducts()).StockBase);
        Assert.Equal(0, target.PendingCount());
    }

    public void Dispose() { Directory.Delete(folder, true); CryptographicOperations.ZeroMemory(key); }
}
