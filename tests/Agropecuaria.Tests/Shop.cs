using System.Security.Cryptography;
using Agropecuaria.Application;
using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Agropecuaria.Infrastructure;
using Npgsql;
using Xunit;

namespace Agropecuaria.Tests;

// One store: an encrypted SQLite terminal, the real sync cycle and the central books in PostgreSQL as pos_app.
// Only HTTP is replaced, so a test can lose an answer at an exact point. CloudReviewProcessTests covers the real processes.
internal sealed class Shop : IDisposable
{
    public const string Reason = "Turno revisado con el cajero";
    private readonly string path = Path.Combine(Path.GetTempPath(), "agro-shop-" + Guid.NewGuid().ToString("N"));
    private readonly bool ownsDatabase;
    public PostgresFixture Database { get; }
    public CloudReplication Cloud { get; }
    public Membership Owner { get; }
    public InstallationIdentity Identity { get; private set; }
    public SqlitePosStore Store { get; private set; }
    public Line Network { get; private set; }
    public SyncCoordinator Sync { get; private set; }

    public sealed class Line(CloudReplication cloud, DeviceIdentity actor) : IChangeTransport
    {
        public DeviceIdentity Actor => actor;
        public bool Down { get; set; }
        public int LoseAnswers { get; set; } // The center commits and the terminal never hears about it.
        public int Requests { get; set; }
        public bool IsConfigured => true;
        public async Task<DeliveryOutcome> SendAsync(SyncEnvelope envelope, CancellationToken ct) => (await DeliverAsync(envelope, ct)).Outcome;
        public Task<Delivery> DeliverAsync(SyncEnvelope envelope, CancellationToken ct)
        {
            if (Down) throw new CloudUnavailable();
            Requests++;
            Delivery answer;
            try { answer = new(DeliveryOutcome.Accepted, Review: cloud.Submit(actor, envelope).Review); }
            catch (EventHeld ex) { answer = new(DeliveryOutcome.Held, ex.Reason ?? ex.Code, ex.State); }
            catch (OperationConflict ex) { answer = new(DeliveryOutcome.Rejected, ex.Code); }
            catch (RuleViolation ex) { answer = new(DeliveryOutcome.Rejected, ex.Code); }
            catch (AccessDenied) { answer = new(DeliveryOutcome.Unauthorized); }
            if (LoseAnswers > 0) { LoseAnswers--; throw new CloudUnavailable(); }
            return Task.FromResult(answer);
        }
        public Task<CloudChangePage> PullAsync(long after, CancellationToken ct)
        {
            if (Down) throw new CloudUnavailable();
            Requests++;
            try { return Task.FromResult(cloud.Pull(actor, after, 50)); }
            catch (AccessDenied) { throw new CloudIdentityRejected(); }
        }
    }

    public Shop(string name = "one", PostgresFixture? shared = null, Guid? tenant = null)
    {
        ownsDatabase = shared == null; Database = shared ?? new();
        Cloud = new(Database.Open); Owner = Database.Bootstrap(name + "-owner", name + "@example.test", tenant);
        Identity = new(Owner.TenantId, Owner.StoreId, Guid.NewGuid(), "GTQ");
        Store = Open("source", Identity, KeyVault.Create(KeyRing, RecoveryKey, "Test only recovery phrase 93892!"));
        (Network, Sync) = Connect(Store, Store.PrepareEnrollment(true, false));
    }
    public string KeyRing => Path.Combine(path, "keyring.json");
    public string RecoveryKey => Path.Combine(path, "recovery.key");
    private byte[] key = [];
    private string file = "";
    private SqlitePosStore Open(string name, InstallationIdentity id, byte[] secret)
    { key = secret; file = Path.Combine(path, name + ".db"); var store = new SqlitePosStore(file, id, secret); store.Initialize(); return store; }
    private (Line, SyncCoordinator) Connect(SqlitePosStore store, RegisterDeviceRequest request)
    {
        var device = Cloud.Register(Owner, request); store.EnrollDevice(device);
        var line = new Line(Cloud, Cloud.Authenticate(Owner.TenantId, Owner.StoreId, device.DeviceId, device.Secret)!);
        return (line, new(store, line, store));
    }
    // The service stops and starts again over the same encrypted file.
    public void Restart() { Store = Open(Path.GetFileNameWithoutExtension(file), Identity, key); Sync = new(Store, Network, Store); }
    public void Edit(string sql)
    { using var db = SqliteDatabase.Open(file, key); using var command = db.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery(); }
    public string Backup()
    {
        var folder = Path.Combine(path, "backup-" + Guid.NewGuid().ToString("N"));
        BackupArchive.Create(file, KeyRing, key, folder, Identity); return folder;
    }
    // The terminal is lost. A new installation recovers a backup and replaces the writer.
    public void ReplaceTerminal(string? backup)
    {
        Identity = Identity with { DeviceId = Guid.NewGuid() };
        Store = Open("target-" + Guid.NewGuid().ToString("N"), Identity, RandomNumberGenerator.GetBytes(32));
        var recovery = backup == null ? null : (Guid?)Store.StageRestore(backup, RecoveryKey).RecoveryId;
        (Network, Sync) = Connect(Store, Store.PrepareEnrollment(true, true, recovery));
    }

