using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;

namespace Agropecuaria.Infrastructure;

internal static class CloudHttp
{
    // No network or no name resolution is this terminal's connection. Anything else points at the remote service.
    public static CloudUnavailable Unreachable(string service, string message, Exception? cause = null) =>
        !NetworkInterface.GetIsNetworkAvailable() || cause is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError }
            ? new("Sin conexión a internet.", code: CloudUnavailable.NoInternet) : new(message, code: service);
    // Not JSON, or a page whose declared charset does not exist.
    public static bool Unreadable(Exception ex) => ex is JsonException or InvalidOperationException or NotSupportedException;
    public static TimeSpan? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter is { } asked ? asked.Delta ?? asked.Date - DateTimeOffset.UtcNow : null;
}

// Runs on the POS with the publishable key only. That key identifies the project and grants nothing by itself.
public sealed class SupabaseIdentity(HttpClient http, Uri? project, string publishableKey, TimeProvider? time = null) : IIdentityProvider
{
    private const string Message = "El proveedor de identidad no está disponible.", MailLimit = "over_email_send_rate_limit";

    public async Task<IdentityTokens> SignInAsync(string email, string password, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Length > 254 || password is null || password.Length is 0 or > 128)
            throw new CloudIdentityRejected(CloudIdentityRejected.InvalidCredentials);
        return Tokens(await Send(HttpMethod.Post, "token?grant_type=password", new { email, password }, null, ct, CloudIdentityRejected.InvalidCredentials));
    }
    public async Task<IdentityTokens> RefreshAsync(string refreshToken, CancellationToken ct) =>
        Tokens(await Send(HttpMethod.Post, "token?grant_type=refresh_token", new { refresh_token = refreshToken }, null, ct, CloudIdentityRejected.Expired));

    // Verifying a factor that was only enrolled also activates it.
    public async Task<IdentityTokens> VerifyMfaAsync(string accessToken, string code, CancellationToken ct)
    {
        if (code.Length != 6 || !code.All(char.IsAsciiDigit)) throw new StepUpRequired(StepUpRequired.WrongCode);
        var factors = Factors(await Send(HttpMethod.Get, "user", null, accessToken, ct));
        var candidates = factors.Where(f => f.Verified).ToList();
        if (candidates.Count == 0) candidates = factors;
        if (candidates.Count == 0) throw new StepUpRequired(StepUpRequired.Enroll);
        foreach (var factor in candidates)
        {
            var challenge = await Send(HttpMethod.Post, $"factors/{factor.Id}/challenge", new { }, accessToken, ct);
            try
            {
                return Tokens(await Send(HttpMethod.Post, $"factors/{factor.Id}/verify",
                    new { challenge_id = challenge.GetProperty("id").GetString(), code }, accessToken, ct)) with { HasMfa = true };
            }
            catch (StepUpRequired ex) when (ex.Code == StepUpRequired.WrongCode) { }
        }
        throw new StepUpRequired(StepUpRequired.WrongCode);
    }
    public async Task<MfaEnrollment> EnrollMfaAsync(string accessToken, CancellationToken ct)
    {
        // An abandoned enrollment never became a factor. Remove it so only the newest secret can be confirmed.
        foreach (var stale in Factors(await Send(HttpMethod.Get, "user", null, accessToken, ct)).Where(f => !f.Verified))
            await Send(HttpMethod.Delete, "factors/" + stale.Id, null, accessToken, ct);
        var factor = await Send(HttpMethod.Post, "factors",
            new { factor_type = "totp", friendly_name = Guid.NewGuid().ToString("N"), issuer = "Agropecuaria CM" }, accessToken, ct);
        var totp = factor.GetProperty("totp");
        return new(totp.GetProperty("secret").GetString()!, totp.GetProperty("uri").GetString()!);
    }
    public Task SignOutAsync(string accessToken, CancellationToken ct) => Send(HttpMethod.Post, "logout?scope=local", null, accessToken, ct);

    // The answer is the same whether or not the address has an account. Only a real account reaches the limit of messages.
    public async Task RequestRecoveryAsync(string email, CancellationToken ct)
    {
        if (!System.Net.Mail.MailAddress.TryCreate(email, out _)) throw new RuleViolation("Correo inválido.");
        try { await Send(HttpMethod.Post, "recover", new { email }, null, ct); }
        catch (CloudUnavailable ex) when (ex.Code == MailLimit) { }
    }

    public async Task<IdentityTokens> VerifyEmailAsync(string email, string code, CancellationToken ct) =>
        Tokens(await Send(HttpMethod.Post, "verify", new { type = "recovery", email, token = code }, null, ct, CloudIdentityRejected.WrongRecoveryCode));

    public async Task RecoverAsync(RecoverPasswordRequest request, CancellationToken ct)
    {
        CloudPassword.Validate(request.NewPassword);
        var session = await VerifyEmailAsync(request.Email, request.Code, ct);
        try
        {
            // Access to the mailbox does not replace the second factor of an administrator.
            if (session.HasMfa) session = await VerifyMfaAsync(session.AccessToken, request.MfaCode ?? throw new StepUpRequired(StepUpRequired.Mfa), ct);
            await Send(HttpMethod.Put, "user", new { password = request.NewPassword }, session.AccessToken, ct); // Also closes every other session.
        }
        finally
        {
            // Best effort: the password may already be changed, and this failure must not hide that.
            try { await SignOutAsync(session.AccessToken, ct); }
            catch (Exception ex) when (ex is CloudUnavailable or CloudIdentityRejected) { }
        }
    }

    private IdentityTokens Tokens(JsonElement body)
    {
        try
        {
            return new(body.GetProperty("access_token").GetString()!, body.GetProperty("refresh_token").GetString()!,
                (time ?? TimeProvider.System).GetUtcNow().AddSeconds(body.GetProperty("expires_in").GetInt32()), Factors(body.GetProperty("user")).Any(f => f.Verified));
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException) { throw new CloudUnavailable(Message, code: CloudUnavailable.Identity); }
    }
    private static List<(string Id, bool Verified)> Factors(JsonElement user) =>
        user.ValueKind == JsonValueKind.Object && user.TryGetProperty("factors", out var factors) && factors.ValueKind == JsonValueKind.Array
            ? [.. factors.EnumerateArray().Where(f => f.GetProperty("factor_type").GetString() == "totp")
                .Select(f => (f.GetProperty("id").GetString()!, f.GetProperty("status").GetString() == "verified"))] : [];

    private async Task<JsonElement> Send(HttpMethod method, string path, object? body, string? accessToken, CancellationToken ct, string? malformed = null)
    {
        if (project == null || publishableKey.Length == 0) throw new CloudUnavailable("El proveedor de identidad aún no está configurado.", code: CloudUnavailable.Identity);
        try
        {
            using var request = new HttpRequestMessage(method, new Uri(project, "auth/v1/" + path));
            request.Headers.Add("apikey", publishableKey);
            request.Headers.Add("X-Supabase-Api-Version", "2024-01-01");
            if (accessToken != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            if (body != null) request.Content = JsonContent.Create(body);
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == System.Net.HttpStatusCode.NoContent) return default;
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (response.IsSuccessStatusCode) return json;
            throw Failure(json.ValueKind == JsonValueKind.Object && json.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString() : null,
                CloudHttp.RetryAfter(response), malformed);
        }
        catch (HttpRequestException ex) { throw CloudHttp.Unreachable(CloudUnavailable.Identity, Message, ex); }
        catch (Exception ex) when (CloudHttp.Unreadable(ex)) { throw new CloudUnavailable(Message, code: CloudUnavailable.Identity); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw CloudHttp.Unreachable(CloudUnavailable.Identity, Message); }
    }
    // Only documented, definitive codes end a session. A proxy page, a rate limit or an unknown error is an outage.
    private static Exception Failure(string? code, TimeSpan? retryAfter, string? malformed) => code switch
    {
        "invalid_credentials" => new CloudIdentityRejected(CloudIdentityRejected.InvalidCredentials),
        "user_banned" or "user_not_found" or "email_not_confirmed" => new CloudIdentityRejected(),
        "refresh_token_not_found" or "refresh_token_already_used" or "session_not_found" or "session_expired" or "bad_jwt" or "no_authorization"
            => new CloudIdentityRejected(CloudIdentityRejected.Expired),
        "otp_expired" => new CloudIdentityRejected(CloudIdentityRejected.WrongRecoveryCode),
        "mfa_verification_failed" or "mfa_challenge_expired" => new StepUpRequired(StepUpRequired.WrongCode),
        "insufficient_aal" => new StepUpRequired(StepUpRequired.Mfa),
        "weak_password" => new RuleViolation("El proveedor de identidad rechazó la contraseña por débil."),
        "same_password" => new RuleViolation("La contraseña nueva debe ser distinta."),
        "validation_failed" when malformed != null => new CloudIdentityRejected(malformed),
        MailLimit => new CloudUnavailable(Message, retryAfter, MailLimit),
        _ => new CloudUnavailable(Message, retryAfter, CloudUnavailable.Identity)
    };
}
