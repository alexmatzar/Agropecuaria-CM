using Agropecuaria.Contracts;
using Agropecuaria.Domain;

namespace Agropecuaria.Application;

public static class SaleAdjustments
{
    public const string Returned = "SaleReturned", Voided = "SaleVoided";

    public static SaleDetails Details(Guid id, CashEntry payment, long total, long discount, DiscountPlan? plan,
        List<SaleLineSnapshot> items, List<SaleAdjustment> history)
    {
        var quote = SalePricing.Price(items, plan);
        if (payment.Kind != CashLedger.Paid || payment.SaleId != id || payment.Payment is not { } paid ||
            payment.ChangeMinor == null || quote.TotalMinor != total || quote.DiscountMinor != discount)
            throw new OperationConflict("No se pudo conciliar el recibo original.");
        checked
        {
            var cash = paid.CashTenderedMinor - payment.ChangeMinor.Value;
            var card = paid.CardMinor;
            var transfer = paid.TransferMinor;
            if (cash + card + transfer != total) throw new OperationConflict("El pago original no concilia.");
            foreach (var doc in history)
            {
                var refund = doc.Cash.Refund!.Amounts;
                cash -= refund.CashMinor;
                card -= refund.CardMinor;
                transfer -= refund.TransferMinor;
            }
            if (cash < 0 || card < 0 || transfer < 0) throw new OperationConflict("Saldo de reembolso inválido.");
            return new(id, payment.Shift.ShiftId, payment.Shift.CashierId, payment.OperatorId, payment.RecordedAtUtc,
                quote, plan, new(cash, card, transfer), history.Any(d => d.Cash.Kind == Voided), history);
        }
    }

    public static ReturnQuote Quote(SaleDetails sale, List<ReturnItem>? items, bool voidSale)
    {
        if (sale.Voided) throw new OperationConflict("La venta ya fue anulada.");
        if (voidSale)
        {
            if (items != null) throw new RuleViolation("La anulación siempre afecta la venta completa.");
            if (sale.Adjustments.Count != 0) throw new OperationConflict("Hay devoluciones previas.");
            items = sale.Original.Lines.Select(l => new ReturnItem(l.LineNumber, l.Item.Unit, l.Item.Quantity, true)).ToList();
        }
        if (items is not { Count: > 0 and <= 100 }) throw new RuleViolation("Indique las líneas que devuelve.");
        var prior = sale.Adjustments.SelectMany(d => d.Lines).GroupBy(l => l.Item.LineNumber)
            .ToDictionary(g => g.Key, g => g.Sum(l => l.QuantityBase));
        var seen = new HashSet<int>();
        List<AdjustmentLine> lines = [];
        foreach (var item in items)
        {
            if (item == null || item.LineNumber < 1 || item.LineNumber > sale.Original.Lines.Count ||
                !seen.Add(item.LineNumber) || !Enum.TryParse<SaleUnit>(item.Unit, out var unit) ||
                !Enum.IsDefined(unit) || unit.ToString() != item.Unit)
                throw new RuleViolation("Unidad o línea de devolución inválida o repetida.");
            var line = sale.Original.Lines[item.LineNumber - 1];
            var dimension = line.Item.Unit is "Piece" or "Hundred" ? ProductDimension.Count : ProductDimension.Weight;
            var quantity = Quantities.ToBase(dimension, unit, item.Quantity);
            var sold = line.Item.QuantityBase;
            var before = prior.GetValueOrDefault(item.LineNumber);
            if (quantity > sold - before) throw new OperationConflict("La cantidad supera lo pendiente de devolver.");
            // Cumulative entitlement avoids drift when a line is refunded over multiple visits.
            var accrued = SalePricing.Share(line.NetMinor, before + quantity, sold);
            var amount = accrued - SalePricing.Share(line.NetMinor, before, sold);
            if (line.NetMinor > 0 && (amount == 0 || before + quantity < sold && accrued == line.NetMinor))
                throw new RuleViolation("Agrupe la fracción con más cantidad para liquidar centavos completos.");
            lines.Add(new(item, line.Item.ProductId, quantity, amount));
        }
        var total = lines.Sum(l => l.RefundMinor);
        if (total <= 0) throw new RuleViolation("El ajuste requiere un importe positivo.");
        return new(total, lines, sale.Available);
    }

