using System.Globalization;
using System.Net;
using System.Security.Authentication;
using Microsoft.Extensions.Hosting.WindowsServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Agropecuaria.Infrastructure;
using Agropecuaria.LocalApi;

var serviceMode = args.Contains("--windows-service");
if (serviceMode && (!OperatingSystem.IsWindows() || !WindowsServiceHelpers.IsWindowsService()))
    throw new InvalidOperationException("El modo protegido requiere el Service Control Manager de Windows.");
var workspace = serviceMode ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AgropecuariaCM") : Environment.GetEnvironmentVariable("AGROPECUARIA_WORKSPACE") ?? Directory.GetCurrentDirectory();
var dataDirectory = Path.Combine(workspace, ".data");
var settingsPath = serviceMode ? Path.Combine(workspace, "service.json") : Path.Combine(dataDirectory, "development.json");
if (args.Contains("--init-dev"))
{
    if (Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") != "Development")
        throw new InvalidOperationException("--init-dev requiere ASPNETCORE_ENVIRONMENT=Development.");
    Directory.CreateDirectory(dataDirectory);
    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dataDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    // CreateNew preserves existing credentials and installation identity.
    using var file = new FileStream(settingsPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(settingsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    await JsonSerializer.SerializeAsync(file, new
    {
        LocalApi = new { AccessToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) },
        Installation = new { TenantId = Guid.NewGuid(), StoreId = Guid.NewGuid(), DeviceId = Guid.NewGuid(), Currency = "GTQ" },
        Sync = new { Enabled = false, Endpoint = "http://127.0.0.1:5188/sync/events", AccessToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) }
    }, new JsonSerializerOptions { WriteIndented = true });
    Console.WriteLine("Configuración creada. Complete el aprovisionamiento seguro mediante Security.Cli antes de arrancar.");
    return;
}

// A service reads configuration at startup. Avoid recursive filesystem watchers
// (including macOS sandbox FSEvents) and require a restart for configuration changes.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = [.. args.Where(arg => arg != "--windows-service"), "--hostBuilder:reloadConfigOnChange=false"], ContentRootPath = AppContext.BaseDirectory
});
if (serviceMode ? !builder.Environment.IsStaging() : !builder.Environment.IsDevelopment())
    throw new InvalidOperationException("Production bloqueado. Use Development o servicio Windows Staging solo con datos ficticios.");
if (serviceMode && OperatingSystem.IsWindows()) WindowsProtection.VerifyInstallation(workspace);
builder.Configuration.AddJsonFile(settingsPath, optional: false, reloadOnChange: false);
if (!serviceMode) builder.Configuration.AddEnvironmentVariables();
var gate = new ServiceGate(serviceMode ? Path.Combine(workspace, "maintenance.flag") : null);
builder.Services.AddSingleton(gate);
using var tls = serviceMode ? new LocalCertificates(settingsPath) : null;
var port = builder.Configuration.GetValue<int>("LocalApi:Port", 5187);
if (serviceMode && port != 5187) throw new InvalidOperationException("Puerto local no permitido.");
if (serviceMode && builder.Configuration.GetSection("Kestrel:Endpoints").Exists())
    throw new InvalidOperationException("No se admiten listeners adicionales en el servicio local.");
builder.WebHost.ConfigureKestrel(options =>
{
    options.Listen(IPAddress.Loopback, port, listen =>
    {
        if (serviceMode)
        {
            listen.UseHttps(tls!.Current(), https =>
            {
                https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                https.OnAuthenticate = (_, options) => options.AllowTlsResume = false;
                https.ServerCertificateSelector = (_, _) => tls.Current();
            });
        }
    });
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 256 * 1024;
});
builder.Services.AddWindowsService(options => options.ServiceName = "Agropecuaria.LocalApi");
builder.Services.AddProblemDetails();
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.AllowDuplicateProperties = false);
var identity = builder.Configuration.GetSection("Installation").Get<InstallationIdentity>()
    ?? throw new InvalidOperationException("Falta identidad de instalación.");
if (identity.TenantId == Guid.Empty || identity.StoreId == Guid.Empty || identity.DeviceId == Guid.Empty || identity.Currency != "GTQ")
    throw new InvalidOperationException("Identidad o moneda inválida para este piloto.");
