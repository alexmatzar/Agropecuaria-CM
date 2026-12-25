using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Domain;

namespace Agropecuaria.Cloud.Infrastructure;

public sealed class SupabaseAccounts(SupabaseClient supabase) : ICloudAccountProvider
{
    // Supabase accepts an id chosen by the administrator. Deriving it from the reserved principal makes a retry
    // after a lost response find the same account instead of creating or adopting another one.
    public static string Subject(string principal)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("supabase:" + principal))[..16];
        bytes[6] = (byte)(bytes[6] & 0x0F | 0x40);
        bytes[8] = (byte)(bytes[8] & 0x3F | 0x80);
        return new Guid(bytes, bigEndian: true).ToString();
    }

    public async Task<string> EnsureAsync(string principal, string email, string password, CancellationToken ct)
    {
        var subject = Subject(principal);
        if (await Matches(subject, principal, email, ct)) return subject;
        var (status, code, _) = await supabase.AuthAsync(HttpMethod.Post, "admin/users",
            new { id = subject, email, password, email_confirm = true, app_metadata = new { principal } }, null, ct);
        if (status == HttpStatusCode.OK) return subject;
        if (code == "weak_password") throw new RuleViolation("El proveedor de identidad rechazó la contraseña por débil.");
        // A concurrent request may have created it. Never reset the password of an existing identity.
        if (await Matches(subject, principal, email, ct)) return subject;
        if (code == "email_exists") throw new CloudAccountConflict();
        throw new CloudUnavailable("No se completó el proveedor de cuentas; la solicitud permanece registrada para reintentar.", code: CloudUnavailable.Identity);
    }

    // Only app_metadata counts: the user can edit user_metadata.
    private async Task<bool> Matches(string subject, string principal, string email, CancellationToken ct)
    {
        var (status, code, user) = await supabase.AuthAsync(HttpMethod.Get, "admin/users/" + subject, null, null, ct);
        if (code == "user_not_found") return false;
        if (status != HttpStatusCode.OK) throw Unavailable();
        if (!string.Equals(user.GetProperty("email").GetString(), email, StringComparison.OrdinalIgnoreCase) ||
            !user.GetProperty("app_metadata").TryGetProperty("principal", out var owner) || owner.GetString() != principal ||
            user.TryGetProperty("banned_until", out var banned) && banned.ValueKind == JsonValueKind.String && banned.GetDateTimeOffset() > DateTimeOffset.UtcNow)
            throw new CloudAccountConflict();
        return true;
    }

    // A valid signature does not prove that the session still exists, nor that the factor behind its "aal2" does.
    public async Task<(bool Active, string Factors, string Email)> SessionAsync(string userToken, CancellationToken ct)
    {
        var (status, code, user) = await supabase.AuthAsync(HttpMethod.Get, "user", null, userToken, ct);
        if (status == HttpStatusCode.OK && user.ValueKind == JsonValueKind.Object)
            return (true, user.TryGetProperty("factors", out var factors) && factors.ValueKind == JsonValueKind.Array
                ? string.Join(',', factors.EnumerateArray().Where(f => f.TryGetProperty("status", out var state) && state.ValueEquals("verified"))
                    .Select(f => f.GetProperty("id").GetString()).Order(StringComparer.Ordinal)) : "", user.TryGetProperty("email", out var email) ? email.GetString() ?? "" : "");
        if (code is "session_not_found" or "session_expired" or "user_banned" or "user_not_found" or "bad_jwt") return (false, "", "");
        throw Unavailable();
    }

    // The provider checks the current password and requires aal2 when the account has a verified factor.
    public async Task ChangePasswordAsync(string userToken, string current, string next, CancellationToken ct)
    {
        var (status, code, _) = await supabase.AuthAsync(HttpMethod.Put, "user", new { password = next, current_password = current }, userToken, ct);
        if (status == HttpStatusCode.OK) return;
        throw code switch
        {
            "current_password_invalid" or "current_password_required" => new RuleViolation("La contraseña actual no es correcta."),
            "same_password" => new RuleViolation("La contraseña nueva debe ser distinta."),
            "weak_password" => new RuleViolation("El proveedor de identidad rechazó la contraseña por débil."),
            "insufficient_aal" => new StepUpRequired(StepUpRequired.Mfa),
            _ => Unavailable()
        };
    }

    // Supabase deletes every session of the account in the same transaction as the new password.
    public async Task ResetPasswordAsync(string subject, string password, CancellationToken ct)
    {
        var (status, code, _) = await supabase.AuthAsync(HttpMethod.Put, "admin/users/" + subject, new { password }, null, ct);
        if (code == "weak_password") throw new RuleViolation("El proveedor de identidad rechazó la contraseña por débil.");
        if (status != HttpStatusCode.OK) throw Unavailable();
    }

    public async Task RemoveFactorsAsync(string subject, CancellationToken ct)
    {
        var (status, _, factors) = await supabase.AuthAsync(HttpMethod.Get, $"admin/users/{subject}/factors", null, null, ct);
        if (status != HttpStatusCode.OK) throw Unavailable();
        foreach (var factor in factors.EnumerateArray())
        {
            var (removed, code, _) = await supabase.AuthAsync(HttpMethod.Delete, $"admin/users/{subject}/factors/{factor.GetProperty("id").GetString()}", null, null, ct);
            if (removed != HttpStatusCode.OK && code != "mfa_factor_not_found") throw Unavailable();
        }
    }
    private static CloudUnavailable Unavailable() => new("El proveedor de identidad no está disponible.", code: CloudUnavailable.Identity);
}
