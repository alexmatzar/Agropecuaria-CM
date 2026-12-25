using Agropecuaria.Application;
using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;
using Agropecuaria.Infrastructure;

namespace Agropecuaria.Cloud.Api;

internal static class ImageEndpoints
{
    public static void Map(RouteGroupBuilder devices, CloudReplication cloud, IImageObjects storage)
    {
        var slots = new SemaphoreSlim(8);
        devices.MapMethods("/images/{hash}", ["GET", "HEAD", "PUT"], async (string hash, HttpContext context, CancellationToken ct) =>
        {
            var request = context.Request;
            var write = HttpMethods.IsPut(request.Method);
            if (!await slots.WaitAsync(0, ct)) { await CloudRateLimits.Reject(context); return Results.Empty; }
            try
            {
                var device = (DeviceIdentity)context.Items["device"]!;
                var key = cloud.ImageKey(device, hash, write);
                if (write)
                {
                    if (request.ContentType != "image/webp") return Results.StatusCode(415);
                    if (request.ContentLength is not (> 0 and <= ProductImages.MaxBytes)) return Results.StatusCode(413);
                    var bytes = new byte[request.ContentLength.Value];
                    await request.Body.ReadExactlyAsync(bytes, ct);
                    ImageCodec.Verify(hash, bytes);
                    cloud.ImageKey(device, hash, true);
                    await storage.CreateAsync(key, bytes, ct);
                    return Results.Ok(new ImageReceipt(hash));
                }
                var image = await storage.ReadAsync(key, ct);
                if (image == null) return Results.NotFound();
                if (ImageCodec.Hash(image) != hash) return Results.StatusCode(503);
                context.Response.Headers.ETag = $"\"{hash}\"";
                context.Response.Headers.XContentTypeOptions = "nosniff";
                return HttpMethods.IsHead(request.Method) ? Results.Ok() : Results.Bytes(image, "image/webp");
            }
            finally { slots.Release(); }
        }).RequireRateLimiting(CloudRateLimits.Images);
    }
}