var keyPath = Path.Combine(dataDirectory, "security", "keyring.json");
if (serviceMode && JsonSerializer.Deserialize<KeyEnvelope>(File.ReadAllText(keyPath))?.Protection != "WindowsDpapiLocalMachine")
    throw new InvalidOperationException("El servicio requiere un sobre DPAPI de máquina protegido por ACL.");
if (!File.Exists(keyPath)) throw new InvalidOperationException("Faltan claves locales. Ejecute scripts/setup-security.sh y prepare la identidad central según docs/cloud-identity.md. No se abrirá local.db sin cifrar.");
var databaseKey = KeyVault.Unlock(keyPath, Environment.GetEnvironmentVariable("AGROPECUARIA_MASTER_PASSWORD"));
var store = new SqlitePosStore(Path.Combine(dataDirectory, "local.secure.db"), identity, databaseKey, existingOnly: serviceMode);
store.Initialize();
builder.Services.AddSingleton<IPosStore>(store);
builder.Services.AddSingleton<IOutbox>(store);
builder.Services.AddSingleton<IOperatorAccounts>(store);
builder.Services.AddSingleton<ICloudSessionCache>(store);
builder.Services.AddSingleton<IReplicationStore>(store);
var legacyIdentity = builder.Configuration["Identity:Mode"] == "LocalDevelopment";
if (legacyIdentity && serviceMode) throw new InvalidOperationException("Cuentas locales no permitidas en servicio protegido.");
if (legacyIdentity && !builder.Configuration.GetValue<bool>("Identity:AllowLegacyLocalForTests"))
    throw new InvalidOperationException("LocalDevelopment está reservado a pruebas explícitas; la autenticación normal requiere el proveedor de identidad y la autoridad de nube.");
builder.Services.AddSingleton(new IdentityMode(legacyIdentity,
    builder.Configuration["Sync:Mode"] == "Cloud" && builder.Configuration.GetValue<bool>("Sync:Enabled")));
builder.Services.AddSingleton(identity);
Uri? cloudEndpoint = Uri.TryCreate(builder.Configuration["Identity:AuthorityEndpoint"], UriKind.Absolute, out var configuredAuthority) ? configuredAuthority : null;
Uri? supabase = Uri.TryCreate(builder.Configuration["Supabase:Url"], UriKind.Absolute, out var configuredProject) ? configuredProject : null;
var publishableKey = builder.Configuration["Supabase:PublishableKey"] ?? "";
foreach (var remote in new[] { cloudEndpoint, supabase })
    if (remote != null && (remote.UserInfo.Length > 0 || remote.Scheme != "https" && (serviceMode || remote.Scheme != "http" || !remote.IsLoopback)))
        throw new InvalidOperationException("La nube requiere HTTPS; HTTP solo se permite en loopback de desarrollo.");
if (publishableKey.Length > 0 && !publishableKey.StartsWith("sb_publishable_", StringComparison.Ordinal))
    throw new InvalidOperationException("Este equipo solo admite la clave publicable de Supabase. Retire cualquier clave administrativa.");
builder.Services.AddSingleton<IIdentityProvider>(new SupabaseIdentity(new HttpClient { Timeout = TimeSpan.FromSeconds(10) }, supabase, publishableKey));
builder.Services.AddSingleton<ICloudAuthority>(new HttpCloudAuthority(new HttpClient { Timeout = TimeSpan.FromSeconds(10) }, cloudEndpoint));
builder.Services.AddSingleton<CloudOperatorService>();
builder.Services.AddHostedService<CloudSessionWorker>();
builder.Services.AddAuthentication("LocalOperator")
    .AddScheme<AuthenticationSchemeOptions, OperatorAuthenticationHandler>("LocalOperator", _ => { });
builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    options.AddPolicy("Ready", p => p.RequireAuthenticatedUser().RequireClaim("password_change_required", "false"));
    options.AddPolicy("Admin", p => p.RequireAuthenticatedUser().RequireClaim("password_change_required", "false").RequireRole("Admin"));
    options.AddPolicy("Sell", p => p.RequireAuthenticatedUser().RequireClaim("password_change_required", "false").RequireRole("Admin", "Cashier"));
});
builder.Services.AddRateLimiter(options =>
{
    // The attempts of this terminal, whoever makes them. Selling never passes through here.
    options.OnRejected = (rejected, _) =>
    {
        rejected.HttpContext.Response.Headers.RetryAfter = rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? ((int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture) : "60";
        return new(Results.Problem("Demasiados intentos. Espere y reintente.", statusCode: StatusCodes.Status429TooManyRequests,
            extensions: new Dictionary<string, object?> { ["code"] = SyncCodes.RateLimited }).ExecuteAsync(rejected.HttpContext));
    };
    options.AddFixedWindowLimiter("credentials", limiter =>
    { limiter.PermitLimit = 20; limiter.Window = TimeSpan.FromMinutes(1); limiter.QueueLimit = 0; limiter.AutoReplenishment = true; });
});
var syncEnabled = builder.Configuration.GetValue<bool>("Sync:Enabled");
var commercialSync = builder.Configuration["Sync:Mode"] == "Cloud";
Uri? endpoint = syncEnabled && !commercialSync ? new Uri(builder.Configuration["Sync:Endpoint"] ?? throw new InvalidOperationException("Falta Sync:Endpoint.")) : null;
if (endpoint != null && endpoint.Scheme != "https" && !(endpoint.Scheme == "http" && endpoint.IsLoopback))
    throw new InvalidOperationException("La sincronización remota requiere HTTPS.");
if (endpoint != null && (string.IsNullOrWhiteSpace(builder.Configuration["Sync:AccessToken"]) || endpoint.UserInfo.Length > 0))
    throw new InvalidOperationException("Configuración de sincronización inválida.");
if (serviceMode && syncEnabled && !commercialSync) throw new InvalidOperationException("El servicio solo admite sincronización Cloud autenticada.");
if (commercialSync)
    builder.Services.AddSingleton<ISyncTransport>(new CloudSyncTransport(new HttpClient { Timeout = TimeSpan.FromSeconds(15) }, syncEnabled ? cloudEndpoint : null, identity, store));
else
    builder.Services.AddSingleton<ISyncTransport>(new HttpSyncTransport(new HttpClient { Timeout = TimeSpan.FromSeconds(10) }, endpoint, builder.Configuration["Sync:AccessToken"]));
builder.Services.AddSingleton<SyncCoordinator>();
builder.Services.AddHostedService<SyncWorker>();
builder.Services.AddSingleton(store);
builder.Services.AddSingleton<IImageTransport>(new CloudSyncTransport(
    new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = ProductImages.MaxBytes },
    commercialSync && syncEnabled ? cloudEndpoint : null, identity, store));
builder.Services.AddSingleton<ImageWorker>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<ImageWorker>());
var backups = new AutomaticBackups(dataDirectory, identity, databaseKey, new(
    builder.Configuration.GetValue("Backup:IntervalMinutes", 5), builder.Configuration.GetValue("Backup:Keep", 24),
    builder.Configuration["Backup:MirrorDirectory"], builder.Configuration.GetValue("Backup:Enabled", true)));
builder.Services.AddSingleton(backups);
builder.Services.AddHostedService<BackupWorker>();