    public Membership Staff(string name, string role = "Cashier", int limit = 0)
    {
        var member = Database.Add(Owner, name, name + "@example.test", name, role, mustChange: false);
        return limit == 0 ? member : Database.Directory.Update(Owner, member.Id, new(role, true, limit, member.Version));
    }
    public Membership Change(Membership member, string role, bool active, int? limit = null)
    {
        var current = Database.Directory.GetById(member.TenantId, member.StoreId, member.Id)!;
        return Database.Directory.Update(Owner, member.Id, new(role, active, limit, limit == null ? null : current.Version));
    }
    public OperatorIdentity Login(Membership member)
    {
        var now = DateTimeOffset.UtcNow;
        var session = Store.BeginCloudSession(new(Identity.TenantId, Identity.StoreId, member.Uid, member.View, member.Version, now, now.AddHours(24)), "test");
        return Store.AuthenticateCloudSession(session.AccessToken)!;
    }
    public ProductView Product(string name = "Maíz", string dimension = "Weight", string unit = "Quintal", decimal stock = 5, params PriceInput[] prices) =>
        Store.CreateProduct(new(Guid.NewGuid(), Guid.NewGuid(), name, dimension, unit, stock, prices.Length == 0 ? [new("Pound", 500)] : [.. prices]));
    public SaleResult Sell(OperatorIdentity seller, Guid shift, ProductView product, decimal quantity = 1, PaymentInput? payment = null, DiscountPlan? discount = null) =>
        Store.CompleteSale(new(Guid.NewGuid(), [new(product.Id, product.Prices[0].Unit, quantity)], shift, payment ?? new(100_000), discount), seller);

    public List<ReviewItem> Reviews(bool all = false, Membership? admin = null)
    {
        var items = new List<ReviewItem>();
        for (long? after = 0; after != null;) { var page = Cloud.Reviews(admin ?? Owner, all, after.Value); items.AddRange(page.Items); after = page.Next; }
        return items;
    }
    public List<ReviewItem> Decide(string action, IEnumerable<Guid> ids, Guid? operation = null, Guid? reference = null, Membership? admin = null, string reason = Reason) =>
        Cloud.Decide(admin ?? Owner, new(operation ?? Guid.NewGuid(), action, [.. ids], reason, reference)).Items;

    public T Central<T>(string sql) => Database.Scalar<T>(sql.Replace("{here}", $"tenant_id='{Owner.TenantId}' AND store_id='{Owner.StoreId}'", StringComparison.Ordinal));
    public long Count(string table, string filter = "true") => Central<long>($"SELECT count(*) FROM {table} WHERE {{here}} AND {filter}");

    // The books of the terminal and of the center, compared fact by fact. Nothing here uses the code that applied them.
    public void AssertSameBooks()
    {
        using var db = SqliteDatabase.Open(file, key, readOnly: true);
        T Local<T>(string sql) { using var command = db.CreateCommand(); command.CommandText = sql; return (T)command.ExecuteScalar()!; }
        Assert.Equal(0, Store.PendingCount());
        foreach (var (local, central) in new[] { ("sales", "cloud_sales"), ("sale_lines", "cloud_sale_lines"), ("cash_entries", "cloud_cash_entries"), ("cash_shifts", "cloud_cash_shifts"),
            ("sale_adjustments", "cloud_sale_adjustments"), ("inventory_movements", "cloud_inventory_movements"), ("inventory_documents", "cloud_inventory_documents"), ("products", "cloud_products") })
            Assert.True(Local<long>("SELECT count(*) FROM " + local) == Count(central), local);
        Assert.Equal(Local<long>("SELECT count(*) FROM replication_inbox"), Count("cloud_events"));
        Assert.Equal(Count("cloud_events"), Central<long>("SELECT count(DISTINCT event_id) FROM cloud_events WHERE {here}"));
        Assert.Equal(Count("cloud_events"), Central<long>("SELECT head_cursor FROM cloud_replication WHERE {here}"));
        Assert.Equal(Local<long>("SELECT COALESCE(sum(total_minor),0) FROM sales"), Central<long>("SELECT COALESCE(sum(total_minor),0)::bigint FROM cloud_sales WHERE {here}"));
        Assert.Equal(Local<long>("SELECT COALESCE(sum(discount_minor),0) FROM sales"), Central<long>("SELECT COALESCE(sum(discount_minor),0)::bigint FROM cloud_sales WHERE {here}"));
        foreach (var product in Store.ListProducts())
        {
            Assert.Equal(product.StockBase, Central<long>($"SELECT stock_base FROM cloud_products WHERE {{here}} AND id='{product.Id}'"));
            Assert.Equal(product.StockBase, Central<long>($"SELECT sum(delta_base)::bigint FROM cloud_inventory_movements WHERE {{here}} AND product_id='{product.Id}'"));
        }
        foreach (var part in new[] { "ExpectedMinor", "SalesMinor", "NetCashMinor", "ChangeMinor", "CardMinor", "TransferMinor", "DiscountMinor", "RefundedCashMinor", "DepositsMinor", "WithdrawalsMinor" })
            Assert.Equal(Local<long>($"SELECT COALESCE(sum(json_extract(e.entry_json,'$.Shift.{part}')),0) FROM cash_entries e JOIN cash_shifts s ON s.id=e.shift_id AND s.revision=e.revision"),
                Central<long>($"SELECT COALESCE(sum((e.entry_json->'Shift'->>'{part}')::bigint),0)::bigint FROM cloud_cash_entries e JOIN cloud_cash_shifts s ON (s.tenant_id,s.store_id,s.id,s.revision)=(e.tenant_id,e.store_id,e.shift_id,e.revision) WHERE e.tenant_id='{Owner.TenantId}' AND e.store_id='{Owner.StoreId}'"));
    }
    public void Dispose() { if (ownsDatabase) Database.Dispose(); if (Directory.Exists(path)) Directory.Delete(path, true); }
}
