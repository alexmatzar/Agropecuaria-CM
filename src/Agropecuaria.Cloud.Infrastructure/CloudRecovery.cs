using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Npgsql;

namespace Agropecuaria.Cloud.Infrastructure;

public sealed partial class CloudReplication
{
    // Run under the same store lock that fences the previous writer and registers its successor.
    private static void CheckRecovery(NpgsqlConnection db, NpgsqlTransaction tx, Membership actor,
        RegisterDeviceRequest request, RecoveryCheckpoint point, long head)
    {
        if (!request.CanWrite || !request.ReplaceWriter || point.RecoveryId == Guid.Empty || point.SourceDeviceId == Guid.Empty ||
            point.SourceDeviceId == request.DeviceId || point.BaseCursor < 0 || point.BaseCursor > head ||
            point.IncludedSequence < 0 || point.IncludedSequence > point.BaseCursor ||
            point.AcknowledgedSequence < point.IncludedSequence || point.LastSequence < point.AcknowledgedSequence)
            throw new OperationConflict("Punto de recuperación incompatible.");
        var scope = Scope(actor.TenantId, actor.StoreId);
        if (Scalar(db, tx, """
            SELECT 1 FROM cloud_devices WHERE tenant_id=@tenant AND store_id=@store
            AND (recovery_id=@snapshot OR (active AND can_write AND device_id<>@source))
            """, [.. scope, ("snapshot", point.RecoveryId), ("source", point.SourceDeviceId)]) != null)
            throw new OperationConflict("El respaldo ya se utilizó o pertenece a otro escritor.");
        var sequence = Scalar(db, tx, """
            SELECT last_sequence FROM cloud_devices WHERE tenant_id=@tenant AND store_id=@store
            AND device_id=@source AND can_write
            """, [.. scope, ("source", point.SourceDeviceId)]) as long?;
        if (sequence == null && (head != 0 || Scalar(db, tx, """
            SELECT 1 FROM cloud_devices WHERE tenant_id=@tenant AND store_id=@store AND can_write LIMIT 1
            """, scope) != null))
            throw new OperationConflict("No se reconoce al escritor del respaldo.");
        var last = sequence ?? 0;
        if (last < point.AcknowledgedSequence || head - point.BaseCursor != last - point.IncludedSequence)
            throw new OperationConflict("La secuencia del respaldo no concilia con el historial central.");
        if (point.BaseCursor == 0)
        {
            if (point.BaseHash != null) throw new OperationConflict("Inicio de historial inválido.");
        }
        else if (Scalar(db, tx, """
            SELECT content_hash FROM cloud_events WHERE tenant_id=@tenant AND store_id=@store AND cursor=@cursor
            """, [.. scope, ("cursor", point.BaseCursor)]) is not byte[] hash ||
            !string.Equals(point.BaseHash, Convert.ToHexString(hash), StringComparison.Ordinal))
            throw new OperationConflict("El historial de la sucursal difiere del respaldo.");
    }
}
