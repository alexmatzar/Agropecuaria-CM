using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Npgsql;

namespace Agropecuaria.Cloud.Infrastructure;

public sealed partial class CloudReplication
{
    private static void ApplyImage(NpgsqlConnection db, NpgsqlTransaction tx, SyncEnvelope envelope)
    {
        var change = ProductImages.Read(envelope);
        var scope = Scope(envelope.TenantId, envelope.StoreId);
        if (Scalar(db, tx, """
            SELECT role FROM cloud_memberships WHERE tenant_id=@tenant AND store_id=@store
            AND operator_id=@actor AND active=1 AND must_change=0 FOR SHARE
            """, [.. scope, ("actor", change.OperatorId.ToString())]) is not "Admin")
            throw new OperationConflict("Revisar permisos de edición de imágenes.");
        if (Scalar(db, tx, "SELECT 1 FROM cloud_products WHERE tenant_id=@tenant AND store_id=@store AND id=@id",
            [.. scope, ("id", change.ProductId)]) == null) throw new RuleViolation("Producto inexistente.");
        if (change.Hash == null)
            Execute(db, tx, "DELETE FROM cloud_product_images WHERE tenant_id=@tenant AND store_id=@store AND product_id=@id",
                [.. scope, ("id", change.ProductId)]);
        else Execute(db, tx, """
            INSERT INTO cloud_product_images(tenant_id,store_id,product_id,hash,event_id) VALUES(@tenant,@store,@id,@hash,@event)
            ON CONFLICT(tenant_id,store_id,product_id) DO UPDATE SET hash=excluded.hash,event_id=excluded.event_id
            """, [.. scope, ("id", change.ProductId), ("hash", change.Hash), ("event", change.OperationId)]);
    }

    // Never take a bucket name, file path, tenant or arbitrary object key from a request body.
    public string ImageKey(DeviceIdentity device, string hash, bool write)
    {
        ProductImages.RequireHash(hash);
        using var db = open(); using var tx = CloudScope.Store(db, device.TenantId, device.StoreId);
        var access = Device(db, tx, device);
        if (write && !access.CanWrite) throw new AccessDenied();
        if (Scalar(db, tx, "SELECT 1 FROM cloud_product_images WHERE tenant_id=@tenant AND store_id=@store AND hash=@hash LIMIT 1",
            [.. Scope(device.TenantId, device.StoreId), ("hash", hash)]) == null)
            throw new OperationConflict("No existe una referencia vigente a esta imagen.");
        return $"images/v1/{device.TenantId:N}/{device.StoreId:N}/{hash[..2]}/{hash}.webp";
    }
}
