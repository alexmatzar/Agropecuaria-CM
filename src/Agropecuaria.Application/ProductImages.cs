using Agropecuaria.Contracts;
using Agropecuaria.Domain;

namespace Agropecuaria.Application;

public static class ProductImages
{
    public const string Event = "ProductImageChanged";
    public const int MaxInput = 8 * 1024 * 1024;
    public const int MaxBytes = 160 * 1024;
    public const int Edge = 1024;

    public static void RequireHash(string hash)
    {
        if (hash is not { Length: 64 } || hash.Any(c => !char.IsAsciiHexDigitUpper(c)))
            throw new RuleViolation("Identificador de imagen inválido.");
    }

    public static ProductImageChange Read(SyncEnvelope envelope)
    {
        var change = BusinessEvents.Payload<ProductImageChange>(envelope);
        if (change.OperationId != envelope.EventId || change.ProductId == Guid.Empty || change.OperatorId == Guid.Empty)
            throw new RuleViolation("Cambio de imagen inválido.");
        if (change.Hash != null) RequireHash(change.Hash);
        return change;
    }
}

public interface IImageTransport
{
    bool IsConfigured { get; }
    Task UploadAsync(string hash, byte[] content, CancellationToken ct);
    Task<byte[]?> DownloadAsync(string hash, CancellationToken ct);
}
