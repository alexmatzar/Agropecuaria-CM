using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Npgsql;

namespace Agropecuaria.Cloud.Infrastructure;

public sealed partial class CloudReplication
{
    // The caller holds the store lock. Today's central authorization is checked even for delayed offline events.
    // "decided" only requires that the person belonged to this store: a revoked operator exists, an invented one does not.
    private static (OperatorRole Role, int Limit) Permission(NpgsqlConnection db, NpgsqlTransaction tx, SyncEnvelope envelope, Guid id, bool decided = false)
    {
        using var command = Command(db, tx, """
            SELECT role,max_discount_bps,active,must_change FROM cloud_memberships WHERE tenant_id=@tenant AND store_id=@store
            AND operator_id=@actor FOR SHARE
            """, [.. Scope(envelope.TenantId, envelope.StoreId), ("actor", id.ToString())]);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new OperationConflict("El operador no pertenece a esta sucursal.", SyncCodes.OperatorUnknown);
        if (!decided && reader.GetInt32(2) != 1) throw new OperationConflict("El operador no está activo.", SyncCodes.OperatorRevoked);
        if (!decided && reader.GetInt32(3) != 0) throw new OperationConflict("El operador debe cambiar su contraseña.", SyncCodes.PasswordPending);
        return (Enum.Parse<OperatorRole>(reader.GetString(0)), reader.GetInt32(1));
    }
    private static void RequireAdminOperator(NpgsqlConnection db, NpgsqlTransaction tx, SyncEnvelope envelope, Guid id, bool decided)
    {
        if (Permission(db, tx, envelope, id, decided).Role != OperatorRole.Admin && !decided)
            throw new OperationConflict("Se requiere conciliación de permisos para este movimiento.", SyncCodes.RoleChanged);
    }
    private static void ApplyCash(NpgsqlConnection db, NpgsqlTransaction tx, SyncEnvelope envelope, bool decided, SaleCompletedPayload? sale = null)
    {
        var scope = Scope(envelope.TenantId, envelope.StoreId);
        var json = Scalar(db, tx, """
            SELECT e.entry_json::text FROM cloud_cash_shifts s JOIN cloud_cash_entries e
            ON (e.tenant_id,e.store_id,e.shift_id,e.revision)=(s.tenant_id,s.store_id,s.id,s.revision)
            WHERE s.tenant_id=@tenant AND s.store_id=@store AND NOT s.closed
            """, scope);
        var active = json == null ? null : JsonSerializer.Deserialize<CashEntry>((string)json)!.Shift;
        var adjustment = envelope.Kind is SaleAdjustments.Returned or SaleAdjustments.Voided
            ? SaleAdjustments.Validate(envelope, active, id => Receipt(db, tx, envelope, id), decided ? null : id => Permission(db, tx, envelope, id).Role) : null;
        var entry = adjustment?.Cash ?? CashLedger.Validate(envelope, active, sale, decided ? null : id => Permission(db, tx, envelope, id));
        if (decided) Permission(db, tx, envelope, entry.OperatorId, decided);
        var state = entry.Shift;
        if (entry.Kind == CashLedger.Opened)
        {
            Execute(db, tx, """
                INSERT INTO cloud_cash_shifts(tenant_id,store_id,id,cashier_id,revision,closed)
                VALUES(@tenant,@store,@shift,@owner,1,false)
                """, [.. scope, ("shift", state.ShiftId), ("owner", state.CashierId)]);
            Execute(db, tx, "UPDATE cloud_devices SET legacy_sales=false WHERE tenant_id=@tenant AND store_id=@store AND legacy_sales", scope);
        }
        else if (Execute(db, tx, """
            UPDATE cloud_cash_shifts SET revision=revision+1,closed=@closed
            WHERE tenant_id=@tenant AND store_id=@store AND id=@shift AND revision=@previous AND NOT closed
            """, [.. scope, ("shift", state.ShiftId), ("closed", state.ClosedAtUtc != null), ("previous", state.Revision - 1)]) != 1)
            throw new OperationConflict("La caja cambió.");
        if (Execute(db, tx, """
            INSERT INTO cloud_cash_entries(tenant_id,store_id,shift_id,revision,operation_id,operator_id,kind,sale_id,
                change_minor,card_ref,transfer_ref,entry_json)
            VALUES(@tenant,@store,@shift,@revision,@op,@actor,@kind,@sale,@change,@card,@transfer,CAST(@json AS jsonb))
            ON CONFLICT DO NOTHING
            """, [.. scope, ("shift", state.ShiftId), ("revision", state.Revision), ("op", entry.OperationId),
                ("actor", entry.OperatorId), ("kind", entry.Kind), ("sale", entry.SaleId), ("change", entry.ChangeMinor),
                ("card", entry.Payment?.CardReference ?? entry.Refund?.Amounts.CardReference),
                ("transfer", entry.Payment?.TransferReference ?? entry.Refund?.Amounts.TransferReference),
                ("json", JsonSerializer.Serialize(entry))]) != 1)
            throw new OperationConflict("Movimiento o folio de pago ya registrado.");
        if (adjustment != null) SaveAdjustment(db, tx, envelope, adjustment);
    }
}
