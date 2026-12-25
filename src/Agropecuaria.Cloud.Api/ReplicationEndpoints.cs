using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;

namespace Agropecuaria.Cloud.Api;

public static class ReplicationEndpoints
{
    public static void Map(WebApplication app, CloudDirectory directory, CloudReplication replication, IImageObjects storage)
    {
        var users = app.MapGroup("/v1/tenants/{tenant:guid}/stores/{store:guid}/devices").RequireAuthorization().RequireRateLimiting(CloudRateLimits.Changes);
        users.MapPost("", (Guid tenant, Guid store, RegisterDeviceRequest request, HttpContext context) =>
            Results.Ok(replication.Register(directory.Member(context, tenant, store, admin: true, sensitive: true), request)));
        users.MapPost("/{device:guid}/revoke", (Guid tenant, Guid store, Guid device, HttpContext context) =>
        { replication.Revoke(directory.Member(context, tenant, store, admin: true, sensitive: true), device); return Results.NoContent(); });
        var devices = app.MapGroup("/v1/tenants/{tenant:guid}/stores/{store:guid}/devices/{device:guid}/replication").RequireAuthorization("Device");
        ImageEndpoints.Map(devices, replication, storage);
        devices.MapPost("/events", (SyncEnvelope envelope, HttpContext context) =>
            Results.Ok(replication.Submit((DeviceIdentity)context.Items["device"]!, envelope))).RequireRateLimiting(CloudRateLimits.Sync);
        devices.MapGet("/changes", (long after, int limit, HttpContext context) =>
            Results.Ok(replication.Pull((DeviceIdentity)context.Items["device"]!, after, limit))).RequireRateLimiting(CloudRateLimits.Sync);
    }
}
