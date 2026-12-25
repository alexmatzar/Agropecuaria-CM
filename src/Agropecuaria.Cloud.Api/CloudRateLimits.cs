using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;

namespace Agropecuaria.Cloud.Api;

// Defaults for one process. docs/rate-limiting.md explains each number and what several replicas would change.
public sealed record CloudLimits
{
    // Before authentication, by network address. A store recovering a long queue uses about 25 requests a second.
    public int AddressPerSecond { get; init; } = 100;
    public int AddressBurst { get; init; } = 1000;
    public int InProgress { get; init; } = 512; // Including the ones that wait for a turn below.
    // After authentication. What a business may use is always less than the whole, so none can take every place.
    public int Concurrent { get; init; } = 48;
    public int Waiting { get; init; } = 256;
    public int ConcurrentPerBusiness { get; init; } = 16;
    public int WaitingPerBusiness { get; init; } = 48;
    // After authentication, by device or by person.
    public int SyncPerSecond { get; init; } = 50;
    public int SyncBurst { get; init; } = 1000;
    public int ImagesPerMinute { get; init; } = 600;
    public int QueriesPerMinute { get; init; } = 300;
    public int SessionsPerMinute { get; init; } = 60;
    public int DecisionsPerMinute { get; init; } = 60;
    public int ChangesPerMinute { get; init; } = 60;
    public int CredentialsPerMinute { get; init; } = 30;
}

// State lives in the memory of this process: idle partitions are discarded by the framework and a restart begins again.
// It protects availability only. No rule about money, permissions or idempotency depends on it.
public static class CloudRateLimits
{
    public const string Sync = "sync", Images = "images", Queries = "queries", Sessions = "sessions", Decisions = "decisions", Changes = "changes", Credentials = "credentials";
    public const string Business = "business";
    private static long logged, suppressed;

    public static CloudLimits AddCloudLimits(this WebApplicationBuilder builder)
    {
        var limits = builder.Configuration.GetSection("Cloud:Limits").Get<CloudLimits>() ?? new();
        builder.Services.AddRequestTimeouts(o => o.DefaultPolicy = new() { Timeout = TimeSpan.FromSeconds(60), TimeoutStatusCode = StatusCodes.Status504GatewayTimeout });
        builder.Services.AddRateLimiter(o =>
        {
            o.OnRejected = (rejected, _) => new(Reject(rejected.HttpContext, rejected.Lease));
            o.GlobalLimiter = PartitionedRateLimiter.CreateChained(
                PartitionedRateLimiter.Create<HttpContext, string>(context => context.User.FindFirstValue(Business) is { } business
                    ? RateLimitPartition.GetConcurrencyLimiter(business, _ => Places(limits.ConcurrentPerBusiness, limits.WaitingPerBusiness))
                    : RateLimitPartition.GetConcurrencyLimiter("person:" + Caller(context), _ => Places(4, 8))),
                Everybody(limits.Concurrent, limits.Waiting));
            o.AddPolicy(Sync, context => RateLimitPartition.GetTokenBucketLimiter(Caller(context), _ => Bucket(limits.SyncPerSecond, limits.SyncBurst)));
            foreach (var (name, perMinute) in new[] { (Images, limits.ImagesPerMinute), (Queries, limits.QueriesPerMinute), (Sessions, limits.SessionsPerMinute),
                (Decisions, limits.DecisionsPerMinute), (Changes, limits.ChangesPerMinute), (Credentials, limits.CredentialsPerMinute) })
                o.AddPolicy(name, context => RateLimitPartition.GetFixedWindowLimiter(Caller(context),
                    _ => new() { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });
        return limits;
    }

    // Runs before the token is checked, because checking it costs a call to the identity provider and to the database.
    public static void UseAddressLimits(this WebApplication app, CloudLimits limits)
    {
        // X-Forwarded-For is only a claim of the caller. It counts when it comes from a proxy that the operator named.
        var proxies = (app.Configuration["Cloud:TrustedProxies"] ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (proxies.Length > 0)
        {
            var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor, ForwardLimit = 1 };
            forwarded.KnownProxies.Clear(); forwarded.KnownIPNetworks.Clear();
            foreach (var proxy in proxies) forwarded.KnownProxies.Add(IPAddress.Parse(proxy));
            app.UseForwardedHeaders(forwarded);
        }
        var door = PartitionedRateLimiter.CreateChained(
            PartitionedRateLimiter.Create<HttpContext, string>(context => RateLimitPartition.GetTokenBucketLimiter(Address(context), _ => Bucket(limits.AddressPerSecond, limits.AddressBurst))),
            Everybody(limits.InProgress, 0));
        app.Use(async (context, next) =>
        {
            using var lease = await door.AcquireAsync(context, 1, context.RequestAborted);
            if (lease.IsAcquired) await next(context); else await Reject(context, lease);
        });
    }

    private static PartitionedRateLimiter<HttpContext> Everybody(int permits, int waiting) =>
        PartitionedRateLimiter.Create<HttpContext, int>(_ => RateLimitPartition.GetConcurrencyLimiter(0, _ => Places(permits, waiting)));
    private static ConcurrencyLimiterOptions Places(int permits, int waiting) => new() { PermitLimit = permits, QueueLimit = waiting, QueueProcessingOrder = QueueProcessingOrder.OldestFirst };
    private static TokenBucketRateLimiterOptions Bucket(int perSecond, int burst) =>
        new() { TokenLimit = burst, TokensPerPeriod = perSecond, ReplenishmentPeriod = TimeSpan.FromSeconds(1), QueueLimit = 0 };
    // Only what was authenticated. A tenant written in the route by somebody else never uses the places of that business.
    private static string Caller(HttpContext context) =>
        context.Items["device"] is DeviceIdentity device ? device.DeviceId.ToString() : context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? Address(context);
    // One IPv6 customer owns a whole /64, so a partition per full address would be free to multiply.
    private static string Address(HttpContext context)
    {
        if (context.Connection.RemoteIpAddress is not { } address) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetworkV6 ? Convert.ToHexString(address.GetAddressBytes(), 0, 8) : address.ToString();
    }

    public static async Task Reject(HttpContext context, RateLimitLease? lease = null)
    {
        var wait = lease?.TryGetMetadata(MetadataName.RetryAfter, out var asked) == true ? Math.Max(1, (int)Math.Ceiling(asked.TotalSeconds)) : 1;
        context.Response.Headers.RetryAfter = wait.ToString(CultureInfo.InvariantCulture);
        // One line a second at most: a flood must not fill the disk either.
        var now = Environment.TickCount64; var last = Interlocked.Read(ref logged);
        if (now - last >= 1000 && Interlocked.CompareExchange(ref logged, now, last) == last)
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Agropecuaria.Cloud.Limits").LogWarning(
                "Límite aplicado a {Method} {Route}. Negocio {Business}, solicitante {Caller}. Espera {Wait} s. Rechazos sin detallar: {Suppressed}.",
                context.Request.Method, (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "sin ruta", context.User.FindFirstValue(Business), Caller(context), wait, Interlocked.Exchange(ref suppressed, 0));
        else Interlocked.Increment(ref suppressed);
        await Results.Problem("Demasiadas solicitudes. Espere y reintente; nada se perdió.", statusCode: StatusCodes.Status429TooManyRequests,
            extensions: new Dictionary<string, object?> { ["code"] = SyncCodes.RateLimited }).ExecuteAsync(context);
    }
}
