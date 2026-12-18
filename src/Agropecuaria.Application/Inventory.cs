using Agropecuaria.Contracts;
using Agropecuaria.Domain;

namespace Agropecuaria.Application;

public static class Inventory
{
    public const string Event = "InventoryRecorded";

    public static string? PurchaseKey(string? value) => value?.Trim().Normalize().ToUpperInvariant();

    private static string Required(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > max || value.Any(char.IsControl))
            throw new RuleViolation("Faltan datos del documento o contienen caracteres no válidos.");
        return value.Trim();
    }

    public static InventoryDocument Build(InventoryRequest request, Guid actor, DateTimeOffset time,
        Func<Guid, (ProductDimension Dimension, long Stock)> lookup)
    {
        if (request.OperationId == Guid.Empty || actor == Guid.Empty || request.Lines is not { Count: > 0 and <= 100 })
            throw new RuleViolation("Se requiere una operación identificada con entre 1 y 100 líneas.");
        string? supplier = null, reference = null, reason = null;
        var purchase = request.Kind == "Purchase";
        if (purchase && request.Reason == null)
        {
            supplier = Required(request.Supplier, 150);
            reference = Required(request.Reference, 100);
        }
        else if (request.Kind is "Increase" or "Decrease" && request.Supplier == null && request.Reference == null)
            reason = Required(request.Reason, 500);
        else throw new RuleViolation("Tipo de movimiento o campos incompatibles.");

        long total = 0;
        var lines = new List<InventoryLine>();
        var products = new HashSet<Guid>();
        foreach (var line in request.Lines)
        {
            if (line == null || line.ProductId == Guid.Empty || !products.Add(line.ProductId))
                throw new RuleViolation("Cada producto debe aparecer una sola vez en el documento.");
            if (!Enum.TryParse<SaleUnit>(line.Unit, true, out var unit) ||
                !string.Equals(unit.ToString(), line.Unit, StringComparison.OrdinalIgnoreCase) || !Enum.IsDefined(unit))
                throw new RuleViolation("Unidad inválida.");
            if (purchase != line.UnitCostMinor.HasValue || line.UnitCostMinor < 0)
                throw new RuleViolation("Indique el costo por unidad únicamente para compras.");
            var (dimension, before) = lookup(line.ProductId);
            var amount = Quantities.ToBase(dimension, unit, line.Quantity);
            var delta = request.Kind == "Decrease" ? -amount : amount;
            var after = checked(before + delta);
            if (after < 0) throw new OperationConflict("El ajuste supera las existencias disponibles.");
            long? cost = line.UnitCostMinor is long price ? Quantities.LineTotalMinor(price, line.Quantity) : null;
            total = checked(total + (cost ?? 0));
            lines.Add(new(line.ProductId, unit.ToString(), line.Quantity, line.UnitCostMinor, cost, before, delta, after));
        }
        return new(request.OperationId, request.Kind, actor, time, supplier, reference, reason, "GTQ", purchase ? total : null, lines);
    }

    // Recompute the entire document from the receiving store's balances before applying any line.
    public static InventoryDocument Validate(SyncEnvelope envelope, Func<Guid, (ProductDimension, long)> lookup)
    {
        var doc = BusinessEvents.Payload<InventoryDocument>(envelope);
        if (envelope.Kind != Event || doc.Lines is not { Count: > 0 and <= 100 } || doc.Lines.Any(x => x == null))
            throw new RuleViolation("Documento de inventario inválido.");
        var inputs = doc.Lines.Select(x => new InventoryLineInput(x.ProductId, x.Unit, x.Quantity, x.UnitCostMinor)).ToList();
        var expected = Build(new(envelope.EventId, doc.Kind, inputs, doc.Supplier, doc.Reference, doc.Reason),
            doc.OperatorId, envelope.CreatedAtUtc, lookup);
        if (expected != (doc with { Lines = expected.Lines }) || !expected.Lines.SequenceEqual(doc.Lines))
            throw new RuleViolation("No coinciden los saldos, cantidades o importes de inventario.");
        return expected;
    }
}
