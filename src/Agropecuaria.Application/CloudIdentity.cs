using Agropecuaria.Contracts;

namespace Agropecuaria.Application;

public sealed class CloudUnavailable(string message = "Se requiere conexión con el servicio de identidad.", TimeSpan? retryAfter = null,
    string code = CloudUnavailable.Authority) : Exception(message)
{
    public const string NoInternet = "no_internet", Identity = "identity_unavailable", Authority = "authority_unavailable", Clock = "clock_skew";
    public TimeSpan? RetryAfter { get; } = retryAfter;
    public string Code => code;
}
// The account is valid but this operation needs a second factor. It never revokes the session by itself.
public sealed class StepUpRequired(string code) : Exception(code switch
{
    Mfa => "Se requiere el código del segundo factor.",
    Enroll => "La cuenta de administrador debe registrar un segundo factor antes de entrar.",
    Mailbox => "Confirme este autenticador una vez con el código enviado a su correo.",
    WrongCode => "El código del segundo factor no es válido o venció.",
    _ => "Confirme esta operación con un código reciente del segundo factor."
})
{
    public const string Mfa = "mfa_required", Enroll = "mfa_enrollment_required", WrongCode = "mfa_invalid_code", Mailbox = "email_verification_required", Recent = "reauthentication_required";
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    public string Code => code;
}
// A definitive answer from the provider or the authority. Never used for a network failure.
public sealed class CloudIdentityRejected(string code = CloudIdentityRejected.Revoked) : Exception(code switch
{
    InvalidCredentials => "Correo o contraseña incorrectos.",
    Expired => "La sesión terminó. Inicie sesión de nuevo.",
    WrongRecoveryCode => "El código de recuperación no es válido o venció.",
    _ => "No se pudo validar la cuenta o sus permisos en la nube."
})
{
    public const string InvalidCredentials = "invalid_credentials", Expired = "session_expired", Revoked = "account_revoked", WrongRecoveryCode = "invalid_recovery_code";
    public string Code => code;
}
// One rule for every password that reaches the provider. Supabase Auth hashes with bcrypt, which reads 72 bytes, not characters.
public static class CloudPassword
{
    public static void Validate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length < 15 || System.Text.Encoding.UTF8.GetByteCount(value) > 72)
            throw new Agropecuaria.Domain.RuleViolation("La contraseña requiere al menos 15 caracteres y como máximo 72 bytes (las letras con tilde y la ñ ocupan dos).");
    }
}
public sealed record IdentityTokens(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAtUtc, bool HasMfa);
// What a terminal may ask an identity provider. It holds only a publishable key, never an administrative one.
public interface IIdentityProvider
{
    Task<IdentityTokens> SignInAsync(string email, string password, CancellationToken ct);
    Task<IdentityTokens> RefreshAsync(string refreshToken, CancellationToken ct);
    Task<IdentityTokens> VerifyMfaAsync(string accessToken, string code, CancellationToken ct);
    Task<MfaEnrollment> EnrollMfaAsync(string accessToken, CancellationToken ct);
    Task SignOutAsync(string accessToken, CancellationToken ct);
    Task RequestRecoveryAsync(string email, CancellationToken ct);
    Task RecoverAsync(RecoverPasswordRequest request, CancellationToken ct);
    // Spends the code that RequestRecoveryAsync sent. The session it opens is the provider's own proof of access to the mailbox.
    Task<IdentityTokens> VerifyEmailAsync(string email, string code, CancellationToken ct);
}
public interface ICloudAuthority
{
    Task<IReadOnlyList<StoreAccess>> DiscoverAsync(string accessToken, CancellationToken ct);
    Task<CloudGrant> AuthorizeAsync(string accessToken, CloudAuthorizationRequest request, CancellationToken ct);
    Task<IReadOnlyList<UserView>> ListUsersAsync(string accessToken, Guid tenantId, Guid storeId, CancellationToken ct);
    Task<UserView> CreateUserAsync(string accessToken, Guid tenantId, Guid storeId, CreateUserRequest request, CancellationToken ct);
    Task<UserView> UpdateUserAsync(string accessToken, Guid tenantId, Guid storeId, Guid userId, UpdateUserRequest request, CancellationToken ct);
    Task ResetPasswordAsync(string accessToken, Guid tenantId, Guid storeId, Guid userId, string password, CancellationToken ct);
    Task ResetMfaAsync(string accessToken, Guid tenantId, Guid storeId, Guid userId, CancellationToken ct);
    Task ChangePasswordAsync(string accessToken, Guid tenantId, Guid storeId, ChangePasswordRequest request, CancellationToken ct);
}
// Uid is the internal principal, not the provider's subject.
public sealed record CachedCloudSession(string TokenHash, string Uid, string RefreshToken);
public interface ICloudSessionCache
{
    LoginResult BeginCloudSession(CloudGrant grant, string refreshToken);
    OperatorIdentity? AuthenticateCloudSession(string token);
    bool HasExpired(string token);
    bool NeedsRevalidation(string token);
    CachedCloudSession? GetCloudSession(string token);
    IReadOnlyList<CachedCloudSession> ActiveCloudSessions();
    void SaveRefreshToken(CachedCloudSession session, string refreshToken);
    void RenewCloudSession(CachedCloudSession session, CloudGrant grant);
    void RevokeCloudUser(Guid userId);
    void RevokeCloudSession(CachedCloudSession session);
}
