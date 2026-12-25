using System.Diagnostics;
using System.Net;
using System.Net.Mail;
using System.Security.Claims;
using System.Security.Cryptography;
using Agropecuaria.Application;
using Agropecuaria.Cloud.Api;
using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

string[] commands = ["--migrate", "--bootstrap-owner", "--link-identities", "--reset-admin-mfa"];
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = [.. args.Except(commands), "--hostBuilder:reloadConfigOnChange=false"], ContentRootPath = AppContext.BaseDirectory
});
if (!builder.Environment.IsDevelopment()) throw new InvalidOperationException("Cloud.Api: despliegue real bloqueado hasta validar configuración y protección del entorno.");

string Setting(string name) => builder.Configuration[name] is { Length: > 0 } value ? value : throw new InvalidOperationException($"Falta {name}.");
Func<NpgsqlConnection> Database(string name)
{
    var connectionString = new NpgsqlConnectionStringBuilder(Setting("ConnectionStrings:" + name)) { IncludeErrorDetail = false }.ConnectionString;
    return () => { var connection = new NpgsqlConnection(connectionString); connection.Open(); return connection; };
}
if (args.Contains("--migrate"))
{
    using var connection = Database("CloudMigrations")(); CloudSchema.Migrate(connection);
    Console.WriteLine("Migraciones PostgreSQL verificadas/aplicadas."); return;
}

// Only Development runs today, so only a local Supabase is accepted. Production needs its own review and TLS settings.
var project = new Uri(Setting("Supabase:Url"));
if (!project.IsLoopback) throw new InvalidOperationException("Development solo admite un Supabase local en loopback.");
using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 1024 * 1024 };
var supabase = new SupabaseClient(http, project, Setting("Supabase:SecretKey"));
var accounts = new SupabaseAccounts(supabase);
var issuer = SupabaseAuthentication.Issuer(project);

if (args.Contains("--bootstrap-owner"))
{
    var owners = new CloudDirectory(Database("CloudMigrations"), issuer);
    var (tenant, store) = (Guid.Parse(Setting("Bootstrap:TenantId")), Guid.Parse(Setting("Bootstrap:StoreId")));
    var email = Email(Setting("Bootstrap:Email")); var password = Setting("AGROPECUARIA_CLOUD_OWNER_PASSWORD"); CloudPassword.Validate(password);
    if (owners.HasMembers(tenant, store)) throw new OperationConflict("La inicialización del negocio ya se completó.");
    var principal = CloudDirectory.OwnerPrincipal(tenant, store);
    owners.Bootstrap(tenant, store, principal, await accounts.EnsureAsync(principal, email, password, default), email, "Propietario");
    Console.WriteLine("Propietario vinculado en la autoridad central. No se mostraron credenciales."); return;
}
if (args.Contains("--link-identities"))
{
    // Members from a previous provider get a new account with an unknown random password. They choose their own
    // through a code sent to their mailbox; an address that already has an account is reported, never adopted.
    var members = new CloudDirectory(Database("CloudMigrations"), issuer); var pending = 0;
    foreach (var member in members.WithoutIdentity())
    {
        try { members.LinkExisting(member, await accounts.EnsureAsync(member.Uid, member.Email, Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)), default)); }
        catch (CloudAccountConflict) { pending++; Console.WriteLine($"Revisión manual: operador {member.Id} de la tienda {member.StoreId}."); }
    }
    Console.WriteLine($"Vinculación terminada. Casos para revisión manual: {pending}."); return;
}
if (args.Contains("--reset-admin-mfa"))
{
    // Last resort for the only administrator of a store. With two, the other one uses the audited HTTP route.
    var owners = new CloudDirectory(Database("CloudMigrations"), issuer);
    var admin = owners.Administrator(Guid.Parse(Setting("Bootstrap:TenantId")), Guid.Parse(Setting("Bootstrap:StoreId")), Email(Setting("Bootstrap:Email")));
    var linked = owners.Subject(admin) ?? throw new OperationConflict("La cuenta aún no está vinculada al proveedor de identidad actual.");
    owners.RecordAccountEvent(admin, "MfaResetRequestedByServerOperator", admin.Id);
    await accounts.RemoveFactorsAsync(linked, default);
    owners.RecordAccountEvent(admin, "MfaResetCompleted", admin.Id);
    Console.WriteLine("Segundo factor retirado y registrado en la auditoría. La persona debe registrar uno nuevo para entrar."); return;
}