var app = builder.Build();
app.Lifetime.ApplicationStopped.Register(() => CryptographicOperations.ZeroMemory(databaseKey));
app.UseExceptionHandler();
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (serviceMode)
    {
        var host = context.Request.Host;
        if (!context.Request.IsHttps || host.Port != port ||
            (host.Host != "127.0.0.1" && !string.Equals(host.Host, "localhost", StringComparison.OrdinalIgnoreCase)) ||
            context.Request.Headers.ContainsKey("Origin") || context.Request.Headers.ContainsKey("Sec-Fetch-Site"))
        { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
        if (gate.Blocked && context.Request.Path != "/health")
        { context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable; return; }
    }
    Task Problem(Exception ex, int status, string? code) =>
        Results.Problem(ex.Message, statusCode: status, extensions: code == null ? null : new Dictionary<string, object?> { ["code"] = code }).ExecuteAsync(context);
    try { await next(context); }
    catch (RuleViolation ex) { await Problem(ex, 400, ex.Code); }
    catch (OperationConflict ex) { await Problem(ex, 409, ex.Code); }
    catch (LoginRejected ex) { await Problem(ex, 401, CloudIdentityRejected.InvalidCredentials); }
    catch (AccessDenied ex) { await Problem(ex, 403, "access_denied"); }
    catch (StepUpRequired ex) { await Problem(ex, 403, ex.Code); }
    catch (CloudUnavailable ex)
    {
        if (ex.RetryAfter is { } wait && wait > TimeSpan.Zero) context.Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        await Problem(ex, 503, ex.Code);
    }
    catch (CloudIdentityRejected ex) { await Problem(ex, 401, ex.Code); }
    catch (OverflowException) { await Results.Problem("Cantidad o importe fuera de rango.", statusCode: 400).ExecuteAsync(context); }
});
app.UseRouting(); app.UseRateLimiter(); app.UseAuthentication(); app.UseAuthorization();
app.MapGet("/health", () => Results.Ok(new { Status = gate.Blocked ? "Maintenance" : "LocalReady", Version = typeof(ServiceGate).Assembly.GetName().Version!.ToString(3), DevelopmentOnly = !serviceMode, Environment = builder.Environment.EnvironmentName, IdentityConfigured = cloudEndpoint != null && supabase != null })).AllowAnonymous();
app.MapPost("/api/auth/login", async (LoginRequest request, IOperatorAccounts accounts, CloudOperatorService cloud, CancellationToken ct) =>
    Results.Ok(legacyIdentity ? accounts.Login(request) : await cloud.LoginAsync(request, ct)))
    .AllowAnonymous().RequireRateLimiting("credentials");
app.MapGet("/api/auth/me", (HttpContext context) =>
{
    var actor = Actor(context);
    return Results.Ok(new UserView(actor.Id, actor.Username, actor.DisplayName, actor.Role.ToString(), true, actor.MustChangePassword, actor.MaxDiscountBasisPoints, actor.Version));
}).RequireAuthorization();
app.MapPost("/api/auth/logout", (HttpContext context, CloudOperatorService cloud) =>
{ cloud.Logout(Token(context)); return Results.NoContent(); }).RequireAuthorization();
if (!legacyIdentity)
{
    var account = app.MapGroup("/api/auth").AllowAnonymous().RequireRateLimiting("credentials");
    account.MapPost("/mfa/enroll", async (LoginRequest request, CloudOperatorService cloud, CancellationToken ct) => Results.Ok(await cloud.EnrollMfaAsync(request, ct)));
    account.MapPost("/recovery", async (RecoveryRequest request, CloudOperatorService cloud, CancellationToken ct) =>
    { await cloud.RequestRecoveryAsync(request.Email, ct); return Results.Accepted(); });
    account.MapPost("/recovery/confirm", async (RecoverPasswordRequest request, CloudOperatorService cloud, CancellationToken ct) =>
    { await cloud.RecoverAsync(request, ct); return Results.NoContent(); });
    app.MapPost("/api/auth/mfa/verify", async (MfaCodeRequest request, HttpContext context, CloudOperatorService cloud, CancellationToken ct) =>
    { await cloud.ConfirmMfaAsync(Token(context), request.Code, ct); return Results.NoContent(); }).RequireAuthorization().RequireRateLimiting("credentials");
}
app.MapPost("/api/auth/revalidate", async (HttpContext context, CloudOperatorService cloud, CancellationToken ct) =>
{
    if (!legacyIdentity) await cloud.RevalidateSessionAsync(Token(context), ct);
    return Results.NoContent();
}).RequireAuthorization();
app.MapPost("/api/auth/password", async (ChangePasswordRequest request, HttpContext context, IOperatorAccounts accounts, CloudOperatorService cloud, CancellationToken ct) =>
{
    if (legacyIdentity) accounts.ChangePassword(Actor(context), request);
    else await cloud.ChangePasswordAsync(Token(context), request, ct);
    return Results.NoContent();
}).RequireAuthorization().RequireRateLimiting("credentials");
ImageEndpoints.Map(app, store);
var admin = app.MapGroup("/api/admin").RequireAuthorization("Admin");
admin.MapPost("/inventory", (InventoryRequest request, HttpContext context, IPosStore pos) =>
    Results.Ok(pos.RecordInventory(request, Actor(context))));
