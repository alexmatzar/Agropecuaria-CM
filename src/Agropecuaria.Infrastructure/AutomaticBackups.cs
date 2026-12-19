using System.Security.Cryptography;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Microsoft.Data.Sqlite;

namespace Agropecuaria.Infrastructure;

public sealed record BackupPolicy(int IntervalMinutes = 5, int Keep = 24, string? MirrorDirectory = null, bool Enabled = true);

public sealed class AutomaticBackups
{
    private readonly string source, root;
    private readonly KeyEnvelope envelope;
    private readonly InstallationIdentity identity;
    private readonly byte[] key;
    private readonly BackupPolicy policy;
    private readonly SemaphoreSlim gate = new(1, 1);
    private volatile BackupStatus status;
    private BackupManifest? latest;

    public AutomaticBackups(string data, InstallationIdentity installation, byte[] databaseKey, BackupPolicy settings)
    {
        if (settings.IntervalMinutes is < 1 or > 1440 || settings.Keep is < 2 or > 365 ||
            settings.MirrorDirectory != null && !Path.IsPathFullyQualified(settings.MirrorDirectory))
            throw new ArgumentException("Configuración de respaldos inválida.");
        identity = installation;
        source = Path.Combine(data, BackupArchive.Database);
        envelope = KeyVault.RecoveryOnly(Path.Combine(data, "security", "keyring.json"));
        root = Path.Combine(data, "backups");
        key = databaseKey;
        policy = settings;
        status = new(settings.Enabled, settings.IntervalMinutes, null, null, settings.MirrorDirectory != null, null, null);
    }

    public BackupStatus Status => status;

    public async Task<BackupStatus> RunOnceAsync(bool force, CancellationToken ct = default)
    {
        if (!await gate.WaitAsync(0, ct)) throw new OperationConflict("Ya hay un respaldo en curso.");
        try
        {
            await Task.Run(() => Run(force), ct);
            return status;
        }
        finally { gate.Release(); }
    }

    private void Run(bool force)
    {
        var error = "BackupFailed";
        try
        {
            BackupArchive.PrivateDirectory(root);
            var previous = latest ?? Owned(root).FirstOrDefault();
            BackupStamp stamp;
            using (var db = SqliteDatabase.Open(source, key, readOnly: true)) stamp = BackupArchive.Stamp(db);
            var current = previous;
            if (!force && current != null && current.Stamp == stamp)
            {
                // An unchanged business state must not hide damage to the latest copy.
                var saved = Path.Combine(root, BackupArchive.Name(current.Id));
                try
                {
                    if (BackupArchive.Authenticate(saved, key) != current) throw new CryptographicException();
                    BackupArchive.CheckFiles(saved, current);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or CryptographicException or JsonException or FormatException)
                { current = null; }
            }
            if (force || current == null || current.Stamp != stamp)
            {
                var id = Guid.NewGuid();
                current = BackupArchive.Create(source, envelope, key, Path.Combine(root, BackupArchive.Name(id)), identity, id);
            }
            latest = current;
            status = status with { LastBackupUtc = current.CreatedAtUtc, PendingAtBackup = current.Pending, ErrorCode = null };
            if (current != previous) Prune(root, current);
            if (policy.MirrorDirectory is { } external)
            {
                error = "MirrorUnavailable";
                // An absent mount must not silently become another directory on the local disk.
                if (!Directory.Exists(external) || (File.GetAttributes(external) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Destino externo no disponible.");
                var mirror = Path.Combine(external, "AgropecuariaCM-" + identity.DeviceId.ToString("N"));
                BackupArchive.PrivateDirectory(mirror);
                var name = BackupArchive.Name(current.Id);
                var destination = Path.Combine(mirror, name);
                if (!Directory.Exists(destination))
                {
                    var temp = Path.Combine(mirror, ".copy-" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        BackupArchive.CopyPackage(Path.Combine(root, name), temp);
                        if (BackupArchive.Authenticate(temp, key) != current) throw new CryptographicException();
                        BackupArchive.CheckFiles(temp, current);
                        Directory.Move(temp, destination);
                    }
                    finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
                }
                else
                {
                    if (BackupArchive.Authenticate(destination, key) != current) throw new CryptographicException();
                    BackupArchive.CheckFiles(destination, current);
                }
                status = status with { LastMirrorUtc = current.CreatedAtUtc };
                Prune(mirror, current);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or SqliteException or
            JsonException or FormatException or InvalidDataException or OperationConflict)
        {
            status = status with { ErrorCode = ex is OperationConflict ? "BackupBlocked" : error };
        }
    }

    private IEnumerable<BackupManifest> Owned(string directory)
    {
        var snapshots = new List<BackupManifest>();
        foreach (var folder in Directory.EnumerateDirectories(directory, "pos-*"))
        {
            try
            {
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) continue;
                var info = BackupArchive.Authenticate(folder, key);
                if (info.Installation == identity && Path.GetFileName(folder) == BackupArchive.Name(info.Id))
                    snapshots.Add(info);
            }
            catch (Exception ex) when (ex is IOException or CryptographicException or FormatException or JsonException or InvalidDataException)
            { /* Never remove an unrecognized package. */ }
        }
        return snapshots.OrderByDescending(s => s.CreatedAtUtc);
    }

    private void Prune(string directory, BackupManifest current)
    {
        foreach (var old in Owned(directory).Skip(policy.Keep))
        {
            if (old.Id == current.Id || old.CreatedAtUtc >= current.CreatedAtUtc ||
                old.Stamp.LastOperation > current.Stamp.LastOperation || old.Stamp.Cursor > current.Stamp.Cursor) continue;
            var folder = Path.Combine(directory, BackupArchive.Name(old.Id));
            if (Directory.EnumerateFileSystemEntries(folder).Any(p => Path.GetFileName(p) is not
                (BackupArchive.Metadata or BackupArchive.Database or BackupArchive.Envelope))) continue;
            File.Delete(Path.Combine(folder, BackupArchive.Database));
            File.Delete(Path.Combine(folder, BackupArchive.Envelope));
            File.Delete(Path.Combine(folder, BackupArchive.Metadata));
            Directory.Delete(folder);
        }
    }
}
