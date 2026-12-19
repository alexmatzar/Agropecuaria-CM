using System.Security.Cryptography;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Domain;
using Microsoft.Data.Sqlite;

namespace Agropecuaria.Infrastructure;

public sealed record BackupStamp(long LastOperation, long LastSequence, long LastAcknowledged, long Cursor, long LastAudit, long LastBlob,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    long ConfirmedImages = 0);
public sealed record BackupManifest(int Version, Guid Id, DateTimeOffset CreatedAtUtc, InstallationIdentity Installation,
    BackupStamp Stamp, long Pending, string DatabaseSha256, string EnvelopeSha256);
internal sealed record AuthenticatedManifest(BackupManifest Manifest, string Tag);

public static class BackupArchive
{
    internal const string Database = "local.secure.db", Envelope = "recovery-envelope.json", Metadata = "manifest.json";
    private static readonly string[] Files = [Database, Envelope, Metadata];
    internal static string Name(Guid id) => "pos-" + id.ToString("N");
    private static string Digest(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private static byte[] Tag(BackupManifest info, byte[] key)
    {
        var auth = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, info: "AgropecuariaCM/backup-manifest/v2"u8.ToArray());
        try { return HMACSHA256.HashData(auth, JsonSerializer.SerializeToUtf8Bytes(info)); }
        finally { CryptographicOperations.ZeroMemory(auth); }
    }