var open = Database("Cloud");
using (var connection = open()) CloudSchema.Verify(connection);
var directory = new CloudDirectory(open, issuer); var replication = new CloudReplication(open);
builder.Services.AddProblemDetails();
builder.Services.AddSingleton(replication);
var provisioning = new CloudAccountsService(directory, accounts);
builder.WebHost.ConfigureKestrel(o => { o.Listen(IPAddress.Loopback, builder.Configuration.GetValue<int>("Cloud:Port", 5189)); o.Limits.MaxRequestBodySize = 768 * 1024; });
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddSupabase(project, accounts, directory)
    .AddScheme<AuthenticationSchemeOptions, DeviceAuthenticationHandler>("Device", _ => { });
builder.Services.AddAuthorization(o =>
{
    o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    o.AddPolicy("Device", new AuthorizationPolicyBuilder("Device").RequireAuthenticatedUser().Build());
});
var limits = builder.AddCloudLimits();
var app = builder.Build();
app.UseExceptionHandler();
app.UseAddressLimits(limits);
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    Task Problem(string message, int status, string? code = null, params (string Key, object? Value)[] more)
    {
        // The same trace identifier travels in the answer. The message stays out: it could name a person or a product.
        if (status != 400) app.Logger.LogWarning("Rechazo {Status} {Code} en {Method} {Route}. Seguimiento {Trace}.", status, code,
            context.Request.Method, (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText, Activity.Current?.Id ?? context.TraceIdentifier);
        return Results.Problem(message, statusCode: status, extensions: code == null ? null : more.Append(("code", code)).ToDictionary(p => p.Item1, p => p.Item2)).ExecuteAsync(context);
    }
    try { await next(context); }
    // Never a 2xx: a terminal of an earlier version must not read this as an acknowledgement.
    catch (EventHeld ex) { await Problem(ex.Message, 409, ex.Code, ("review", ex.State), ("reason", ex.Reason)); }
    catch (StepUpRequired ex) { await Problem(ex.Message, 403, ex.Code); }
    catch (AccessDenied ex) { await Problem(ex.Message, 403, "access_denied"); }
    catch (RuleViolation ex) { await Problem(ex.Message, 400, ex.Code); }
    catch (OperationConflict ex) { await Problem(ex.Message, 409, ex.Code); }
    catch (CloudUnavailable ex) { await Problem(ex.Message, 503, ex.Code); }
    catch (System.Text.Json.JsonException) { await Problem("Evento JSON inválido.", 400); }
    catch (OverflowException) { await Problem("Cantidad o importe fuera de rango.", 400); }
    catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) { await Problem("Conflicto de identidad o registro duplicado.", 409); }
    catch (NpgsqlException ex) when (ex.IsTransient || ex is not PostgresException) { await Problem("Base central temporalmente no disponible.", 503, CloudUnavailable.Authority); }
});
app.UseRequestTimeouts(); app.UseAuthentication(); app.UseAuthorization(); app.UseRateLimiter();
app.MapGet("/health", () => Results.Ok(new { Status = "CloudAuthorityDevelopment", Directory = "PostgreSQL" })).AllowAnonymous();
ReplicationEndpoints.Map(app, directory, replication, new SupabaseImageObjects(supabase));
app.MapGet("/v1/auth/stores", (HttpContext context) =>
    Results.Ok(context.User.FindFirstValue(ClaimTypes.NameIdentifier) is { } principal ? directory.Discover(principal) : [])).RequireRateLimiting(CloudRateLimits.Sessions);
app.MapPost("/v1/auth/authorize", (CloudAuthorizationRequest request, HttpContext context) =>
{
    var membership = directory.Member(context, request.TenantId, request.StoreId);
    var now = DateTimeOffset.UtcNow;
    return Results.Ok(new CloudGrant(membership.TenantId, membership.StoreId, membership.Uid, membership.View, membership.Version, now, now.AddHours(24)));
}).RequireRateLimiting(CloudRateLimits.Sessions);
app.MapGet("/v1/tenants/{tenant:guid}/stores/{store:guid}/audit", (Guid tenant, Guid store, HttpContext context) =>
    Results.Ok(directory.AccountAudit(directory.Member(context, tenant, store, admin: true)))).RequireRateLimiting(CloudRateLimits.Queries);
var reviews = app.MapGroup("/v1/tenants/{tenant:guid}/stores/{store:guid}/reviews");
reviews.MapGet("", (Guid tenant, Guid store, bool? all, long? after, HttpContext context) =>
    Results.Ok(replication.Reviews(directory.Member(context, tenant, store, admin: true), all ?? false, after ?? 0))).RequireRateLimiting(CloudRateLimits.Queries);
