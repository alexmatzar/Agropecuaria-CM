using System.Security.Cryptography;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Agropecuaria.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Agropecuaria.Tests;

public sealed class DisasterRecoveryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "agro-dr-" + Guid.NewGuid().ToString("N"));
    private readonly InstallationIdentity original = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "GTQ");
    private readonly InstallationIdentity replacement;
    private readonly byte[] sourceKey, newKey = RandomNumberGenerator.GetBytes(32);
    private readonly SqlitePosStore source;
    private readonly OperatorIdentity cashier;
    private readonly Guid feed = Guid.NewGuid(), shift = Guid.NewGuid();
    private string Data => Path.Combine(root, "source");
    private string KeyFile => Path.Combine(Data, "security", "keyring.json");
    private string RecoveryKey => Path.Combine(root, "private.key");
    private string Database => Path.Combine(Data, "local.secure.db");
    private string Archive => Path.Combine(root, "archive");
    private string Target => Path.Combine(root, "new", "local.secure.db");

    public DisasterRecoveryTests()
    {
        replacement = original with { DeviceId = Guid.NewGuid() };
        sourceKey = KeyVault.Create(KeyFile, RecoveryKey, "Test only recovery phrase 93892!");
        source = new SqlitePosStore(Database, original, sourceKey);
        source.Initialize();
        source.EnrollDevice(new(original.DeviceId, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), true, 0));
        cashier = CashFixture.Login(source, original, Guid.NewGuid());
        source.CreateProduct(new(Guid.NewGuid(), feed, "Alimento", "Weight", "Quintal", 5, [new("Pound", 500)]));
        source.OpenShift(new(shift, 5000), cashier);
    }

    private SqlitePosStore Fresh(InstallationIdentity? id = null, string? path = null)
    {
        var result = new SqlitePosStore(path ?? Target, id ?? replacement, newKey);
        result.Initialize(); return result;
    }

    private BackupManifest Backup() => BackupArchive.Create(Database, KeyFile, sourceKey, Archive, original);
    private CreateSaleRequest Sale(decimal pounds) => new(Guid.NewGuid(), [new(feed, "Pound", pounds)], shift, new(10000));
    private static CloudChange Change(SyncEnvelope e) => new(e.Sequence, e);
    private void Register(SqlitePosStore db, Guid id, long head)
    {
        var request = db.PrepareEnrollment(true, true, id);
        Assert.Equal(request, db.PrepareEnrollment(true, true, id));
        db.EnrollDevice(new(replacement.DeviceId, request.Secret, true, head, id));
        Assert.False(db.IsReady());
    }

    [Fact]
    public void LostAckAndUnsentSaleSurviveCrashAtEachStageWithoutDuplicateCashOrStock()
    {
        var prefix = source.ReadPending(10);
        source.ApplyPage(new(0, 2, 2, prefix.Select(Change).ToList()));
        var first = Sale(18);
        var receipt = source.CompleteSale(first, cashier);
        var second = Sale(2);
        var secondReceipt = source.CompleteSale(second, cashier);
        var pending = source.ReadPending(10);
        var manifest = Backup();
        Assert.Equal(2, manifest.Pending);
        Assert.Equal(manifest, BackupArchive.Verify(Archive, RecoveryKey));
        var db = Fresh();
        var stage = db.StageRestore(Archive, RecoveryKey);
        Assert.Equal("AwaitingAdmin", stage.Stage);
        Assert.Equal(2, db.PendingCount());
        Assert.Null(db.Credential());
        Assert.Throws<OperationConflict>(() => db.PrepareEnrollment(true, true));
        Assert.Throws<OperationConflict>(() => db.PrepareEnrollment(true, true, Guid.NewGuid()));
        Assert.Throws<OperationConflict>(() => db.PrepareEnrollment(false, false, manifest.Id));
        Assert.Throws<OperationConflict>(() => db.CompleteSale(first, cashier));
        Register(db, manifest.Id, 3);
        Assert.Empty(db.ReadPending(10));
        Assert.Throws<ReplicationRejected>(() => db.ApplyPage(new(2, 2, 2, [])));
        Assert.Empty(db.ReadPending(10));
        var altered = pending[0] with { Payload = "{}" };
        Assert.Throws<OperationConflict>(() => db.ApplyPage(new(2, 3, 3, [Change(altered)])));
        Assert.Equal(2, db.CloudCursor());
        Assert.Equal(2, db.PendingCount());
        var page = new CloudChangePage(2, 3, 3, [Change(pending[0])]);
        db.ApplyPage(page); db.ApplyPage(page);
        db = Fresh();
        Assert.False(db.IsReady());
        Assert.Equal(1, db.RecoveryStatus()!.AlreadyDelivered);
        Assert.Equal(1, db.PendingCount());
        var retry = Assert.Single(db.ReadPending(10));
        Assert.Equal(pending[1] with { DeviceId = replacement.DeviceId, Sequence = 1 }, retry);
        db.Acknowledge(retry.EventId, DateTimeOffset.UtcNow);
        db = Fresh();
        Assert.False(db.IsReady());
        Assert.Equal("Uploading", db.RecoveryStatus()!.Stage);
        Assert.Throws<ReplicationRejected>(() => db.ApplyPage(new(3, 4, 4, [new(4, retry with { EventId = Guid.NewGuid() })])));
        Assert.False(db.IsReady());
        db.ApplyPage(new(3, 4, 4, [new(4, retry)]));
        db = Fresh();
        Assert.True(db.IsReady());
        Assert.Equal(new RecoveryProgress(manifest.Id, "Complete", 2, 1, 1, 0), db.RecoveryStatus());
        var actor = CashFixture.Login(db, replacement, cashier.Id);
        Assert.Equal(receipt, db.CompleteSale(first, actor));
        Assert.Equal(secondReceipt, db.CompleteSale(second, actor));
        Assert.Equal(480_000_000, Assert.Single(db.ListProducts()).StockBase);
        Assert.Equal(15000, Assert.Single(db.CashHistory(actor).Shifts).ExpectedMinor);
        Assert.Equal(2, db.ListSales().Count);
        Assert.Equal(0, db.PendingCount());
        db.CompleteSale(Sale(1), actor);
        Assert.Equal(2, Assert.Single(db.ReadPending(10)).Sequence);
        Assert.Throws<SqliteException>(() => SqliteDatabase.Open(Target, sourceKey));
    }

    [Fact]
    public void PreviousSchemaArchiveRestoresWithoutImageFieldsOrLostOperations()
    {
        using (var db = SqliteDatabase.Open(Database, sourceKey))
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "DROP TABLE product_images; DROP TABLE image_objects; PRAGMA user_version=8";
            cmd.ExecuteNonQuery();
        }
        var info = Backup();
        Assert.DoesNotContain("ConfirmedImages", File.ReadAllText(Path.Combine(Archive, "manifest.json")));
        var target = Fresh();
        target.StageRestore(Archive, RecoveryKey);
        Register(target, info.Id, 0);
        target.ApplyPage(new(0, 0, 0, []));
        var events = target.ReadPending(10);
        Assert.Equal(2, events.Count);
        target.ApplyPage(new(0, 2, 2, events.Select(Change).ToList()));
        Assert.True(target.IsReady());
        Assert.Equal(500_000_000, Assert.Single(target.ListProducts()).StockBase);
        Assert.Equal(0, target.ImageStatus("UpToDate").PendingUploads);
    }

    [Fact]
    public void AcknowledgedEventsCannotBeReissuedIfServerHistoryIsShorter()
    {
        var events = source.ReadPending(10);
        source.Acknowledge(events[0].EventId, DateTimeOffset.UtcNow);
        var archive = Backup();
        var db = Fresh(); db.StageRestore(Archive, RecoveryKey); Register(db, archive.Id, 1);
        Assert.Throws<ReplicationRejected>(() => db.ApplyPage(new(0, 0, 0, [])));
        Assert.False(db.IsReady());
        Assert.Empty(db.ReadPending(10));
        Assert.Equal(1, db.PendingCount());
        db.ApplyPage(new(0, 1, 1, [Change(events[0])]));
        Assert.Equal(events[1].EventId, Assert.Single(db.ReadPending(10)).EventId);
    }

    [Fact]
    public void ANewerCloudExtendsAnOlderBackupAndDoesNotReapplyThePrefix()
    {
        var archive = Backup();
        var sale = source.CompleteSale(Sale(18), cashier);
        var events = source.ReadPending(10);
        var db = Fresh();
        db.StageRestore(Archive, RecoveryKey); Register(db, archive.Id, 3);
        db.ApplyPage(new(0, 1, 3, [Change(events[0])]));
        db = Fresh();
        Assert.False(db.IsReady());
        Assert.Equal(1, db.PendingCount());
        db.ApplyPage(new(1, 3, 3, [Change(events[1]), Change(events[2])]));
        Assert.True(db.IsReady());
        Assert.Equal(sale, Assert.Single(db.ListSales()));
        Assert.Equal(482_000_000, Assert.Single(db.ListProducts()).StockBase);
        Assert.Equal(0, db.PendingCount());
        Assert.Equal(2, db.RecoveryStatus()!.AlreadyDelivered);
    }

    [Fact]
    public void EncryptedArchiveRejectsTamperingWrongKeyWrongStoreAndNonemptyDestination()
    {
        var manifest = Backup();
        Assert.False(File.Exists(Path.Combine(Archive, "private.key")));
        var envelope = JsonSerializer.Deserialize<KeyEnvelope>(File.ReadAllText(Path.Combine(Archive, "recovery-envelope.json")))!;
        Assert.Null(envelope.Local); Assert.Null(envelope.Dpapi);
        var file = Path.Combine(Archive, "local.secure.db");
        Assert.Throws<SqliteException>(() => SqliteDatabase.Open(file, readOnly: true));
        var other = Fresh(replacement with { StoreId = Guid.NewGuid() }, Path.Combine(root, "other.db"));
        Assert.Throws<OperationConflict>(() => other.StageRestore(Archive, RecoveryKey));
        Assert.Throws<OperationConflict>(() => source.StageRestore(Archive, RecoveryKey));
        var db = Fresh();
        var wrongKey = Path.Combine(root, "wrong.key");
        File.WriteAllText(wrongKey, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        Assert.ThrowsAny<CryptographicException>(() => db.StageRestore(Archive, wrongKey));
        var meta = Path.Combine(Archive, "manifest.json");
        var originalMeta = File.ReadAllText(meta);
        File.WriteAllText(meta, originalMeta.Replace(manifest.Id.ToString(), Guid.NewGuid().ToString()));
        Assert.ThrowsAny<CryptographicException>(() => db.StageRestore(Archive, RecoveryKey));
        File.WriteAllText(meta, originalMeta);
        db.CreateProduct(new(Guid.NewGuid(), Guid.NewGuid(), "Existing", "Count", "Piece", 1, [new("Piece", 100)]));
        Assert.Throws<OperationConflict>(() => db.StageRestore(Archive, RecoveryKey));
        Assert.Single(db.ListProducts());
        using (var stream = new FileStream(file, FileMode.Append)) stream.WriteByte(1);
        Assert.ThrowsAny<CryptographicException>(() => BackupArchive.Verify(Archive, RecoveryKey));
        Assert.Null(db.RecoveryStatus());
    }

    [Fact]
    public void MultiPageBacklogResumesAfterRestartWithAnOpenDrawerAndPartialAcknowledgements()
    {
        var prefix = source.ReadPending(10);
        source.ApplyPage(new(0, 2, 2, prefix.Select(Change).ToList()));
        for (var i = 0; i < 110; i++) source.CompleteSale(Sale(1), cashier);
        var all = source.ReadPending(200);
        source.Acknowledge(all[0].EventId, DateTimeOffset.UtcNow);
        var manifest = Backup();
        Assert.Equal(109, manifest.Pending);
        var db = Fresh();
        db.StageRestore(Archive, RecoveryKey);
        Register(db, manifest.Id, 57);
        db.ApplyPage(new(2, 52, 57, all.Take(50).Select(Change).ToList()));
        db = Fresh();
        Assert.Empty(db.ReadPending(100));
        Assert.Equal(60, db.PendingCount());
        db.ApplyPage(new(52, 57, 57, all.Skip(50).Take(5).Select(Change).ToList()));
        var retry = db.ReadPending(100);
        Assert.Equal(all.Skip(55).Select(e => e.EventId), retry.Select(e => e.EventId));
        var echo = retry.Select(e => new CloudChange(57 + e.Sequence, e)).ToList();
        db.ApplyPage(new(57, 107, 112, echo.Take(50).ToList()));
        db = Fresh();
        Assert.Equal(5, db.PendingCount());
        Assert.False(db.IsReady());
        db.ApplyPage(new(107, 112, 112, echo.Skip(50).ToList()));
        Assert.Equal(new RecoveryProgress(manifest.Id, "Complete", 109, 54, 55, 0), db.RecoveryStatus());
        Assert.Equal(390_000_000, Assert.Single(db.ListProducts()).StockBase);
        var actor = CashFixture.Login(db, replacement, cashier.Id);
        Assert.Equal(60000, Assert.Single(db.CashHistory(actor).Shifts).ExpectedMinor);
        Assert.True(db.IsReady());
    }

    [Fact]
    public async Task OnlineCopyCapturesWholeSalesWhileTheOriginalKeepsTrading()
    {
        var sales = Task.Run(() =>
        {
            for (var i = 0; i < 20; i++) source.CompleteSale(Sale(1), cashier);
        });
        var info = Backup();
        await sales;
        Assert.Equal(20, source.ListSales().Count);
        Assert.InRange(info.Pending, 2, 22);
        var db = Fresh();
        db.StageRestore(Archive, RecoveryKey);
        Register(db, info.Id, 0);
        db.ApplyPage(new(0, 0, 0, []));
        var resumed = db.ReadPending(100);
        Assert.Equal(info.Pending, resumed.Count);
        db.ApplyPage(new(0, resumed.Count, resumed.Count, resumed.Select(Change).ToList()));
        var count = info.Pending - 2;
        Assert.Equal(count, db.ListSales().Count);
        Assert.Equal((500 - count) * 1_000_000, Assert.Single(db.ListProducts()).StockBase);
        var actor = CashFixture.Login(db, replacement, cashier.Id);
        Assert.Equal(5000 + count * 500, Assert.Single(db.CashHistory(actor).Shifts).ExpectedMinor);
    }

    [Fact]
    public async Task DamagedLatestBackupIsReplacedEvenWithoutNewSales()
    {
        var service = new AutomaticBackups(Data, original, sourceKey, new());
        Assert.Null((await service.RunOnceAsync(false)).ErrorCode);
        var root = Path.Combine(Data, "backups");
        var originalFolder = Assert.Single(Directory.GetDirectories(root));
        File.AppendAllText(Path.Combine(originalFolder, "local.secure.db"), "corrupt");
        Assert.Null((await service.RunOnceAsync(false)).ErrorCode);
        var repaired = Assert.Single(Directory.GetDirectories(root), p => p != originalFolder);
        Assert.Equal(2, BackupArchive.Verify(repaired, RecoveryKey).Pending);
    }

    [Fact]
    public async Task RotationKeepsVerifiedCopiesAndMirrorFailureNeverBlocksSales()
    {
        var mirror = Path.Combine(root, "external");
        var backups = new AutomaticBackups(Data, original, sourceKey, new(1, 2, mirror));
        var first = await backups.RunOnceAsync(false);
        Assert.Equal("MirrorUnavailable", first.ErrorCode);
        Assert.NotNull(first.LastBackupUtc);
        var local = Path.Combine(Data, "backups");
        var foreign = Path.Combine(local, "pos-foreign");
        Directory.CreateDirectory(foreign);
        Directory.CreateDirectory(mirror);
        var mirrored = await backups.RunOnceAsync(false);
        Assert.Null(mirrored.ErrorCode);
        Assert.Equal(first.LastBackupUtc, mirrored.LastMirrorUtc);
        Assert.Equal(2, Directory.GetDirectories(local).Length);
        for (var i = 0; i < 3; i++)
        {
            source.CompleteSale(Sale(1), cashier);
            var current = await backups.RunOnceAsync(false);
            Assert.Null(current.ErrorCode);
            Assert.Equal(i + 3, current.PendingAtBackup);
        }
        Assert.True(Directory.Exists(foreign));
        Assert.Equal(3, Directory.GetDirectories(local).Length);
        var packages = Directory.GetDirectories(Assert.Single(Directory.GetDirectories(mirror)));
        Assert.Equal(2, packages.Length);
        Assert.Equal(5, packages.Max(p => BackupArchive.Verify(p, RecoveryKey).Pending));
        var afterRestart = new AutomaticBackups(Data, original, sourceKey, new(1, 2, mirror));
        Assert.Equal(backups.Status.LastBackupUtc, (await afterRestart.RunOnceAsync(false)).LastBackupUtc);
    }
    public void Dispose()
    {
        Directory.Delete(root, true);
        CryptographicOperations.ZeroMemory(sourceKey); CryptographicOperations.ZeroMemory(newKey);
    }
}