    internal static BackupStamp Stamp(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT COALESCE((SELECT max(rowid) FROM operations),0), COALESCE((SELECT max(sequence) FROM outbox),0),
                COALESCE((SELECT max(sequence) FROM outbox WHERE acknowledged_at IS NOT NULL),0),
                (SELECT cloud_cursor FROM replication_state), COALESCE((SELECT max(sequence) FROM security_audit),0),
                COALESCE((SELECT max(rowid) FROM legacy_blobs),0),
                (SELECT count(*) FROM recovery_state WHERE stage<>'Complete')
            """;
        using var reader = command.ExecuteReader(); reader.Read();
        if (reader.GetInt64(6) != 0) throw new OperationConflict("La recuperación todavía no concluye. Conserve el respaldo de origen.");
        using var images = db.CreateCommand();
        images.CommandText = "PRAGMA user_version";
        long count = 0;
        if ((long)images.ExecuteScalar()! >= 9)
        {
            images.CommandText = "SELECT count(*) FROM image_objects WHERE confirmed=1";
            count = (long)images.ExecuteScalar()!;
        }
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), count);
    }

    internal static void PrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Directorio de respaldo indirecto.");
    }

    public static BackupManifest Create(string source, string keyPath, byte[] key, string destination,
        InstallationIdentity identity) =>
        Create(source, KeyVault.RecoveryOnly(keyPath), key, destination, identity, Guid.NewGuid());

    internal static BackupManifest Create(string source, KeyEnvelope envelope, byte[] key, string destination,
        InstallationIdentity identity, Guid id)
    {
        var output = Path.GetFullPath(destination);
        if (Directory.Exists(output) || File.Exists(output)) throw new IOException("El destino ya existe.");
        var parent = Path.GetDirectoryName(output)!;
        PrivateDirectory(parent);
        var stage = Path.Combine(parent, ".creating-" + Guid.NewGuid().ToString("N"));
        PrivateDirectory(stage);
        try
        {
            var dbPath = Path.Combine(stage, Database);
            var envelopePath = Path.Combine(stage, Envelope);
            SqliteDatabase.Backup(source, dbPath, key);
            KeyVault.ExportRecoveryEnvelope(envelope, envelopePath);
            BackupStamp stamp;
            long pending;
            using (var copy = SqliteDatabase.Open(dbPath, key, readOnly: true))
            {
                stamp = Stamp(copy);
                using var check = copy.CreateCommand();
                check.CommandText = "SELECT identity_json FROM installation";
                if (JsonSerializer.Deserialize<InstallationIdentity>((string)check.ExecuteScalar()!) != identity)
                    throw new OperationConflict("La identidad del respaldo no coincide.");
                check.CommandText = "SELECT count(*) FROM outbox WHERE acknowledged_at IS NULL";
                pending = (long)check.ExecuteScalar()!;
                check.CommandText = """
                    SELECT (SELECT count(*) FROM sessions)+(SELECT count(*) FROM cloud_sessions)+
                        (SELECT count(*) FROM replication_state WHERE credential IS NOT NULL OR registration_pending=1)
                    """;
                if ((long)check.ExecuteScalar()! != 0) throw new IOException("El respaldo contiene sesiones o credenciales.");
            }
            var info = new BackupManifest(2, id, DateTimeOffset.UtcNow, identity, stamp, pending, Digest(dbPath), Digest(envelopePath));
            using (var file = new FileStream(Path.Combine(stage, Metadata), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, new AuthenticatedManifest(info, Convert.ToHexString(Tag(info, key))));
                file.Flush(true);
            }
            Directory.Move(stage, output);
            return info;
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
    }

    internal static BackupManifest Authenticate(string folder, byte[] key)
    {
        var path = Path.Combine(folder, Metadata);
        if (new FileInfo(path).Length > 16384) throw new InvalidDataException("Manifiesto demasiado grande.");
        var signed = JsonSerializer.Deserialize<AuthenticatedManifest>(File.ReadAllBytes(path));
        if (signed?.Manifest is not { Version: 2, Installation: not null, Stamp: not null } info || info.Id == Guid.Empty ||
            signed.Tag is not { Length: 64 } || !CryptographicOperations.FixedTimeEquals(Tag(info, key), Convert.FromHexString(signed.Tag)))
            throw new CryptographicException("Manifiesto inválido.");
        return info;
    }

    internal static void CheckFiles(string folder, BackupManifest info)
    {
        if (Digest(Path.Combine(folder, Database)) != info.DatabaseSha256 ||
            Digest(Path.Combine(folder, Envelope)) != info.EnvelopeSha256)
            throw new CryptographicException("Los archivos no pertenecen al respaldo.");
    }

    internal static void CopyPackage(string source, string destination)
    {
        PrivateDirectory(destination);
        foreach (var name in Files)
        {
            var path = Path.Combine(source, name);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("No se admiten enlaces en un respaldo.");
            if (name != Database && new FileInfo(path).Length > 16384) throw new InvalidDataException("Metadatos excesivos.");
            using var input = File.OpenRead(path);
            using var output = new FileStream(Path.Combine(destination, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
            output.Flush(true);
        }
    }

    // Work on a private copy of just the three authenticated files. Never attach a supplied WAL or journal.
    internal static T ReadVerified<T>(string folder, string recoveryPath, string workingRoot,
        Func<BackupManifest, SqliteConnection, T> use)
    {
        var stage = Path.Combine(workingRoot, ".verifying-" + Guid.NewGuid().ToString("N"));
        byte[]? key = null;
        try
        {
            CopyPackage(folder, stage);
            key = KeyVault.UnlockWithRecovery(Path.Combine(stage, Envelope), recoveryPath);
            var info = Authenticate(stage, key);
            CheckFiles(stage, info);
            using var db = SqliteDatabase.Open(Path.Combine(stage, Database), key, readOnly: true);
            using var check = db.CreateCommand();
            check.CommandText = "PRAGMA integrity_check";
            if ((string?)check.ExecuteScalar() != "ok") throw new IOException("Respaldo dañado.");
            check.CommandText = "PRAGMA foreign_key_check";
            if (check.ExecuteScalar() != null) throw new IOException("Referencias inválidas.");
            check.CommandText = "SELECT identity_json FROM installation";
            if (JsonSerializer.Deserialize<InstallationIdentity>((string)check.ExecuteScalar()!) != info.Installation || Stamp(db) != info.Stamp)
                throw new OperationConflict("La instalación o el estado del respaldo no coincide.");
            return use(info, db);
        }
        finally
        {
            if (key != null) CryptographicOperations.ZeroMemory(key);
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
        }
    }

    public static BackupManifest Verify(string folder, string recoveryPath) =>
        ReadVerified(folder, recoveryPath, Path.GetTempPath(), (info, _) => info);
}
