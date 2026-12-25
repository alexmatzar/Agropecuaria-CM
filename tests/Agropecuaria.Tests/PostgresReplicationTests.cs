using System.Security.Cryptography;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Agropecuaria.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Agropecuaria.Tests;

[Trait("Category", "Supabase")]
public sealed class PostgresReplicationTests : IDisposable
{
    private readonly PostgresFixture database = new();
    private readonly string path = Path.Combine(Path.GetTempPath(), "agro-pg-" + Guid.NewGuid().ToString("N"));
    private readonly CloudDirectory directory;
    private readonly CloudReplication cloud;
    private readonly Membership owner;
    private readonly InstallationIdentity identity;
    private readonly SqlitePosStore source;
    private readonly ITestOutputHelper output;
    public PostgresReplicationTests(ITestOutputHelper output)
    {
        this.output = output;
        directory = database.Directory; owner = database.Bootstrap();
        identity = new(owner.TenantId, owner.StoreId, Guid.NewGuid(), "GTQ");
        cloud = new(database.Open);
        source = Local("source", identity);
    }
    private SqlitePosStore Local(string name, InstallationIdentity id)
    {
        var store = new SqlitePosStore(Path.Combine(path, name + ".db"), id, RandomNumberGenerator.GetBytes(32)); store.Initialize(); return store;
    }
    private RegisteredDevice Register(Guid? id = null, bool writer = true, bool replace = false, bool data = false) =>
        cloud.Register(owner, new(id ?? identity.DeviceId, writer, replace, data, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
    private DeviceIdentity Actor(RegisteredDevice device) => cloud.Authenticate(owner.TenantId, owner.StoreId, device.DeviceId, device.Secret)!;
    private List<SyncEnvelope> Events()
    {
        var product = source.CreateProduct(new(Guid.NewGuid(), Guid.NewGuid(), "Concentrado", "Weight", "Quintal", 5,
            [new("Pound", 500)], new("001234567890", "Alimento", "Marca", "Descripción")));
        var admin = CashFixture.Login(source, identity, owner.Id, "Admin", owner.Uid, owner.View.Username);
        var shift = source.OpenShift(new(Guid.NewGuid(), 0), admin);
        source.CompleteSale(new(Guid.NewGuid(), [new(product.Id, "Pound", 18)], shift.OperationId, new(9000)), admin);
        return source.ReadPending(100).ToList();
    }
    // Report physical growth including indexes and TOAST. Page allocation varies by server,
    // so assert business invariants, not a fixed number of bytes.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(8)]
    public void MeasureSaleFootprint(int lines)
    {
        const int count = 300;
        long Bytes() => database.Scalar<long>("""
            SELECT sum(pg_total_relation_size(c.oid))::bigint FROM pg_class c
            WHERE c.relnamespace = current_schema()::regnamespace AND c.relkind = 'r'
            """);
        var writer = Actor(Register());
        var admin = CashFixture.Login(source, identity, owner.Id, "Admin", owner.Uid, owner.View.Username);
        var products = Enumerable.Range(1, lines).Select(i => source.CreateProduct(new(Guid.NewGuid(),
            Guid.NewGuid(), $"Concentrado de prueba {i}", "Weight", "Quintal", 10, [new("Pound", 500)]))).ToList();
        var shift = source.OpenShift(new(Guid.NewGuid(), 0), admin);
        void SendPending()
        {
            foreach (var item in source.ReadPending(100))
            {
                var ack = cloud.Accept(writer, item);
                Assert.Equal(item.EventId, ack.EventId);
                source.Acknowledge(ack.EventId, DateTimeOffset.UtcNow);
            }
        }
        SendPending();
        var baseline = Bytes();
        for (var i = 1; i <= count; i++)
        {
            source.CompleteSale(new(Guid.NewGuid(), products.Select(p => new SaleLineInput(p.Id, "Pound", 1)).ToList(),
                shift.OperationId, new(500 * lines)), admin);
            if (i % 50 == 0) SendPending();
        }
        Assert.Equal(0, source.PendingCount());
        Assert.Equal(count, database.Scalar<long>("SELECT COUNT(*) FROM cloud_sales"));
        Assert.Equal(count + lines + 1, database.Scalar<long>("SELECT COUNT(*) FROM cloud_events"));
        var growth = Bytes() - baseline;
        var payload = database.Scalar<long>("SELECT sum(octet_length(envelope_json))::bigint FROM cloud_events WHERE cursor > " + (lines + 1));
        output.WriteLine($"lines={lines} sales={count} pg_bytes={growth} envelope_bytes={payload} bytes_per_sale={growth / count}");
    }

    [Fact]
    public void ReplacementFencesTheOldWriterAndReconcilesLostAndMissingSalesExactlyByEvent()
    {
        var file = Path.Combine(path, "original.db");
        var ring = Path.Combine(path, "keyring.json");
        var recovery = Path.Combine(path, "recovery.key");
        var folder = Path.Combine(path, "archive");
        var key = KeyVault.Create(ring, recovery, "Test only recovery phrase 93892!");
        var old = new SqlitePosStore(file, identity, key);
        old.Initialize();
        var registration = Register();
        old.EnrollDevice(registration);
        var writer = Actor(registration);
        var admin = CashFixture.Login(old, identity, owner.Id, "Admin", owner.Uid, owner.View.Username);
        var product = old.CreateProduct(new(Guid.NewGuid(), Guid.NewGuid(), "Concentrado", "Weight", "Quintal", 5, [new("Pound", 500)]));
        var shift = old.OpenShift(new(Guid.NewGuid(), 5000), admin);
        foreach (var e in old.ReadPending(10)) cloud.Accept(writer, e);
        old.ApplyPage(cloud.Pull(writer, 0, 100));
        var first = new CreateSaleRequest(Guid.NewGuid(), [new(product.Id, "Pound", 18)], shift.OperationId, new(10000));
        var second = new CreateSaleRequest(Guid.NewGuid(), [new(product.Id, "Pound", 2)], shift.OperationId, new(1000));
        var receipt = old.CompleteSale(first, admin);
        var nextReceipt = old.CompleteSale(second, admin);
        var pending = old.ReadPending(10);
        BackupArchive.Create(file, ring, key, folder, identity);
        cloud.Accept(writer, pending[0]); // Committed after the copy, receipt lost.
        var next = identity with { DeviceId = Guid.NewGuid() };
        var target = Local("second", next);
        var info = target.StageRestore(folder, recovery);
        var request = target.PrepareEnrollment(true, true, info.RecoveryId);
        Assert.Throws<OperationConflict>(() => cloud.Register(owner, request with
            { Recovery = request.Recovery! with { BaseHash = new string('0', 64) } }));
        Assert.NotNull(Actor(registration));
        var registered = cloud.Register(owner, request);
        Assert.Equal(registered, cloud.Register(owner, request));
        Assert.Null(Actor(registration));
        Assert.Throws<AccessDenied>(() => cloud.Accept(writer, pending[1]));
        Assert.Throws<OperationConflict>(() => cloud.Register(owner, request with { DeviceId = Guid.NewGuid() }));
        target.EnrollDevice(registered);
        var current = Actor(registered);
        target.ApplyPage(cloud.Pull(current, target.CloudCursor(), 100));
        Assert.False(target.IsReady());
        var resend = Assert.Single(target.ReadPending(10));
        Assert.Equal(pending[1] with { Sequence = 1, DeviceId = next.DeviceId }, resend);
        cloud.Accept(current, resend);
        cloud.Accept(current, resend);
        target.ApplyPage(cloud.Pull(current, target.CloudCursor(), 100));
        Assert.True(target.IsReady());
        Assert.Equal(new RecoveryProgress(info.RecoveryId, "Complete", 2, 1, 1, 0), target.RecoveryStatus());
        var actor = CashFixture.Login(target, next, owner.Id, "Admin", owner.Uid, owner.View.Username);
        Assert.Equal(receipt, target.CompleteSale(first, actor));
        Assert.Equal(nextReceipt, target.CompleteSale(second, actor));
        Assert.Equal(15000, Assert.Single(target.CashHistory(actor).Shifts).ExpectedMinor);
        Assert.Equal(480_000_000, Assert.Single(target.ListProducts()).StockBase);
        Assert.Equal(480_000_000, database.Scalar<long>("SELECT stock_base FROM cloud_products"));
        Assert.Equal(2, database.Scalar<long>("SELECT COUNT(*) FROM cloud_sales"));
        Assert.Equal(4, database.Scalar<long>("SELECT COUNT(*) FROM cloud_events"));
        CryptographicOperations.ZeroMemory(key);
    }

    [Fact]
    public void ImagesRequireAnAuthorizedReferenceAndDeviceInTheSameStore()
    {
        var registered = Register();
        var writer = Actor(registered);
        var reader = Actor(Register(Guid.NewGuid(), writer: false));
        var admin = CashFixture.Login(source, identity, owner.Id, "Admin", owner.Uid, owner.View.Username);
        var product = source.CreateProduct(new(Guid.NewGuid(), Guid.NewGuid(), "Test", "Count", "Piece", 1, [new("Piece", 100)]));
        var data = ImageCodec.Compress(ProductImageTests.Sample(), "image/png");
        var change = source.ChangeImage(product.Id, Guid.NewGuid(), data, admin);
        var hash = change.Hash!;
        var events = source.ReadPending(10);
        cloud.Accept(writer, events[0]);
        Assert.Throws<OperationConflict>(() => cloud.ImageKey(writer, hash, true));
        Assert.Throws<OperationConflict>(() => cloud.Accept(writer, events[1] with
            { Payload = JsonSerializer.Serialize(change with { OperatorId = Guid.NewGuid() }) }));
        cloud.Accept(writer, events[1]);
        cloud.Accept(writer, events[1]);
        Assert.Equal(1, database.Scalar<long>("SELECT count(*) FROM cloud_product_images"));
        Assert.Throws<RuleViolation>(() => cloud.ImageKey(writer, "../image", true));
        Assert.Throws<AccessDenied>(() => cloud.ImageKey(reader, hash, true));
        Assert.Throws<AccessDenied>(() => cloud.ImageKey(writer with { TenantId = Guid.NewGuid() }, hash, false));
        Assert.Equal(cloud.ImageKey(writer, hash, true), cloud.ImageKey(reader, hash, false));
        source.ChangeImage(product.Id, Guid.NewGuid(), null, admin);
        cloud.Accept(writer, source.ReadPending(10)[2]);
        Assert.Throws<OperationConflict>(() => cloud.ImageKey(reader, hash, false));
        cloud.Revoke(owner, writer.DeviceId);
        Assert.Throws<AccessDenied>(() => cloud.ImageKey(writer, hash, true));
    }

    [Fact]
    public void MigrationsAreTransactionalRepeatableAndDetectAlteredHistory()
    {
        using var connection = database.OpenOwner(); using var app = database.Open();
        CloudSchema.Migrate(connection); CloudSchema.Verify(app);
        Assert.Equal(11, database.Scalar<long>("SELECT COUNT(*) FROM cloud_schema_migrations"));
        database.Execute("UPDATE cloud_schema_migrations SET sha256='altered' WHERE version=1");
        Assert.Throws<InvalidOperationException>(() => CloudSchema.Migrate(connection));
        Assert.Throws<InvalidOperationException>(() => CloudSchema.Verify(app));
    }
    [Fact]
    public async Task ConcurrentDuplicatesAndLostReceiptsAreIdempotent()
    {
        var actor = Actor(Register()); var data = Events();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => cloud.Accept(actor, data[0]))));
        Assert.Throws<OperationConflict>(() => cloud.Accept(actor, data[2])); // Arrived before its predecessor.
        Assert.Equal(1, database.Scalar<long>("SELECT COUNT(*) FROM cloud_events"));
        cloud.Accept(actor, data[1]); cloud.Accept(actor, data[2]); cloud.Accept(actor, data[2]);
        Assert.Equal(3, database.Scalar<long>("SELECT COUNT(*) FROM cloud_events"));
        Assert.Equal(1, database.Scalar<long>("SELECT COUNT(*) FROM cloud_sales"));
        Assert.Equal(482_000_000, database.Scalar<long>("SELECT stock_base FROM cloud_products"));
        Assert.Equal(9_000, database.Scalar<long>("SELECT total_minor FROM cloud_sales"));
        Assert.Throws<OperationConflict>(() => cloud.Accept(actor, data[2] with { Payload = "{}" }));
    }
    [Fact]
    public void PurchasesAndAdjustmentsRequireMembershipAndReconcileBeforeAdvancing()
    {
        var writer = Actor(Register());
        foreach (var item in Events()) cloud.Accept(writer, item);
        var now = DateTimeOffset.UtcNow;
        var login = source.BeginCloudSession(new(identity.TenantId, identity.StoreId, owner.Uid,
            owner.View, owner.Version, now, now.AddHours(1)), "test");
        var admin = source.AuthenticateCloudSession(login.AccessToken)!;
        var id = Assert.Single(source.ListProducts()).Id;
        var purchase = source.RecordInventory(new(Guid.NewGuid(), "Purchase",
            [new(id, "Arroba", 2, 13500)], "Finca", "A-1"), admin);
        source.RecordInventory(new(Guid.NewGuid(), "Decrease", [new(id, "Ounce", 8)], Reason: "Merma"), admin);
        var events = source.ReadPending(100);
        var entry = events[3];
        Assert.Throws<OperationConflict>(() => cloud.Accept(writer, entry with
            { Payload = JsonSerializer.Serialize(purchase with { OperatorId = Guid.NewGuid() }) }));
        Assert.Throws<RuleViolation>(() => cloud.Accept(writer, entry with
            { Payload = JsonSerializer.Serialize(purchase with { TotalCostMinor = 1 }) }));
        Assert.Equal(3, database.Scalar<long>("SELECT head_cursor FROM cloud_replication"));
        Assert.Equal(482_000_000, database.Scalar<long>("SELECT stock_base FROM cloud_products"));
        var second = database.Add(owner, "other-admin", "second@example.test", "Second", "Admin");
        directory.SetPasswordChange(owner, second.Id, false);
        second = directory.Get(owner.TenantId, owner.StoreId, second.Uid)!;
        directory.Update(second, owner.Id, new("Viewer", true));
        Assert.Throws<OperationConflict>(() => cloud.Accept(writer, entry));
        Assert.Equal(3, database.Scalar<long>("SELECT head_cursor FROM cloud_replication"));
        directory.Update(second, owner.Id, new("Admin", true));
        cloud.Accept(writer, entry); cloud.Accept(writer, entry); cloud.Accept(writer, events[4]);
        Assert.Equal(531_500_000, database.Scalar<long>("SELECT stock_base FROM cloud_products"));
        Assert.Equal(2, database.Scalar<long>("SELECT COUNT(*) FROM cloud_inventory_documents"));
        Assert.Equal(4, database.Scalar<long>("SELECT COUNT(*) FROM cloud_inventory_movements"));
        Assert.Equal(5, database.Scalar<long>("SELECT head_cursor FROM cloud_replication"));
    }

    [Fact]
    public void CashRequiresCentralMembershipAndExactReconciliationBeforeAcknowledgement()
    {
        var writer = Actor(Register());
        var events = Events();
        cloud.Accept(writer, events[0]);
        var sale = BusinessEvents.Payload<SaleCompletedPayload>(events[2]);
        var historical = sale with { Cash = null, Sale = sale.Sale with { ShiftId = null, ChangeMinor = null } };
        Assert.Throws<OperationConflict>(() => cloud.Accept(writer, events[2] with
        {
            Sequence = 2, Kind = "SaleCompleted", Payload = JsonSerializer.Serialize(historical)
        }));
        var opening = BusinessEvents.Payload<CashEntry>(events[1]);
        Assert.Throws<OperationConflict>(() => cloud.Accept(writer, events[1] with
            { Payload = JsonSerializer.Serialize(opening with { OperatorId = Guid.NewGuid() }) }));
        cloud.Accept(writer, events[1]);
        var wrong = sale with { Cash = sale.Cash! with { ChangeMinor = 1 } };
        Assert.Throws<RuleViolation>(() => cloud.Accept(writer, events[2] with { Payload = JsonSerializer.Serialize(wrong) }));
        var second = database.Add(owner, "supervisor", "supervisor@example.test", "Second", "Admin");
        directory.SetPasswordChange(owner, second.Id, false);
        second = directory.Get(owner.TenantId, owner.StoreId, second.Uid)!;
        directory.Update(second, owner.Id, new("Viewer", true));
        Assert.Throws<OperationConflict>(() => cloud.Accept(writer, events[2]));
        Assert.Equal(500_000_000, database.Scalar<long>("SELECT stock_base FROM cloud_products"));
        Assert.Equal(2, database.Scalar<long>("SELECT head_cursor FROM cloud_replication"));
        Assert.Equal(0, database.Scalar<long>("SELECT count(*) FROM cloud_sales"));
        Assert.Equal(1, database.Scalar<long>("SELECT revision FROM cloud_cash_shifts"));
        directory.Update(second, owner.Id, new("Cashier", true));
        cloud.Accept(writer, events[2]);
        var admin = CashFixture.Login(source, identity, owner.Id, "Admin", owner.Uid, owner.Email);
        source.MoveCash(new(Guid.NewGuid(), opening.OperationId, 2, "Withdrawal", 1000, "Banco"), admin);
        var move = source.ReadPending(10)[3];
        Assert.Throws<OperationConflict>(() => cloud.Accept(writer, move));
        directory.Update(second, owner.Id, new("Admin", true));
        cloud.Accept(writer, move);
        var close = source.CountCash(new(Guid.NewGuid(), opening.OperationId, 3, 8000), admin, true);
        var last = source.ReadPending(10)[4];
        Assert.Throws<RuleViolation>(() => cloud.Accept(writer, last with
            { Payload = JsonSerializer.Serialize(close with { Shift = close.Shift with { ExpectedMinor = 1 } }) }));
        Assert.Equal(4, database.Scalar<long>("SELECT head_cursor FROM cloud_replication"));
        cloud.Accept(writer, last); cloud.Accept(writer, last);
        Assert.Equal(4, database.Scalar<long>("SELECT count(*) FROM cloud_cash_entries"));
        Assert.Equal(1, database.Scalar<long>("SELECT count(*) FROM cloud_cash_shifts WHERE closed"));
        Assert.Equal(482_000_000, database.Scalar<long>("SELECT stock_base FROM cloud_products"));
    }

    [Fact]
    public void CentralPermissionsDiscountAndRefundAreCheckedBeforeChangingStockOrCursor()
    {
        var writer = Actor(Register());
        var staff = database.Add(owner, "cashier-id", "cashier@example.test", "Cashier", "Cashier");
        directory.SetPasswordChange(owner, staff.Id, false);
        staff = directory.GetById(owner.TenantId, owner.StoreId, staff.Id)!;
        staff = directory.Update(owner, staff.Id, new("Cashier", true, 500, staff.Version));
        var now = DateTimeOffset.UtcNow;
        var login = source.BeginCloudSession(new(identity.TenantId, identity.StoreId, staff.Uid,
            staff.View, staff.Version, now, now.AddHours(1)), "test");
        var cashier = source.AuthenticateCloudSession(login.AccessToken)!;
        var product = source.CreateProduct(new(Guid.NewGuid(), Guid.NewGuid(), "Alimento", "Weight", "Quintal", 5, [new("Pound", 500)]));
        var shift = source.OpenShift(new(Guid.NewGuid(), 5000), cashier);
        var receipt = source.CompleteSale(new(Guid.NewGuid(), [new(product.Id, "Pound", 18)], shift.OperationId,
            new(10000), new("Promoción", new(BasisPoints: 500))), cashier);
        var admin = CashFixture.Login(source, identity, owner.Id, "Admin", owner.Uid, owner.Email);
        var refund = source.AdjustSale(receipt.SaleId,
            new(Guid.NewGuid(), shift.OperationId, 2, "Sobrante", new(475), [new(1, "Pound", 1, true)]), admin, false);
        var events = source.ReadPending(10);
        cloud.Accept(writer, events[0]); cloud.Accept(writer, events[1]);
        staff = directory.Update(owner, staff.Id, new("Cashier", true, 499, staff.Version));
        Assert.Throws<OperationConflict>(() => cloud.Accept(writer, events[2]));
        Assert.Equal(2, database.Scalar<long>("SELECT head_cursor FROM cloud_replication"));
        Assert.Equal(500_000_000, database.Scalar<long>("SELECT stock_base FROM cloud_products"));
        directory.Update(owner, staff.Id, new("Cashier", true, 500, staff.Version));
        var payload = BusinessEvents.Payload<SaleCompletedPayload>(events[2]);
        Assert.Throws<RuleViolation>(() => cloud.Accept(writer, events[2] with
            { Payload = JsonSerializer.Serialize(payload with { Discount = null }) }));
        cloud.Accept(writer, events[2]);
        var forged = refund with { Cash = refund.Cash with { OperatorId = staff.Id } };
        Assert.Throws<OperationConflict>(() => cloud.Accept(writer, events[3] with { Payload = JsonSerializer.Serialize(forged) }));
        var wrong = refund with { Lines = [refund.Lines[0] with { QuantityBase = 2000000 }] };
        Assert.Throws<RuleViolation>(() => cloud.Accept(writer, events[3] with { Payload = JsonSerializer.Serialize(wrong) }));
        Assert.Equal(3, database.Scalar<long>("SELECT head_cursor FROM cloud_replication"));
        Assert.Equal(482_000_000, database.Scalar<long>("SELECT stock_base FROM cloud_products"));
        cloud.Accept(writer, events[3]); cloud.Accept(writer, events[3]);
        Assert.Equal(483_000_000, database.Scalar<long>("SELECT stock_base FROM cloud_products"));
        Assert.Equal(1, database.Scalar<long>("SELECT count(*) FROM cloud_sale_adjustments"));
        Assert.Equal(450, database.Scalar<long>("SELECT discount_minor FROM cloud_sales"));
        Assert.Equal(4, database.Scalar<long>("SELECT head_cursor FROM cloud_replication"));
    }

    [Fact]
    public void FailedProjectionNeverConsumesEventSequenceOrCursor()
    {
        var actor = Actor(Register()); var data = Events(); cloud.Accept(actor, data[0]); cloud.Accept(actor, data[1]);
        var payload = BusinessEvents.Payload<SaleCompletedPayload>(data[2]);
        var invalid = data[2] with { Payload = JsonSerializer.Serialize(payload with { Sale = payload.Sale with { TotalMinor = 1 } }) };
        Assert.Throws<RuleViolation>(() => cloud.Accept(actor, invalid));
        Assert.Equal(2, database.Scalar<long>("SELECT head_cursor FROM cloud_replication"));
        Assert.Equal(0, database.Scalar<long>("SELECT COUNT(*) FROM cloud_sales"));
        Assert.Equal(500_000_000, database.Scalar<long>("SELECT stock_base FROM cloud_products"));
        cloud.Accept(actor, data[2]); Assert.Equal(3, database.Scalar<long>("SELECT head_cursor FROM cloud_replication"));
    }
    [Fact]
    public void PullRecoversEncryptedNewInstallationWithoutEchoOrRepeatedStockChanges()
    {
        var actor = Actor(Register()); foreach (var item in Events()) cloud.Accept(actor, item);
        var next = identity with { DeviceId = Guid.NewGuid() };
        var registration = Register(next.DeviceId, writer: false);
        var target = Local("target", next); target.EnrollDevice(registration);
        var page = cloud.Pull(Actor(registration), 0, 100); target.ApplyPage(page); target.ApplyPage(page);
        Assert.Equal(482_000_000, Assert.Single(target.ListProducts()).StockBase);
        Assert.Equal(9_000, Assert.Single(target.ListSales()).TotalMinor); Assert.Equal(0, target.PendingCount());
        Assert.Equal(3, target.CloudCursor()); Assert.Equal("001234567890", Assert.Single(target.ListProducts()).Details!.Barcode);
    }
    [Fact]
    public void DeviceSecretsCannotAuthorizeOtherTenantsAndRevocationIsEnforced()
    {
        var registration = Register(); var actor = Actor(registration);
        Assert.Null(cloud.Authenticate(Guid.NewGuid(), owner.StoreId, identity.DeviceId, registration.Secret));
        Assert.Null(cloud.Authenticate(owner.TenantId, Guid.NewGuid(), identity.DeviceId, registration.Secret));
        Assert.Null(cloud.Authenticate(owner.TenantId, owner.StoreId, identity.DeviceId, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
        var first = Events()[0];
        Assert.Throws<AccessDenied>(() => cloud.Accept(actor, first with { TenantId = Guid.NewGuid() }));
        Assert.Throws<AccessDenied>(() => cloud.Accept(actor, first with { StoreId = Guid.NewGuid() }));
        Assert.Throws<OperationConflict>(() => cloud.Pull(actor, 1, 50)); // A cursor ahead of the server is never answered as "nothing new".
        cloud.Revoke(owner, identity.DeviceId); Assert.Null(Actor(registration));
        Assert.Throws<AccessDenied>(() => cloud.Pull(actor, 0, 100));
    }
    [Fact]
    public void OnlyOneWriterIsAllowedAndReplacementMustBeExplicit()
    {
        var old = Register(); var data = Events(); cloud.Accept(Actor(old), data[0]);
        Assert.Throws<OperationConflict>(() => Register(Guid.NewGuid()));
        Assert.Throws<OperationConflict>(() => Register(Guid.NewGuid(), replace: true, data: true));
        var next = Register(Guid.NewGuid(), replace: true);
        Assert.Null(Actor(old)); Assert.NotNull(Actor(next));
        var replica = Register(Guid.NewGuid(), writer: false);
        Assert.Throws<AccessDenied>(() => cloud.Accept(Actor(replica), data[2] with { DeviceId = replica.DeviceId }));
        Assert.Single(cloud.Pull(Actor(next), 0, 100).Changes);
    }
    [Fact]
    public void EnrollmentRetryUsesSameSecretAndCannotReanimateRevokedDevice()
    {
        var request = new RegisterDeviceRequest(identity.DeviceId, true, false, false, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var device = cloud.Register(owner, request); Assert.Equal(device, cloud.Register(owner, request));
        Assert.Throws<OperationConflict>(() => cloud.Register(owner, request with { Secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }));
        cloud.Revoke(owner, identity.DeviceId); Assert.Throws<OperationConflict>(() => cloud.Register(owner, request));
    }
    [Fact]
    public async Task LastAdministratorRemainsProtectedUnderConcurrentDemotions()
    {
        var other = database.Add(owner, "second-uid", "second@example.test", "Second", "Admin");
        directory.SetPasswordChange(owner, other.Id, false); other = directory.Get(owner.TenantId, owner.StoreId, other.Uid)!;
        var results = await Task.WhenAll(new[] { owner, other }.Select(actor => Task.Run(() =>
        {
            try { directory.Update(actor, actor.Id, new("Viewer", true)); return true; }
            catch (OperationConflict) { return false; }
        })));
        Assert.Single(results, v => v);
        Assert.Equal(1, database.Scalar<long>("SELECT COUNT(*) FROM cloud_memberships WHERE active=1 AND role='Admin'"));
    }
    [Fact]
    public void HistoricalArchiveReplicatesWithoutChangingOperationalSalesOrStock()
    {
        var actor = Actor(Register()); var data = Events(); foreach (var item in data) cloud.Accept(actor, item);
        source.ArchiveLegacyRecord(Guid.NewGuid(), new(new string('A', 64), "ventas", "1", "{\"total\":\"90\",\"ventashechas\":\"Texto original\"}"));
        cloud.Accept(actor, source.ReadPending(100)[3]);
        Assert.Equal(1, database.Scalar<long>("SELECT COUNT(*) FROM cloud_legacy_records"));
        Assert.Equal(1, database.Scalar<long>("SELECT COUNT(*) FROM cloud_sales"));
        Assert.Equal(482_000_000, database.Scalar<long>("SELECT stock_base FROM cloud_products"));
        var id = identity with { DeviceId = Guid.NewGuid() }; var registration = Register(id.DeviceId, writer: false);
        var restored = Local("history", id); restored.EnrollDevice(registration); restored.ApplyPage(cloud.Pull(Actor(registration), 0, 100));
        Assert.Single(restored.ListSales()); Assert.Equal(482_000_000, Assert.Single(restored.ListProducts()).StockBase);
    }
    public void Dispose() { database.Dispose(); if (Directory.Exists(path)) Directory.Delete(path, true); }
}
