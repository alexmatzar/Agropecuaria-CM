using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agropecuaria.Application;
using Microsoft.Data.Sqlite;

namespace Agropecuaria.Infrastructure;

public sealed record ServiceDataState(int Schema, long Sales, long Pending, string Fingerprint);

public sealed partial class SqlitePosStore
{
    public const int SchemaVersion = 10;

    private void ValidateExisting(SqliteConnection db, SqliteTransaction tx)
    {
        if ((long)Scalar(db, tx, "PRAGMA user_version")! != SchemaVersion)
            throw new InvalidOperationException("Esquema incompatible. Se requiere una migración separada y verificada.");
        var saved = Scalar(db, tx, "SELECT identity_json FROM installation WHERE singleton=1") as string;
        if (saved == null || JsonSerializer.Deserialize<InstallationIdentity>(saved) != identity)
            throw new InvalidOperationException("La instalación no corresponde a la base.");
        if (Scalar(db, tx, "SELECT 1 FROM replication_state WHERE singleton=1") is not 1L)
            throw new InvalidOperationException("Estado de replicación ausente.");
    }

    public void RequireExistingInstallation()
    {
        using var db = SqliteDatabase.Open(databasePath, databaseKey, readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        ValidateExisting(db, tx);
    }

    // Only used during maintenance. A single SQLite read transaction includes committed WAL pages.
    // Digest logical rows, not physical page offsets, checkpoint state, or the number of pending sales alone.
    public ServiceDataState InspectForUpdate()
    {
        if (databaseKey is not { Length: 32 }) throw new InvalidOperationException("Se requiere una base cifrada.");
        using var db = SqliteDatabase.Open(databasePath, databaseKey, readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        ValidateExisting(db, tx);
        if (Scalar(db, tx, "PRAGMA integrity_check") as string != "ok" || Scalar(db, tx, "PRAGMA foreign_key_check") != null)
            throw new InvalidDataException("No se pudo comprobar la integridad de los datos.");

        using var sha = SHA256.Create();
        using var sink = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
        using var writer = new BinaryWriter(sink, Encoding.UTF8, leaveOpen: true);
        var tables = new List<string>();
        using (var schema = Command(db, tx, "SELECT name,sql FROM sqlite_schema WHERE type='table' ORDER BY name"))
        using (var rows = schema.ExecuteReader())
        {
            while (rows.Read())
            {
                tables.Add(rows.GetString(0));
                writer.Write(rows.GetString(0));
                writer.Write(rows.GetString(1));
            }
        }
        foreach (var table in tables)
        {
            if (table == "clock_state") continue; // The running service writes it every minute; it is not data of the business.
            var name = table.Replace("\"", "\"\"");
            using var cmd = Command(db, tx, $"SELECT rowid,* FROM \"{name}\" ORDER BY rowid");
            using var rows = cmd.ExecuteReader();
            writer.Write(table);
            writer.Write(rows.FieldCount);
            while (rows.Read())
            {
                writer.Write(true);
                for (var i = 0; i < rows.FieldCount; i++)
                {
                    switch (rows.GetValue(i))
                    {
                        case DBNull: writer.Write((byte)0); break;
                        case long number: writer.Write((byte)1); writer.Write(number); break;
                        case string value: writer.Write((byte)2); writer.Write(value); break;
                        case byte[] bytes: writer.Write((byte)3); writer.Write(bytes.Length); writer.Write(bytes); break;
                        default: throw new InvalidDataException("Tipo de dato inesperado al verificar la instalación.");
                    }
                }
            }
            writer.Write(false);
        }
        writer.Flush();
        sink.FlushFinalBlock();
        return new(SchemaVersion, (long)Scalar(db, tx, "SELECT count(*) FROM sales")!, CountPending(db, tx),
            Convert.ToHexString(sha.Hash!));
    }
}
