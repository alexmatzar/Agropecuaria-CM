using Agropecuaria.Application;
using Agropecuaria.Infrastructure;
using Microsoft.AspNetCore.Http.Features;

namespace Agropecuaria.LocalApi;

internal static class ImageEndpoints
{
    public static void Map(WebApplication app, SqlitePosStore store)
    {
        var slots = new SemaphoreSlim(1);
        const string edit = "/api/admin/products/{productId:guid}/image";
        static OperatorIdentity Actor(HttpContext ctx) => (OperatorIdentity)ctx.Items["operator"]!;
        app.MapPut(edit, async (Guid productId, Guid operationId, HttpContext ctx, CancellationToken ct) =>
        {
            var request = ctx.Request;
            if (request.ContentType is not ("image/jpeg" or "image/png" or "image/webp")) return Results.StatusCode(415);
            if (request.ContentLength == null) return Results.StatusCode(411);
            if (request.ContentLength is <= 0 or > ProductImages.MaxInput) return Results.StatusCode(413);
            if (!await slots.WaitAsync(0, ct)) return Results.StatusCode(429);
            try
            {
                var limit = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = ProductImages.MaxInput;
                var input = new byte[request.ContentLength.Value];
                await request.Body.ReadExactlyAsync(input, ct);
                var webp = ImageCodec.Compress(input, request.ContentType);
                ct.ThrowIfCancellationRequested();
                return Results.Ok(store.ChangeImage(productId, operationId, webp, Actor(ctx)));
            }
            finally { slots.Release(); }
        }).RequireAuthorization("Admin");
        app.MapDelete(edit, (Guid productId, Guid operationId, HttpContext ctx) =>
            Results.Ok(store.ChangeImage(productId, operationId, null, Actor(ctx)))).RequireAuthorization("Admin");
        app.MapGet("/api/products/{productId:guid}/image", (Guid productId, HttpContext ctx) =>
        {
            var image = store.ProductImage(productId, Actor(ctx));
            if (image == null) return Results.NotFound();
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Bytes(image, "image/webp");
        }).RequireAuthorization("Ready");
        app.MapGet("/api/admin/images/status", (ImageWorker worker) => Results.Ok(worker.Status)).RequireAuthorization("Admin");
    }
}
