namespace Agropecuaria.Contracts;

public sealed record ProductImageChange(Guid OperationId, Guid ProductId, Guid OperatorId, string? Hash);
public sealed record ImageTransferStatus(string State, long PendingUploads, long PendingDownloads);
public sealed record ImageReceipt(string Hash);