reviews.MapGet("/health", (Guid tenant, Guid store, HttpContext context) =>
    Results.Ok(replication.Health(directory.Member(context, tenant, store, admin: true)))).RequireRateLimiting(CloudRateLimits.Queries);
reviews.MapPost("/decisions", (Guid tenant, Guid store, ReviewDecision decision, HttpContext context) =>
    Results.Ok(replication.Decide(directory.Member(context, tenant, store, admin: true, sensitive: true), decision))).RequireRateLimiting(CloudRateLimits.Decisions);
var group = app.MapGroup("/v1/tenants/{tenant:guid}/stores/{store:guid}/users");
group.MapGet("", (Guid tenant, Guid store, HttpContext context) => Results.Ok(directory.List(directory.Member(context, tenant, store, admin: true)))).RequireRateLimiting(CloudRateLimits.Queries);
group.MapPost("", async (Guid tenant, Guid store, CreateUserRequest request, HttpContext context, CancellationToken ct) =>
{
    var actor = directory.Member(context, tenant, store, admin: true, sensitive: true);
    return Results.Ok(await provisioning.CreateAsync(new(actor.TenantId, actor.StoreId, actor.Id, actor.Uid), request, ct));
}).RequireRateLimiting(CloudRateLimits.Changes);
group.MapPatch("/{id:guid}", (Guid tenant, Guid store, Guid id, UpdateUserRequest request, HttpContext context) =>
    Results.Ok(directory.Update(directory.Member(context, tenant, store, admin: true, sensitive: true), id, request).View)).RequireRateLimiting(CloudRateLimits.Changes);
group.MapPost("/{id:guid}/reset-password", async (Guid tenant, Guid store, Guid id, ResetPasswordRequest request, HttpContext context, CancellationToken ct) =>
{
    CloudPassword.Validate(request.TemporaryPassword);
    var (actor, target, subject) = Resettable(context, tenant, store, id);
    directory.SetPasswordChange(actor, id, true); // Fail closed if the provider call fails.
    await accounts.ResetPasswordAsync(subject, request.TemporaryPassword, ct);
    directory.RecordAccountEvent(actor, "PasswordResetCompleted", target.Id);
    return Results.Ok(new { Updated = true });
}).RequireRateLimiting(CloudRateLimits.Credentials);
// For a lost authenticator. The account must enroll a new one before it can act as administrator again.
group.MapPost("/{id:guid}/reset-mfa", async (Guid tenant, Guid store, Guid id, HttpContext context, CancellationToken ct) =>
{
    var (actor, target, subject) = Resettable(context, tenant, store, id);
    if (actor.Id == target.Id) throw new RuleViolation("Otro administrador debe restablecer su segundo factor.");
    directory.RecordAccountEvent(actor, "MfaResetRequested", target.Id);
    await accounts.RemoveFactorsAsync(subject, ct);
    directory.RecordAccountEvent(actor, "MfaResetCompleted", target.Id);
    return Results.Ok(new { Updated = true });
}).RequireRateLimiting(CloudRateLimits.Credentials);
group.MapPost("/me/password", async (Guid tenant, Guid store, ChangePasswordRequest request, HttpContext context, CancellationToken ct) =>
{
    CloudPassword.Validate(request.NewPassword);
    var actor = directory.Member(context, tenant, store);
    await accounts.ChangePasswordAsync(SupabaseAuthentication.UserToken(context), request.CurrentPassword, request.NewPassword, ct);
    directory.SetPasswordChange(actor, actor.Id, false);
    directory.RecordAccountEvent(actor, "PasswordChanged", actor.Id);
    return Results.Ok(new { Updated = true });
}).RequireRateLimiting(CloudRateLimits.Credentials);
await app.RunAsync();

(Membership Actor, Membership Target, string Subject) Resettable(HttpContext context, Guid tenant, Guid store, Guid id)
{
    var actor = directory.Member(context, tenant, store, admin: true, sensitive: true);
    var target = directory.GetById(tenant, store, id) ?? throw new AccessDenied();
    if (directory.MembershipCount(target.Uid) > 1) throw new RuleViolation("Una cuenta compartida entre negocios debe restablecer su propio acceso mediante verificación de identidad.");
    return (actor, target, directory.Subject(target) ?? throw new OperationConflict("La cuenta aún no está vinculada al proveedor de identidad actual."));
}
static string Email(string value)
{
    if (value.Length > 254 || !MailAddress.TryCreate(value, out var email) || email.Address != value) throw new RuleViolation("Correo inválido.");
    return email.Address.ToLowerInvariant();
}
