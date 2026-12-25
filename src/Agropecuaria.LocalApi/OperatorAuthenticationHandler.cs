using System.Security.Claims;
using System.Text.Encodings.Web;
using Agropecuaria.Application;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Agropecuaria.LocalApi;

public sealed class OperatorAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder, IOperatorAccounts accounts, CloudOperatorService cloud, IdentityMode mode)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(AuthenticateResult.NoResult());
        var token = header[7..];
        var user = mode.LegacyDevelopment ? accounts.Authenticate(token) : cloud.Authenticate(token);
        // With a clock that went back, the only thing this session may do is ask the authority again.
        if (user == null && !mode.LegacyDevelopment && Request.Path == "/api/auth/revalidate" && cloud.NeedsRevalidation(token))
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(Scheme.Name)), Scheme.Name)));
        if (user == null) return Task.FromResult(AuthenticateResult.Fail("Sesión inválida o vencida."));
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim(ClaimTypes.Name, user.Username),
            new Claim(ClaimTypes.Role, user.Role.ToString()), new Claim("display_name", user.DisplayName),
            new Claim("password_change_required", user.MustChangePassword ? "true" : "false")
        };
        Context.Items["operator"] = user;
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
            new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
    }
    // Tells the register whether the offline lease ran out or access was withdrawn.
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var header = Request.Headers.Authorization.ToString();
        var token = !mode.LegacyDevelopment && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..] : null;
        var (code, detail) = token == null ? ("session_revoked", "Sesión inválida o cerrada.")
            : cloud.HasExpired(token) ? (CloudIdentityRejected.Expired, "La sesión venció. Inicie sesión con conexión.")
            : cloud.NeedsRevalidation(token) ? (CloudUnavailable.Clock, "La hora de este equipo retrocedió. Corríjala y valide la sesión con conexión.")
            : ("session_revoked", "Sesión inválida o cerrada.");
        return Results.Problem(detail, statusCode: 401, extensions: new Dictionary<string, object?> { ["code"] = code }).ExecuteAsync(Context);
    }
}
