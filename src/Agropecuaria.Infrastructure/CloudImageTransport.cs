using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;

namespace Agropecuaria.Infrastructure;

public sealed partial class CloudSyncTransport : IImageTransport
{
    public async Task UploadAsync(string hash, byte[] content, CancellationToken ct)
    {
        ImageCodec.Verify(hash, content);
        var path = $"images/{hash}";
        // If the receipt was lost or another product already uploaded this object, skip its bytes.
        using var check = await Send(HttpMethod.Head, path, null, ct);
        if (check.StatusCode == HttpStatusCode.OK && check.Headers.ETag?.Tag == $"\"{hash}\"") return;
        if (check.StatusCode != HttpStatusCode.NotFound) { RequireSuccess(check); throw new ReplicationRejected(); }
        using var data = new ByteArrayContent(content);
        data.Headers.ContentType = new MediaTypeHeaderValue("image/webp");
        using var result = await Send(HttpMethod.Put, path, data, ct);
        RequireSuccess(result);
        if ((await result.Content.ReadFromJsonAsync<ImageReceipt>(ct))?.Hash != hash) throw new ReplicationRejected();
    }

    public async Task<byte[]?> DownloadAsync(string hash, CancellationToken ct)
    {
        ProductImages.RequireHash(hash);
        using var result = await Send(HttpMethod.Get, $"images/{hash}", null, ct);
        if (result.StatusCode == HttpStatusCode.NotFound) return null;
        RequireSuccess(result);
        if (result.Content.Headers.ContentType?.MediaType != "image/webp") throw new ReplicationRejected();
        return await result.Content.ReadAsByteArrayAsync(ct);
    }

    private static void RequireSuccess(HttpResponseMessage response)
    {
        if (Outcome(response.StatusCode) == DeliveryOutcome.Unavailable) throw new CloudUnavailable("Almacenamiento temporalmente no disponible.");
        if (!response.IsSuccessStatusCode) throw new ReplicationRejected();
    }
}
