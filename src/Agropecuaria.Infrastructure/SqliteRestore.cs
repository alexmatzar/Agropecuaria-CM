using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Microsoft.Data.Sqlite;

namespace Agropecuaria.Infrastructure;

public sealed partial class SqlitePosStore
{
    public RecoveryProgress StageRestore(string folder, string recoveryPath)
    {
        if (databaseKey is not { Length: 32 }) throw new OperationConflict("Se requiere una instalación cifrada nueva.");
        return BackupArchive.ReadVerified(folder, recoveryPath, Path.GetDirectoryName(Path.GetFullPath(databasePath))!, StageVerified);
    }

    private RecoveryProgress StageVerified(BackupManifest info, SqliteConnection source)
    {
        if (info.Installation.TenantId != identity.TenantId || info.Installation.StoreId != identity.StoreId ||
            info.Installation.Currency != identity.Currency || info.Installation.DeviceId == identity.DeviceId)
            throw new OperationConflict("Use un dispositivo nuevo del mismo negocio y sucursal.");
        var point = Checkpoint(source, info);
        using var db = Open(); using var tx = db.BeginTransaction();
        if (HasBusinessData(db, tx) || ReadRecovery(db, tx) != null || Scalar(db, tx, """
            SELECT 1 FROM replication_state WHERE credential IS NOT NULL OR registration_pending=1 OR cloud_cursor<>0
            OR EXISTS(SELECT 1 FROM operators) OR EXISTS(SELECT 1 FROM outbox) OR EXISTS(SELECT 1 FROM replication_inbox)
            OR EXISTS(SELECT 1 FROM sqlite_sequence WHERE name='outbox' AND seq>0)
            """) != null)
            throw new OperationConflict("Se requiere una instalación sin operadores, datos ni registro de sincronización.");
        // Only business records cross the boundary. Keep the new installation, encryption key and device ID.
        foreach (var table in new[] { "products", "prices", "product_details", "operations", "inventory_documents",
            "inventory_movements", "legacy_records", "legacy_blobs", "replication_inbox" })
            CopyRows(source, db, tx, table, $"SELECT * FROM {table} ORDER BY rowid");
        if (Scalar(source, null, "PRAGMA user_version") is >= 9L)
        {
            CopyRows(source, db, tx, "image_objects", "SELECT hash,content,confirmed,0 FROM image_objects");
            CopyRows(source, db, tx, "product_images", "SELECT product_id,hash,event_id FROM product_images");
        }
        CopyRows(source, db, tx, "sales", """
            SELECT id,total_minor,currency,recorded_at,NULL,COALESCE(source_operator_id,operator_id),discount_minor,discount_json
            FROM sales ORDER BY rowid
            """);
        foreach (var table in new[] { "sale_lines", "cash_shifts", "cash_entries", "sale_adjustments", "security_audit" })
            CopyRows(source, db, tx, table, $"SELECT * FROM {table} ORDER BY rowid");
        CopyRows(source, db, tx, "recovery_events", """
            SELECT sequence,event_id,kind,payload,created_at FROM outbox WHERE sequence>$seen ORDER BY sequence
            """, point.IncludedSequence);
        Execute(db, tx, "UPDATE replication_state SET cloud_cursor=$cursor,ready=0,can_write=0 WHERE singleton=1",
            ("$cursor", point.BaseCursor));
        Execute(db, tx, "INSERT INTO recovery_state(singleton,checkpoint,stage) VALUES(1,$point,'AwaitingAdmin')",
            ("$point", JsonSerializer.Serialize(point)));
        AuditWrite(db, tx, null, "RecoveryStaged", info.Id, Now);
        tx.Commit();
        return new(info.Id, "AwaitingAdmin", info.Pending, 0, 0, info.Pending);
    }

    private static RecoveryCheckpoint Checkpoint(SqliteConnection source, BackupManifest info)
    {
        var stamp = info.Stamp;
        long Value(string sql) => (long)Scalar(source, null, sql)!;
        var included = Value("""
            SELECT COALESCE(max(o.sequence),0) FROM outbox o JOIN replication_inbox i ON i.event_id=o.event_id
            """);
        var cursor = stamp.Cursor;
        var hash = Scalar(source, null, "SELECT content_hash FROM replication_inbox WHERE cursor=$cursor",
            ("$cursor", cursor)) as string;
        if (Value("PRAGMA user_version") is not (8 or 9 or 10) || cursor != Value("SELECT count(*) FROM replication_inbox") ||
            cursor > 0 && hash == null || included > stamp.LastAcknowledged ||
            included != Value("SELECT count(*) FROM outbox o JOIN replication_inbox i ON i.event_id=o.event_id") ||
            stamp.LastSequence != Value("SELECT count(*) FROM outbox") ||
            stamp.LastAcknowledged != Value("SELECT count(*) FROM outbox WHERE acknowledged_at IS NOT NULL") ||
            info.Pending != stamp.LastSequence - stamp.LastAcknowledged ||
            Value("SELECT count(*) FROM operations") != checked(cursor + (stamp.LastSequence - included)))
            throw new OperationConflict("El historial del respaldo contiene huecos. Se requiere conciliación.");
        return new(info.Id, info.Installation.DeviceId, cursor, hash, included, stamp.LastAcknowledged, stamp.LastSequence);
    }

    // Stream one row at a time across independent encrypted connections. Never export plaintext SQL.
    private static void CopyRows(SqliteConnection source, SqliteConnection db, SqliteTransaction tx,
        string table, string select, long? seen = null)
    {
        using var read = source.CreateCommand();
        read.CommandText = select;
        if (seen.HasValue) read.Parameters.AddWithValue("$seen", seen.Value);
        using var reader = read.ExecuteReader();
        using var write = db.CreateCommand(); write.Transaction = tx;
        var fields = Enumerable.Range(0, reader.FieldCount).Select(i => "$p" + i).ToArray();
        write.CommandText = $"INSERT INTO {table} VALUES({string.Join(',', fields)})";
        foreach (var field in fields) write.Parameters.AddWithValue(field, DBNull.Value);
        write.Prepare();
        while (reader.Read())
        {
            for (var i = 0; i < fields.Length; i++) write.Parameters[i].Value = reader.GetValue(i);
            write.ExecuteNonQuery();
        }
    }
}
