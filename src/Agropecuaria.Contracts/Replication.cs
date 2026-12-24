namespace Agropecuaria.Contracts;

public sealed record RegisterDeviceRequest(Guid DeviceId, bool CanWrite, bool ReplaceWriter, bool HasLocalData, string Secret, RecoveryCheckpoint? Recovery = null);
public sealed record EnrollSyncRequest(bool CanWrite, bool ReplaceWriter, Guid? RecoveryId = null);
public sealed record RegisteredDevice(Guid DeviceId, string Secret, bool CanWrite, long HeadCursor, Guid? RecoveryId = null);
public sealed record CloudChange(long Cursor, SyncEnvelope Envelope);
public sealed record CloudChangePage(long FromCursor, long ThroughCursor, long HeadCursor, List<CloudChange> Changes,
    long? MembersVersion = null); // Grows with every change to a person of the store.
public sealed record SaleLineSnapshot(Guid ProductId, string Name, string Unit, decimal Quantity,
    long QuantityBase, long UnitPriceMinor, long TotalMinor);
public sealed record SaleCompletedPayload(SaleResult Sale, Guid? OperatorId, List<SaleLineSnapshot> Lines, CashEntry? Cash = null, DiscountPlan? Discount = null);
public sealed record LegacyRecordPayload(string SourceHash, string TableName, string RowKey, string RecordJson);
public sealed record ProductDetails(string? Barcode, string? Type, string? Brand, string? Description);