admin.MapGet("/inventory", (HttpContext context, IPosStore pos) => Results.Ok(pos.ListInventory(Actor(context))));
admin.MapGet("/backups/status", () => Results.Ok(backups.Status));
admin.MapPost("/backups", async (CancellationToken ct) =>
{
    var status = await backups.RunOnceAsync(true, ct);
    return Results.Json(status, statusCode: status.ErrorCode == null ? 200 : 503);
});
admin.MapGet("/recovery", () => Results.Ok(new RecoveryResponse(store.RecoveryStatus())));
admin.MapPost("/sync/run", async (SyncCoordinator sync, CancellationToken ct) =>
{ await sync.RunOnceAsync(ct); return Results.Ok(sync.Status); });
admin.MapPost("/sync/enroll", async (EnrollSyncRequest request, HttpContext context, CloudOperatorService cloud, CancellationToken ct) =>
{
    if (legacyIdentity || !commercialSync) throw new RuleViolation("El registro requiere identidad de nube y Sync:Mode=Cloud.");
    if (request.RecoveryId.HasValue && !syncEnabled)
        throw new OperationConflict("Configure la sincronización comercial antes de iniciar la recuperación.");
    var registration = store.PrepareEnrollment(request.CanWrite, request.ReplaceWriter, request.RecoveryId);
    var device = await cloud.RegisterDeviceAsync(Token(context), registration, ct);
    store.EnrollDevice(device);
    return Results.Ok(new { Enrolled = true, device.CanWrite, Restoring = !store.IsReady() });
});
admin.MapGet("/users", async (HttpContext context, IOperatorAccounts accounts, CloudOperatorService cloud, CancellationToken ct) =>
    Results.Ok(legacyIdentity ? accounts.ListUsers(Actor(context)) : await cloud.ListUsersAsync(Token(context), ct)));
admin.MapPost("/users", async (CreateUserRequest request, HttpContext context, IOperatorAccounts accounts, CloudOperatorService cloud, CancellationToken ct) =>
    Results.Ok(legacyIdentity ? accounts.CreateUser(Actor(context), request) : await cloud.CreateUserAsync(Token(context), request, ct)));
admin.MapPatch("/users/{id:guid}", async (Guid id, UpdateUserRequest request, HttpContext context, IOperatorAccounts accounts, CloudOperatorService cloud, CancellationToken ct) =>
    Results.Ok(legacyIdentity ? accounts.UpdateUser(Actor(context), id, request) : await cloud.UpdateUserAsync(Token(context), id, request, ct)));
admin.MapPost("/users/{id:guid}/reset-password", async (Guid id, ResetPasswordRequest request, HttpContext context, IOperatorAccounts accounts, CloudOperatorService cloud, CancellationToken ct) =>
{
    if (legacyIdentity) accounts.ResetPassword(Actor(context), id, request.TemporaryPassword);
    else await cloud.ResetPasswordAsync(Token(context), id, request.TemporaryPassword, ct);
    return Results.NoContent();
});
admin.MapPost("/users/{id:guid}/reset-mfa", async (Guid id, HttpContext context, CloudOperatorService cloud, CancellationToken ct) =>
{ await cloud.ResetMfaAsync(Token(context), id, ct); return Results.NoContent(); });
admin.MapGet("/audit", (HttpContext context, IOperatorAccounts accounts) => Results.Ok(accounts.Audit(Actor(context))));
admin.MapGet("/cloud-audit", async (HttpContext context, CloudOperatorService cloud, CancellationToken ct) =>
    Results.Ok(await cloud.AuditAsync(Token(context), ct)));
var review = admin.MapGroup("/reviews");
review.MapGet("", async (bool? all, long? after, HttpContext context, CloudOperatorService cloud, CancellationToken ct) =>
    Results.Ok(await cloud.ReviewsAsync(Token(context), all ?? false, after ?? 0, ct)));
