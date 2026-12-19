using System.Security.Cryptography;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Agropecuaria.Infrastructure;
using Xunit;

namespace Agropecuaria.Tests;

public sealed class InventoryTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "agro-inventory-" + Guid.NewGuid().ToString("N"));
    private readonly InstallationIdentity identity = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "GTQ");
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private readonly SqlitePosStore store;
    private readonly OperatorIdentity actor;
    private readonly Guid feed = Guid.NewGuid(), tools = Guid.NewGuid();
    private SqlitePosStore Open()
    {
        var db = new SqlitePosStore(Path.Combine(folder, "local.db"), identity, key);
        db.Initialize(); return db;
    }
    private OperatorIdentity Login(SqlitePosStore db)
    {
        var now = DateTimeOffset.UtcNow;
        var session = db.BeginCloudSession(new(identity.TenantId, identity.StoreId, "admin",
            new(Guid.NewGuid(), "owner@example.test", "Admin", "Admin", true, false), 1, now, now.AddHours(1)), "test");
        return db.AuthenticateCloudSession(session.AccessToken)!;
    }
    public InventoryTests()
    {
        store = Open(); actor = Login(store);
        store.CreateProduct(new(Guid.NewGuid(), feed, "Alimento", "Weight", "Quintal", 5, [new("Pound", 500)]), actor);
        store.CreateProduct(new(Guid.NewGuid(), tools, "Palas", "Count", "Piece", 2, [new("Piece", 5000)]), actor);
    }
    private InventoryRequest Purchase() => new(Guid.NewGuid(), "Purchase",
        [new(feed, "Arroba", 1.5m, 3333), new(tools, "Hundred", 0.04m, 100000)], "Proveedor Á", "F-42");

    [Fact]
    public async Task ConcurrentRetryAndRestartKeepOneReceiptAndOriginalSalePrices()
    {
        var purchase = Purchase();
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => store.RecordInventory(purchase, actor))));
        Assert.All(results, doc => Assert.Equal(9000L, doc.TotalCostMinor));
        var reopened = Open();
        Assert.Equal(3, reopened.PendingCount());
        Assert.Single(reopened.ListInventory(actor));
        Assert.Single(reopened.Audit(actor), x => x.Action == Inventory.Event);
        Assert.Equal(537_500_000, reopened.ListProducts().Single(x => x.Id == feed).StockBase);
        Assert.Equal(6, reopened.ListProducts().Single(x => x.Id == tools).StockBase);
        var shift = reopened.OpenShift(new(Guid.NewGuid(), 0), actor);
        Assert.Equal(9000, reopened.CompleteSale(new(Guid.NewGuid(), [new(feed, "Pound", 18)], shift.OperationId, new(9000)), actor).TotalMinor);
        Assert.Throws<OperationConflict>(() => reopened.RecordInventory(purchase with { Reference = "F-43" }, actor));
        Assert.Throws<OperationConflict>(() => reopened.RecordInventory(purchase with
            { OperationId = Guid.NewGuid(), Supplier = " proveedor á ", Reference = "f-42" }, actor));
        Assert.Equal(5, reopened.PendingCount());
    }

    [Fact]
    public void VersionFourUpgradePreservesExistingSalesAndUnsentEvents()
    {
        var sale = new SaleResult(Guid.NewGuid(), 9000, "GTQ", DateTimeOffset.UtcNow);
        var payload = new SaleCompletedPayload(sale, actor.Id, [new(feed, "Alimento", "Pound", 18, 18000000, 500, 9000)]);
        using (var db = SqliteDatabase.Open(Path.Combine(folder, "local.db"), key))
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                ALTER TABLE operators DROP COLUMN max_discount_bps; DROP TABLE product_images; DROP TABLE image_objects; DROP TABLE recovery_events; DROP TABLE recovery_state; DROP TABLE sale_adjustments; ALTER TABLE sales DROP COLUMN discount_json; ALTER TABLE sales DROP COLUMN discount_minor; DROP TABLE cash_entries; DROP TABLE cash_shifts; DROP TABLE inventory_documents; PRAGMA user_version=4;
                INSERT INTO sales(id,total_minor,currency,recorded_at) VALUES($sale,9000,'GTQ',$time);
                UPDATE products SET stock_base=482000000 WHERE id=$feed;
                INSERT INTO outbox(event_id,kind,payload,created_at) VALUES($op,'SaleCompleted',$payload,$time);
                """;
            cmd.Parameters.AddWithValue("$sale", sale.SaleId.ToString());
            cmd.Parameters.AddWithValue("$time", sale.RecordedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$feed", feed.ToString());
            cmd.Parameters.AddWithValue("$op", Guid.NewGuid().ToString());
            cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(payload));
            cmd.ExecuteNonQuery();
        }
        var pending = store.ReadPending(10);
        var upgraded = Open();
        Assert.Empty(upgraded.CashHistory(actor).Shifts);
        Assert.Equal(sale, Assert.Single(upgraded.ListSales()));
        Assert.Equal(pending.ToArray(), upgraded.ReadPending(10).ToArray());
        var receipt = upgraded.RecordInventory(Purchase(), actor);
        Assert.Equal(482_000_000, receipt.Lines[0].BeforeBase);
        Assert.Equal(519_500_000, receipt.Lines[0].AfterBase);
    }

    [Fact]
    public void RejectsInvalidLinesAndInsufficientStockWithoutPartialEntries()
    {
        var request = new InventoryRequest(Guid.NewGuid(), "Decrease", [new(feed, "Ounce", 1), new(tools, "Piece", 3)], Reason: "Merma");
        Assert.Throws<OperationConflict>(() => store.RecordInventory(request, actor));
        Assert.Throws<RuleViolation>(() => store.RecordInventory(request with { Reason = " " }, actor));
        Assert.Throws<RuleViolation>(() => store.RecordInventory(request with { Lines = [new(tools, "Piece", .1m)] }, actor));
        Assert.Throws<RuleViolation>(() => store.RecordInventory(request with { Lines = [new(feed, "Piece", 1)] }, actor));
        Assert.Throws<RuleViolation>(() => store.RecordInventory(request with { Lines = [new(feed, "Pound", 1, 1)] }, actor));
        Assert.Throws<RuleViolation>(() => store.RecordInventory(Purchase() with { Lines = [new(feed, "Pound", 2)] }, actor));
        Assert.Throws<OverflowException>(() => store.RecordInventory(Purchase() with { Lines = [new(feed, "Pound", 2, long.MaxValue)] }, actor));
        Assert.Equal(2, store.PendingCount()); Assert.Empty(store.ListInventory(actor));
        Assert.Equal(500_000_000, store.ListProducts().Single(x => x.Id == feed).StockBase);
        var loss = store.RecordInventory(request with { Lines = [new(feed, "Ounce", 1)] }, actor);
        Assert.Equal(499_937_500, Assert.Single(loss.Lines).AfterBase);
        Assert.Null(loss.TotalCostMinor);
        var correction = store.RecordInventory(new(Guid.NewGuid(), "Increase", [new(feed, "Ounce", 1)], Reason: "Reconteo"), actor);
        Assert.Equal(500_000_000, Assert.Single(correction.Lines).AfterBase);
    }

    [Fact]
    public void InvalidFeedRollsBackWholePageAndReplayNeverDuplicatesInventory()
    {
        var request = Purchase();
        var receipt = store.RecordInventory(request, actor);
        var events = store.ReadPending(10).Select(e => new CloudChange(e.Sequence, e)).ToList();
        var replicaId = identity with { DeviceId = Guid.NewGuid() };
        var replica = new SqlitePosStore(Path.Combine(folder, "replica.db"), replicaId, RandomNumberGenerator.GetBytes(32));
        replica.Initialize();
        replica.EnrollDevice(new(replicaId.DeviceId, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), true, 3));
        var admin = Login(replica);
        Assert.Throws<OperationConflict>(() => replica.ListInventory(admin));
        var forged = receipt with { Lines = [receipt.Lines[0], receipt.Lines[1] with { AfterBase = 700 }] };
        var changed = events[2].Envelope with { Payload = JsonSerializer.Serialize(forged) };
        Assert.Throws<RuleViolation>(() => replica.ApplyPage(new(0, 3, 3, [events[0], events[1], new(3, changed)])));
        Assert.Empty(replica.ListProducts()); Assert.Equal(0, replica.CloudCursor());
        var page = new CloudChangePage(0, 3, 3, events);
        replica.ApplyPage(page); replica.ApplyPage(page);
        Assert.Equal(receipt.OperatorId, Assert.Single(replica.ListInventory(admin)).OperatorId);
        Assert.Equal(receipt.RecordedAtUtc, replica.RecordInventory(request, admin).RecordedAtUtc);
        Assert.Equal(0, replica.PendingCount());
        Assert.Equal(537_500_000, replica.ListProducts().Single(x => x.Id == feed).StockBase);
    }
    public void Dispose() => Directory.Delete(folder, true);
}
