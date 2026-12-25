using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace Agropecuaria.Cloud.Api;

internal static class SupabaseAuthentication
{
    private const string Assurance = "aal", StrongAt = "mfa_at", MailboxAt = "mailbox_at", FactorIds = "factors";

    public static string Issuer(Uri project) => new Uri(project, "auth/v1").ToString();

    // Keys come from the project's JWKS. An unknown kid triggers a refresh, so a key rotation needs no restart.
    public static AuthenticationBuilder AddSupabase(this AuthenticationBuilder builder, Uri project, SupabaseAccounts accounts, CloudDirectory directory) =>
        builder.AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            options.MetadataAddress = Issuer(project) + "/.well-known/openid-configuration";
            options.RequireHttpsMetadata = !project.IsLoopback;
            options.AutomaticRefreshInterval = TimeSpan.FromMinutes(10);
            options.RefreshInterval = TimeSpan.FromSeconds(30);
            options.TokenValidationParameters = new()
            {
                ValidIssuer = Issuer(project), ValidAudience = "authenticated",
                ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.RsaSha256],
                RequireSignedTokens = true, RequireExpirationTime = true, ClockSkew = TimeSpan.FromSeconds(30)
            };
            options.Events = new()
            {
                OnTokenValidated = async context =>
                {
                    var token = context.Principal!;
                    if (!Guid.TryParse(token.FindFirstValue("sub"), out var subject) || !Guid.TryParse(token.FindFirstValue("session_id"), out _) ||
                        token.FindFirstValue("role") != "authenticated" || !string.Equals(token.FindFirstValue("is_anonymous"), "false", StringComparison.OrdinalIgnoreCase))
                    { context.Fail("Token sin identidad de usuario."); return; }
                    var session = await accounts.SessionAsync(UserToken(context.HttpContext), context.HttpContext.RequestAborted);
                    if (!session.Active) { context.Fail("Sesión cerrada o cuenta bloqueada."); return; }
                    // Supabase keeps "aal2" in sessions that were open when an administrator removed the factor.
                    // Permissions come only from the internal principal. Provider metadata and roles are ignored.
                    var claims = new List<Claim>
                    {
                        new(Assurance, session.Factors.Length > 0 && token.FindFirstValue("aal") is { } level ? level : "aal1"), new(FactorIds, session.Factors), new(ClaimTypes.Email, session.Email),
                        new(StrongAt, Proven(token, "totp").ToString(CultureInfo.InvariantCulture)), new(MailboxAt, Proven(token, "otp").ToString(CultureInfo.InvariantCulture))
                    };
                    if (directory.Principal(subject.ToString()) is { } principal)
                    {
                        claims.Add(new(ClaimTypes.NameIdentifier, principal));
                        // Only for sharing capacity between businesses. Permissions are read again by Member.
                        if (Guid.TryParse(context.HttpContext.Request.RouteValues["tenant"]?.ToString(), out var tenant) && Guid.TryParse(context.HttpContext.Request.RouteValues["store"]?.ToString(), out var store) &&
                            directory.Get(tenant, store, principal) is { Active: true }) claims.Add(new(CloudRateLimits.Business, tenant.ToString()));
                    }
                    context.Principal = new(new ClaimsIdentity(claims, context.Scheme.Name));
                },
                // Missing keys are an outage, not a revocation: the terminal keeps its granted lease and asks again.
                // This includes a key that Supabase rotated a moment ago and this process has not downloaded yet.
                OnAuthenticationFailed = context => context.Exception is SecurityTokenException and not SecurityTokenSignatureKeyNotFoundException or ArgumentException
                    ? Task.CompletedTask : throw (context.Exception as CloudUnavailable ?? new CloudUnavailable("No se pudieron obtener las claves del proveedor de identidad.", code: CloudUnavailable.Identity))
            };
        });

    public static string UserToken(HttpContext context) => context.Request.Headers.Authorization.ToString()["Bearer ".Length..].Trim();

    // Every request re-reads the membership. An administrator always needs aal2, and changes to people or devices need a recent code.
    public static Membership Member(this CloudDirectory directory, HttpContext context, Guid tenant, Guid store, bool admin = false, bool sensitive = false)
    {
        var principal = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new AccessDenied();
        if (directory.Get(tenant, store, principal) is not { Active: true } member || admin && (member.Role != "Admin" || member.MustChange)) throw new AccessDenied();
        if (member.Role == "Admin" && context.User.FindFirstValue(Assurance) != "aal2") throw new StepUpRequired(StepUpRequired.Mfa);
        bool Recent(string proof) => DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(long.Parse(context.User.FindFirstValue(proof)!, CultureInfo.InvariantCulture)) <= StepUpRequired.Window;
        // The mailbox is the one that an administrator registered. An address changed at the provider proves nothing here.
        var registered = string.Equals(context.User.FindFirstValue(ClaimTypes.Email), member.View.Username, StringComparison.OrdinalIgnoreCase);
        if (member.Role == "Admin" && !directory.ConfirmFactors(member, context.User.FindFirstValue(FactorIds)!, mailbox: registered && Recent(MailboxAt) && Recent(StrongAt))) throw new StepUpRequired(StepUpRequired.Mailbox);
        if (sensitive && !Recent(StrongAt)) throw new StepUpRequired(StepUpRequired.Recent);
        return member;
    }

    // "amr" keeps the time of each proof itself across token renewals: "totp" is the authenticator and "otp" a code sent by mail.
    private static long Proven(ClaimsPrincipal token, string proof)
    {
        long latest = 0;
        foreach (var claim in token.FindAll("amr"))
        {
            try
            {
                using var method = JsonDocument.Parse(claim.Value);
                if (method.RootElement.GetProperty("method").GetString() == proof) latest = Math.Max(latest, method.RootElement.GetProperty("timestamp").GetInt64());
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }
        }
        return latest;
    }
}