review.MapGet("/health", async (HttpContext context, CloudOperatorService cloud, CancellationToken ct) => Results.Ok(await cloud.ReviewHealthAsync(Token(context), ct)));
review.MapPost("/decisions", async (ReviewDecision decision, HttpContext context, CloudOperatorService cloud, CancellationToken ct) =>
{
    var result = await cloud.DecideAsync(Token(context), decision, ct);
    store.EventsCommitted.Raise(); // The queue may move now; do not wait for the idle interval.
    return Results.Ok(result);
});
app.MapGet("/api/products", (IPosStore pos) =>
{ if (!store.IsReady()) throw new OperationConflict("Enlace o restauración pendiente; consulte el estado de sincronización."); return Results.Ok(pos.ListProducts()); }).RequireAuthorization("Ready");
app.MapPost("/api/products", (CreateProductRequest request, HttpContext context, IPosStore pos) => Results.Ok(pos.CreateProduct(request, Actor(context)))).RequireAuthorization("Admin");
var cash = app.MapGroup("/api/cash").RequireAuthorization("Sell");
cash.MapPost("/open", (OpenShiftRequest request, HttpContext context, IPosStore pos) =>
    Results.Ok(pos.OpenShift(request, Actor(context))));
cash.MapPost("/count", (CashCountRequest request, HttpContext context, IPosStore pos) =>
    Results.Ok(pos.CountCash(request, Actor(context), false)));
cash.MapPost("/close", (CashCountRequest request, HttpContext context, IPosStore pos) =>
    Results.Ok(pos.CountCash(request, Actor(context), true)));
cash.MapPost("/movements", (CashMovementRequest request, HttpContext context, IPosStore pos) =>
    Results.Ok(pos.MoveCash(request, Actor(context)))).RequireAuthorization("Admin");
cash.MapGet("/shifts", (HttpContext context, IPosStore pos) => Results.Ok(pos.CashHistory(Actor(context))));
cash.MapGet("/shifts/{id:guid}/entries", (Guid id, long? afterRevision, HttpContext context, IPosStore pos) =>
    Results.Ok(pos.CashEntries(id, afterRevision ?? 0, Actor(context))));
app.MapPost("/api/sales/quote", (QuoteSaleRequest request, HttpContext context, IPosStore pos) =>
    Results.Ok(pos.QuoteSale(request, Actor(context)))).RequireAuthorization("Sell");
admin.MapGet("/sales/{id:guid}", (Guid id, HttpContext context, IPosStore pos) =>
    Results.Ok(pos.SaleDetails(id, Actor(context))));
admin.MapPost("/sales/{id:guid}/returns/quote", (Guid id, List<ReturnItem> lines, HttpContext context, IPosStore pos) =>
    Results.Ok(pos.QuoteReturn(id, lines, Actor(context))));
admin.MapPost("/sales/{id:guid}/returns", (Guid id, SaleAdjustmentRequest request, HttpContext context, IPosStore pos) =>
    Results.Ok(pos.AdjustSale(id, request, Actor(context), false)));
admin.MapPost("/sales/{id:guid}/void", (Guid id, SaleAdjustmentRequest request, HttpContext context, IPosStore pos) =>
    Results.Ok(pos.AdjustSale(id, request, Actor(context), true)));
app.MapPost("/api/sales", (CreateSaleRequest request, HttpContext context, IPosStore pos) => Results.Ok(pos.CompleteSale(request, Actor(context)))).RequireAuthorization("Sell");
app.MapGet("/api/sales", (HttpContext context) =>
    Results.Ok(store.ListSales(viewer: Actor(context)))).RequireAuthorization("Ready");
app.MapGet("/api/sync/status", (SyncCoordinator sync) => Results.Ok(sync.Status)).RequireAuthorization("Ready");
app.MapGet("/api/sync/health", (SyncCoordinator sync) => Results.Ok(sync.Health())).RequireAuthorization("Ready");
app.MapGet("/api/sync/operations", (HttpContext context) => Results.Ok(store.SyncOperations(Actor(context)))).RequireAuthorization("Ready");
if (!serviceMode) app.Logger.LogWarning("Desarrollo: HTTP solo loopback. No usar datos reales.");
await app.RunAsync();

static OperatorIdentity Actor(HttpContext context) => (OperatorIdentity)context.Items["operator"]!;
static string Token(HttpContext context) => context.Request.Headers.Authorization.ToString()[7..];
