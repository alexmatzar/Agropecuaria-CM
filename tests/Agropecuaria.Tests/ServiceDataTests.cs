using System.Security.Cryptography;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Infrastructure;
using Xunit;

namespace Agropecuaria.Tests;

public sealed class ServiceDataTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "agro-update-" + Guid.NewGuid().ToString("N"));
    private readonly InstallationIdentity identity = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "GTQ");
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private string FileName => Path.Combine(root, "local.secure.db");

    private static void Seed(SqlitePosStore db, InstallationIdentity installation)
    {
        Assert.False(db.HasBusinessData());
        db.EnrollDevice(new(installation.DeviceId, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), true, 0));
        var cashier = CashFixture.Login(db, installation, Guid.NewGuid());
        var feed = Guid.NewGuid();
        db.CreateProduct(new(Guid.NewGuid(), feed, "Concentrado", "Weight", "Quintal", 5, [new("Pound", 500)]));
        var shift = db.OpenShift(new(Guid.NewGuid(), 5000), cashier);
        var order = new CreateSaleRequest(Guid.NewGuid(), [new(feed, "Pound", 18)], shift.OperationId, new(10000));
        var receipt = db.CompleteSale(order, cashier);
        Assert.Equal(receipt, db.CompleteSale(order, cashier));
        Assert.Equal(482_000_000, Assert.Single(db.ListProducts()).StockBase);
        Assert.Equal(14000, Assert.Single(db.CashHistory(cashier).Shifts).ExpectedMinor);
        Assert.Equal(3, db.PendingCount());
    }

    private sealed class Later : TimeProvider { public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddHours(1); }

    [Fact]
    public void RestartAndFailedUpdateKeepEveryEventEvenWithOpenWal()
    {
        var db = new SqlitePosStore(FileName, identity, key);
        db.Initialize();
        using var connection = SqliteDatabase.Open(FileName, key);
        Seed(db, identity);
        var before = db.InspectForUpdate();
        Assert.Equal(1, before.Sales);
        Assert.Equal(3, before.Pending);
        var pending = db.ReadPending(100);
        var existing = new SqlitePosStore(FileName, identity, key, existingOnly: true);
        existing.Initialize();
        Assert.Equal(before, existing.InspectForUpdate());
        Assert.Equal(pending, existing.ReadPending(100));
        Assert.Equal(db.Credential(), existing.Credential());
        // The service writes the time by itself every minute. An update must not take that for damaged data.
        new SqlitePosStore(FileName, identity, key, new Later(), existingOnly: true).RecordClock();
        using (var clock = connection.CreateCommand()) { clock.CommandText = "SELECT count(*) FROM clock_state"; Assert.Equal(1L, clock.ExecuteScalar()); }
        Assert.Equal(before, existing.InspectForUpdate());
        using var change = connection.CreateCommand();
        change.CommandText = "UPDATE outbox SET payload='{}' WHERE sequence=3";
        change.ExecuteNonQuery();
        var after = existing.InspectForUpdate();
        Assert.Equal(before.Pending, after.Pending);
        Assert.NotEqual(before.Fingerprint, after.Fingerprint);
    }

    [Fact]
    public void MissingDatabaseWrongInstallationAndChangedSchemaCannotInitializeOrMigrate()
    {
        Directory.CreateDirectory(root);
        var db = new SqlitePosStore(FileName, identity, key, existingOnly: true);
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(db.Initialize);
        Assert.False(File.Exists(FileName));
        new SqlitePosStore(FileName, identity, key).Initialize();
        var foreign = new SqlitePosStore(FileName, identity with { StoreId = Guid.NewGuid() }, key, existingOnly: true);
        Assert.Throws<InvalidOperationException>(foreign.Initialize);
        using var connection = SqliteDatabase.Open(FileName, key);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version=8";
        cmd.ExecuteNonQuery();
        Assert.Throws<InvalidOperationException>(db.Initialize);
        Assert.Throws<InvalidOperationException>(() => db.InspectForUpdate());
        cmd.CommandText = "PRAGMA user_version";
        Assert.Equal(8L, cmd.ExecuteScalar());
    }

    [WindowsFact, Trait("Category", "WindowsOnly")]
    public void SeedDisposableMsiFixture()
    {
        // Only the isolated MSI test sets this one-time device ID. Never ship a service seeding command.
        var device = Environment.GetEnvironmentVariable("AGRO_TEST_EMPTY_MSI_DEVICE");
        if (device == null)
        {
            var local = new SqlitePosStore(FileName, identity, key);
            local.Initialize();
            Seed(local, identity);
            return;
        }
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AgropecuariaCM");
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "service.json")));
        var installation = config.RootElement.GetProperty("Installation").Deserialize<InstallationIdentity>()!;
        Assert.Equal(Guid.Parse(device), installation.DeviceId);
        Assert.False(config.RootElement.GetProperty("Sync").GetProperty("Enabled").GetBoolean());
        var data = Path.Combine(folder, ".data");
        var liveKey = KeyVault.Unlock(Path.Combine(data, "security", "keyring.json"), null);
        try { Seed(new SqlitePosStore(Path.Combine(data, "local.secure.db"), installation, liveKey, existingOnly: true), installation); }
        finally { CryptographicOperations.ZeroMemory(liveKey); }
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(key);
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
