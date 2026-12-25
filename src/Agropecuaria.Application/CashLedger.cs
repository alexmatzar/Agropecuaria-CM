using Agropecuaria.Contracts;
using Agropecuaria.Domain;

namespace Agropecuaria.Application;

// One drawer per store. Every transition is recomputed locally, at ingestion and on restore.
public static class CashLedger
{
    public const string Opened = "CashOpened", Paid = "SalePaid", Counted = "CashCounted",
        Closed = "CashClosed", Moved = "CashMoved";

    public static CashEntry Open(CashShift? active, OpenShiftRequest request, Guid actor, DateTimeOffset now, OperatorRole role)
    {
        if (active != null) throw new OperationConflict("Ya existe un turno abierto.");
        if (request.OpeningMinor < 0 || actor == Guid.Empty || request.OperationId == Guid.Empty)
            throw new RuleViolation("Apertura de caja inválida.");
        return new(request.OperationId, Opened, actor, role.ToString(), now, new(request.OperationId, actor, now,
            request.OpeningMinor, 1, 0, 0, 0, 0, 0, 0, 0, 0, request.OpeningMinor));
    }

    internal static CashShift Next(CashShift? active, Guid shiftId, long? revision = null)
    {
        if (active == null || active.ClosedAtUtc != null || active.ShiftId != shiftId)
            throw new OperationConflict("El turno indicado no está abierto.");
        if (revision != null && revision != active.Revision)
            throw new OperationConflict("La caja cambió. Revise sus movimientos y repita el conteo.");
        return active with { Revision = checked(active.Revision + 1) };
    }

    public static CashEntry Pay(CashShift? active, Guid shiftId, Guid operation, Guid actor, DateTimeOffset now,
        Guid saleId, long total, PaymentInput payment, OperatorRole role, long discount, int limit)
    {
        var shift = Next(active, shiftId);
        if (actor != shift.CashierId) throw new AccessDenied();
        if (total <= 0 || payment == null || payment.CashTenderedMinor < 0 || payment.CardMinor < 0 || payment.TransferMinor < 0)
            throw new RuleViolation("Importes de cobro inválidos.");
        Reference(payment.CardMinor, payment.CardReference);
        Reference(payment.TransferMinor, payment.TransferReference);
        checked
        {
            var net = total - (payment.CardMinor + payment.TransferMinor);
            if (net < 0 || payment.CashTenderedMinor < net || (net == 0 && payment.CashTenderedMinor != 0))
                throw new RuleViolation("El pago no cubre exactamente la venta. Solo el efectivo admite vuelto.");
            var change = payment.CashTenderedMinor - net;
            shift = shift with
            {
                SalesCount = shift.SalesCount + 1, SalesMinor = shift.SalesMinor + total,
                DiscountMinor = shift.DiscountMinor + discount,
                NetCashMinor = shift.NetCashMinor + net, ChangeMinor = shift.ChangeMinor + change,
                CardMinor = shift.CardMinor + payment.CardMinor, TransferMinor = shift.TransferMinor + payment.TransferMinor,
                ExpectedMinor = shift.ExpectedMinor + net
            };
            return new(operation, Paid, actor, role.ToString(), now, shift, SaleId: saleId, Payment: payment, ChangeMinor: change,
                DiscountLimitBasisPoints: discount > 0 && role == OperatorRole.Cashier ? limit : null);
        }
    }