    public static SaleAdjustment Build(SaleDetails sale, CashShift? active, SaleAdjustmentRequest request, bool voidSale,
        Guid actor, OperatorRole role, DateTimeOffset now)
    {
        if (role != OperatorRole.Admin || actor == Guid.Empty) throw new AccessDenied();
        if (voidSale && sale.ShiftId != request.ShiftId)
            throw new OperationConflict("Para una venta de un turno anterior registre una devolución.");
        CashLedger.Reason(request.Reason, true);
        var quote = Quote(sale, request.Lines, voidSale);
        var refund = request.Refund;
        if (refund == null || refund.CashMinor < 0 || refund.CardMinor < 0 || refund.TransferMinor < 0 ||
            checked(refund.CashMinor + refund.CardMinor + refund.TransferMinor) != quote.TotalMinor)
            throw new RuleViolation("El reintegro debe coincidir con el importe calculado.");
        if (refund.CashMinor > quote.Available.CashMinor || refund.CardMinor > quote.Available.CardMinor ||
            refund.TransferMinor > quote.Available.TransferMinor)
            throw new OperationConflict("El reintegro supera lo disponible en el medio de pago original.");
        CashLedger.Reference(refund.CardMinor, refund.CardReference);
        CashLedger.Reference(refund.TransferMinor, refund.TransferReference);
        var shift = CashLedger.Next(active, request.ShiftId, request.ExpectedRevision);
        if (refund.CashMinor > shift.ExpectedMinor) throw new OperationConflict("Efectivo insuficiente en caja.");
        checked
        {
            shift = shift with
            {
                ExpectedMinor = shift.ExpectedMinor - refund.CashMinor,
                RefundedCashMinor = shift.RefundedCashMinor + refund.CashMinor,
                RefundedCardMinor = shift.RefundedCardMinor + refund.CardMinor,
                RefundedTransferMinor = shift.RefundedTransferMinor + refund.TransferMinor
            };
        }
        var entry = new CashEntry(request.OperationId, voidSale ? Voided : Returned, actor, role.ToString(), now, shift,
            Refund: new(sale.SaleId, request.Reason, refund));
        return new(sale.SaleId, quote.TotalMinor, quote.Lines, entry);
    }

    public static SaleAdjustment Validate(SyncEnvelope envelope, CashShift? active, Func<Guid, SaleDetails> lookup,
        Func<Guid, OperatorRole>? permission)
    {
        var doc = BusinessEvents.Payload<SaleAdjustment>(envelope);
        if (doc.SaleId == Guid.Empty || doc.Lines is not { Count: > 0 and <= 100 } || doc.Lines.Any(l => l?.Item == null) ||
            doc.Cash?.Shift == null || doc.Cash.Shift.Revision <= 1 || doc.Cash.Refund is not { } refund ||
            doc.Cash.OperatorId == Guid.Empty || doc.Cash.Role != "Admin")
            throw new OperationConflict("Se requiere conciliación del ajuste y sus permisos.");
        if (permission != null && permission(doc.Cash.OperatorId) != OperatorRole.Admin)
            throw new OperationConflict("Se requiere conciliación del ajuste y sus permisos.", SyncCodes.RoleChanged);
        var voidSale = envelope.Kind == Voided;
        var request = new SaleAdjustmentRequest(envelope.EventId, doc.Cash.Shift.ShiftId, doc.Cash.Shift.Revision - 1,
            refund.Reason, refund.Amounts, voidSale ? null : doc.Lines.Select(l => l.Item).ToList());
        var computed = Build(lookup(doc.SaleId), active, request, voidSale, doc.Cash.OperatorId, OperatorRole.Admin, envelope.CreatedAtUtc);
        if (doc.Cash != computed.Cash || doc.TotalMinor != computed.TotalMinor || !doc.Lines.SequenceEqual(computed.Lines))
            throw new RuleViolation("El ajuste no concilia con la venta y la caja.");
        return computed;
    }
}
