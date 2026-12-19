using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Microsoft.Data.Sqlite;

namespace Agropecuaria.Infrastructure;

public sealed partial class SqlitePosStore
{
    private static void InitializeImages(SqliteConnection db, SqliteTransaction tx) => Execute(db, tx, """
        CREATE TABLE image_objects (
            hash TEXT PRIMARY KEY CHECK(length(hash)=64),
            content BLOB CHECK(content IS NULL OR length(content) BETWEEN 1 AND 163840),
            confirmed INTEGER NOT NULL DEFAULT 0 CHECK(confirmed IN (0,1) AND (confirmed=0 OR content IS NOT NULL)),
            retry_after INTEGER NOT NULL DEFAULT 0
        ) STRICT;
        CREATE INDEX ix_image_pending ON image_objects(retry_after,hash) WHERE confirmed=0;
        CREATE TABLE product_images (
            product_id TEXT PRIMARY KEY REFERENCES products(id), hash TEXT NOT NULL REFERENCES image_objects(hash),
            event_id TEXT NOT NULL
        ) STRICT;
        CREATE INDEX ix_product_image_hash ON product_images(hash);
        PRAGMA user_version=9;
        """);

    public ProductImageChange ChangeImage(Guid productId, Guid operationId, byte[]? webp, OperatorIdentity admin)
    {
        RequireId(operationId);
        RequireId(productId);
        if (admin is not { Role: OperatorRole.Admin, MustChangePassword: false }) throw new AccessDenied();
        var hash = webp == null ? null : ImageCodec.Hash(webp);
        if (webp != null) ImageCodec.Verify(hash!, webp);
        var change = new ProductImageChange(operationId, productId, admin.Id, hash);
        return Transact<ProductImageChange>(operationId, ProductImages.Event, change, (db, tx, _) =>
        {
            SaveImage(db, tx, change, webp);
            return (change, change);
        }, admin);
    }

    private static ProductImageChange SaveImage(SqliteConnection db, SqliteTransaction tx, ProductImageChange change, byte[]? webp)
    {
        var product = change.ProductId.ToString();
        if (Scalar(db, tx, "SELECT 1 FROM products WHERE id=$id", ("$id", product)) == null)
            throw new RuleViolation("Producto inexistente.");
        var previous = Scalar(db, tx, "SELECT hash FROM product_images WHERE product_id=$id", ("$id", product)) as string;
        if (change.Hash is { } hash)
        {
            Execute(db, tx, """
                INSERT INTO image_objects(hash,content) VALUES($hash,$data)
                ON CONFLICT(hash) DO UPDATE SET content=excluded.content,retry_after=0
                WHERE image_objects.content IS NULL AND excluded.content IS NOT NULL
                """, ("$hash", hash), ("$data", (object?)webp ?? DBNull.Value));
            Execute(db, tx, """
                INSERT INTO product_images(product_id,hash,event_id) VALUES($id,$hash,$event)
                ON CONFLICT(product_id) DO UPDATE SET hash=excluded.hash,event_id=excluded.event_id
                """, ("$id", product), ("$hash", hash), ("$event", change.OperationId.ToString()));
        }
        else Execute(db, tx, "DELETE FROM product_images WHERE product_id=$id", ("$id", product));
        if (previous != null && previous != change.Hash)
            Execute(db, tx, "DELETE FROM image_objects WHERE hash=$hash AND NOT EXISTS(SELECT 1 FROM product_images WHERE hash=$hash)",
                ("$hash", previous));
        return change;
    }

    public byte[]? ProductImage(Guid product, OperatorIdentity actor)
    {
        using var db = Open(); using var tx = db.BeginTransaction(deferred: true);
        RequireSession(db, tx, actor);
        if (Scalar(db, tx, "SELECT ready FROM replication_state WHERE singleton=1") is not 1L)
            throw new OperationConflict("Restauración pendiente.");
        return Scalar(db, tx, """
            SELECT o.content FROM product_images p JOIN image_objects o ON p.hash=o.hash WHERE p.product_id=$id
            """, ("$id", product.ToString())) as byte[];
    }

    public ImageTransferStatus ImageStatus(string state)
    {
        using var db = Open();
        using var command = Command(db, null, "SELECT count(*) FILTER (WHERE content IS NOT NULL),count(*) FILTER (WHERE content IS NULL) FROM image_objects WHERE confirmed=0");
        using var reader = command.ExecuteReader(); reader.Read();
        return new(state, reader.GetInt64(0), reader.GetInt64(1));
    }

    public (string Hash, byte[]? Bytes)? NextImage()
    {
        using var db = Open();
        // Only send content once the server has accepted at least one link to it.
        using var command = Command(db, null, """
            SELECT o.hash,o.content FROM image_objects o WHERE confirmed=0 AND retry_after<=$now
            AND EXISTS(SELECT 1 FROM replication_state WHERE ready=1 AND registration_pending=0 AND credential IS NOT NULL
                AND (o.content IS NULL OR can_write=1))
            AND EXISTS(SELECT 1 FROM product_images p JOIN replication_inbox i ON i.event_id=p.event_id WHERE p.hash=o.hash)
            ORDER BY retry_after,hash LIMIT 1
            """, ("$now", Now.ToUnixTimeSeconds()));
        using var reader = command.ExecuteReader();
        return !reader.Read() ? null : (reader.GetString(0), reader.IsDBNull(1) ? null : (byte[])reader[1]);
    }

    public void ConfirmImage(string hash, byte[]? downloaded)
    {
        if (downloaded != null) ImageCodec.Verify(hash, downloaded);
        using var db = Open();
        // An in-flight reply can only complete the exact content, never a replacement.
        Execute(db, null, """
            UPDATE image_objects SET content=coalesce(content,$data),confirmed=1,retry_after=0
            WHERE hash=$hash AND (content IS NOT NULL OR $data IS NOT NULL)
            """, ("$data", (object?)downloaded ?? DBNull.Value), ("$hash", hash));
    }

    public void DeferImage(string hash)
    {
        using var db = Open();
        Execute(db, null, "UPDATE image_objects SET retry_after=$time WHERE hash=$hash AND confirmed=0",
            ("$time", Now.AddSeconds(10).ToUnixTimeSeconds()), ("$hash", hash));
    }
}