    internal static void Reference(long amount, string? reference)
    {
        if (amount == 0 && reference == null) return;
        if (amount == 0 || reference is not { Length: >= 4 and <= 12 } ||
            !reference.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '-') ||
            !reference.Any(char.IsAsciiLetterUpper) || !reference.Any(char.IsAsciiDigit))
            throw new RuleViolation("Use un folio externo de 4 a 12 caracteres con letras mayúsculas y números, sin datos bancarios.");
    }

    public static CashEntry Count(CashShift? active, CashCountRequest request, Guid actor, DateTimeOffset now, bool close, OperatorRole role)
    {
        var shift = Next(active, request.ShiftId, request.ExpectedRevision);
        var takeover = actor != shift.CashierId;
        if (takeover && !(role == OperatorRole.Admin && close)) throw new AccessDenied();
        if (request.CountedMinor < 0) throw new RuleViolation("Conteo negativo.");
        var difference = checked(request.CountedMinor - shift.ExpectedMinor);
        Reason(request.Reason, difference != 0 || takeover);
        var count = new CashCount(request.CountedMinor, difference, request.Reason);
        if (close) shift = shift with { ClosedAtUtc = now, Closing = count };
        return new(request.OperationId, close ? Closed : Counted, actor, role.ToString(), now, shift, Count: count);
    }

    public static CashEntry Move(CashShift? active, CashMovementRequest request, Guid actor, DateTimeOffset now, OperatorRole role)
    {
        if (role != OperatorRole.Admin) throw new AccessDenied();
        var shift = Next(active, request.ShiftId, request.ExpectedRevision);
        Reason(request.Reason, true);
        if (request.AmountMinor <= 0) throw new RuleViolation("El movimiento requiere un monto positivo.");
        checked
        {
            var amount = request.AmountMinor;
            shift = request.Direction switch
            {
                "Deposit" => shift with { DepositsMinor = shift.DepositsMinor + amount, ExpectedMinor = shift.ExpectedMinor + amount },
                "Withdrawal" when amount <= shift.ExpectedMinor =>
                    shift with { WithdrawalsMinor = shift.WithdrawalsMinor + amount, ExpectedMinor = shift.ExpectedMinor - amount },
                _ => throw new RuleViolation("Movimiento inválido o efectivo insuficiente.")
            };
        }
        return new(request.OperationId, Moved, actor, role.ToString(), now, shift, Movement: new(request.Direction, request.AmountMinor, request.Reason));
    }

    public static void Reason(string? reason, bool required)
    {
        if (!required && reason == null) return;
        if (reason == null || reason.Length > 200 || reason.Trim().Length < 4 || reason.Any(char.IsControl))
            throw new RuleViolation("Indique un motivo de 4 a 200 caracteres.");
    }

    private static void RequireCurrent(string kind, CashEntry entry, OperatorRole role, Guid? cashier, SaleCompletedPayload? sale,
        SaleQuote? pricing, (OperatorRole Role, int Limit) current)
    {
        if (pricing != null && role != current.Role) throw new OperationConflict("El rol que autorizó el descuento cambió.", SyncCodes.RoleChanged);
        try { if (pricing != null) SalePricing.Authorize(pricing, sale!.Discount, current.Role, current.Limit); }
        catch (AccessDenied) { throw new OperationConflict("Se requiere conciliación del permiso de descuento.", SyncCodes.DiscountLimit); }
        if (current.Role is not (OperatorRole.Admin or OperatorRole.Cashier) ||
            (kind == Moved || kind == Closed && cashier != entry.OperatorId) && current.Role != OperatorRole.Admin)
            throw new OperationConflict("Se requiere conciliación de permisos de caja.", SyncCodes.RoleChanged);
    }

    // The same question for an event that still waits for earlier ones, answered from its own content.
    public static void RequireCurrent(string kind, CashEntry entry, SaleCompletedPayload? sale, (OperatorRole Role, int Limit) current) =>
        RequireCurrent(kind, entry, Enum.TryParse<OperatorRole>(entry.Role, out var role) ? role : OperatorRole.Viewer, entry.Shift.CashierId, sale,
            sale?.Discount == null ? null : SalePricing.Price(sale.Lines, sale.Discount), current);

    public static CashEntry Validate(SyncEnvelope envelope, CashShift? active, SaleCompletedPayload? sale,
        Func<Guid, (OperatorRole Role, int Limit)>? currentRole)
    {
        var entry = sale == null ? BusinessEvents.Payload<CashEntry>(envelope) : sale.Cash;
        if (entry?.Shift == null || entry.OperatorId == Guid.Empty || entry.Shift.Revision < 1)
            throw new RuleViolation("Falta documento de caja.");
        var actor = entry.OperatorId;
        var role = entry.Role switch
        {
            "Admin" => OperatorRole.Admin,
            "Cashier" => OperatorRole.Cashier,
            _ => throw new RuleViolation("Rol de caja inválido.")
        };
        var pricing = sale?.Discount == null ? null : SalePricing.Price(sale.Lines, sale.Discount);
        // Only the cloud checks live membership. Restore, and an event that an administrator decided on, verify the historical role.
        if (currentRole != null) RequireCurrent(envelope.Kind, entry, role, active?.CashierId, sale, pricing, currentRole(actor));
        var id = envelope.EventId;
        var now = envelope.CreatedAtUtc;
        var shift = entry.Shift.ShiftId;
        var previous = entry.Shift.Revision - 1;
        CashEntry computed;
        try
        {
            if (pricing != null) SalePricing.Authorize(pricing, sale!.Discount, role, entry.DiscountLimitBasisPoints ?? 0);
            computed = envelope.Kind switch
            {
                Opened => Open(active, new(id, entry.Shift.OpeningMinor), actor, now, role),
                Paid when sale != null && sale.OperatorId == actor && sale.Sale.ShiftId == shift && entry.Payment != null =>
                    Pay(active, shift, id, actor, now, sale.Sale.SaleId, sale.Sale.TotalMinor, entry.Payment, role, sale.Sale.DiscountMinor, entry.DiscountLimitBasisPoints ?? 0),
                Counted or Closed when entry.Count is { } count =>
                    Count(active, new(id, shift, previous, count.CountedMinor, count.Reason), actor, now, envelope.Kind == Closed, role),
                Moved when entry.Movement is { } move =>
                    Move(active, new(id, shift, previous, move.Direction, move.AmountMinor, move.Reason), actor, now, role),
                _ => throw new RuleViolation("Documento de caja incompleto.")
            };
        }
        catch (AccessDenied) { throw new OperationConflict("El operador no está autorizado para este turno."); }
        if (entry != computed || sale?.Sale.ChangeMinor != computed.ChangeMinor)
            throw new RuleViolation("La caja no concilia con los movimientos anteriores.");
        return computed;
    }
}
