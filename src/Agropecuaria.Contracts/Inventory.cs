namespace Agropecuaria.Contracts;

public sealed record InventoryLineInput(Guid ProductId, string Unit, decimal Quantity, long? UnitCostMinor = null);
public sealed record InventoryRequest(Guid OperationId, string Kind, List<InventoryLineInput> Lines,
    string? Supplier = null, string? Reference = null, string? Reason = null);
public sealed record InventoryLine(Guid ProductId, string Unit, decimal Quantity, long? UnitCostMinor,
    long? CostMinor, long BeforeBase, long DeltaBase, long AfterBase);
public sealed record InventoryDocument(Guid OperationId, string Kind, Guid OperatorId, DateTimeOffset RecordedAtUtc,
    string? Supplier, string? Reference, string? Reason, string Currency, long? TotalCostMinor, List<InventoryLine> Lines);
