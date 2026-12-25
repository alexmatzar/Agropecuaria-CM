using Agropecuaria.Contracts;
using Agropecuaria.Domain;

namespace Agropecuaria.Application;

public sealed class CloudOperatorService(IIdentityProvider provider, ICloudAuthority authority,
    ICloudSessionCache cache, IOperatorAccounts localSessions, InstallationIdentity installation, TimeProvider? time = null)
{
    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(5);
    // One caller at a time: two parallel renewals would spend the same rotating token.
    private readonly SemaphoreSlim gate = new(1, 1);
    // Access tokens live only in memory. SQLite keeps the current refresh token, encrypted.
    private (string Session, IdentityTokens Tokens)? held;
    private CloudAuthorizationRequest Request => new(installation.TenantId, installation.StoreId, installation.DeviceId);

    public OperatorIdentity? Authenticate(string token) => cache.AuthenticateCloudSession(token);
    public bool HasExpired(string token) => cache.HasExpired(token);
    public bool NeedsRevalidation(string token) => cache.NeedsRevalidation(token);

    public async Task<LoginResult> LoginAsync(LoginRequest request, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var tokens = await provider.SignInAsync(request.Username, request.Password, ct);
            LoginResult login;
            try
            {
                if (request.EmailCode != null)
                {
                    // Password, mailbox and authenticator in one session: only that combination activates a new authenticator.
                    var mailbox = await provider.VerifyEmailAsync(request.Username, request.EmailCode, ct);
                    EndRemotely(tokens); tokens = mailbox;
                }
                if (request.MfaCode != null) tokens = await provider.VerifyMfaAsync(tokens.AccessToken, request.MfaCode, ct);
                login = cache.BeginCloudSession(await authority.AuthorizeAsync(tokens.AccessToken, Request, ct), tokens.RefreshToken);
            }
            catch (Exception ex)
            {
                EndRemotely(tokens);
                if (ex is AccessDenied) throw new CloudIdentityRejected();
                if (ex is StepUpRequired { Code: StepUpRequired.Mfa } && !tokens.HasMfa) throw new StepUpRequired(StepUpRequired.Enroll);
                throw;
            }
            EndRemotely(held?.Tokens);
            held = (cache.GetCloudSession(login.AccessToken)!.TokenHash, tokens);
            return login;
        }
        finally { gate.Release(); }
    }

    // Works offline and never waits for a renewal in progress: the local session ends now, the provider is told later.
    public void Logout(string token)
    {
        var session = cache.GetCloudSession(token)?.TokenHash;
        localSessions.Logout(token);
        if (session != null) _ = ForgetAsync(session);
    }
    private async Task ForgetAsync(string session)
    {
        await gate.WaitAsync();
        try { if (held is { } current && current.Session == session) { held = null; EndRemotely(current.Tokens); } }
        finally { gate.Release(); }
    }

    public async Task<MfaEnrollment> EnrollMfaAsync(LoginRequest request, CancellationToken ct)
    {
        var tokens = await provider.SignInAsync(request.Username, request.Password, ct);
        try { return tokens.HasMfa ? throw new StepUpRequired(StepUpRequired.Mfa) : await provider.EnrollMfaAsync(tokens.AccessToken, ct); }
        finally { EndRemotely(tokens); }
    }
    public Task RequestRecoveryAsync(string email, CancellationToken ct) => provider.RequestRecoveryAsync(email, ct);
    public Task RecoverAsync(RecoverPasswordRequest request, CancellationToken ct) => provider.RecoverAsync(request, ct);

    public async Task<SyncRun> RevalidateAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            foreach (var session in cache.ActiveCloudSessions())
            {
                try { await ValidateAsync(session, ct); }
                catch (CloudUnavailable ex) { return new(false, ex.RetryAfter); } // Keep only the lease already granted. Never extend it.
                catch (Exception ex) when (ex is CloudIdentityRejected or StepUpRequired) { }
            }
            return new(true);
        }
        finally { gate.Release(); }
    }
    public Task RevalidateSessionAsync(string token, CancellationToken ct) => WithSession(token, async session => { await ValidateAsync(session, ct); return true; }, ct);

    public Task ConfirmMfaAsync(string token, string code, CancellationToken ct) => WithSession(token, session => WithToken(session, async access =>
    {
        Keep(session, await provider.VerifyMfaAsync(access, code, ct)); return true;
    }, ct), ct);
    public Task<IReadOnlyList<UserView>> ListUsersAsync(string token, CancellationToken ct) => Administer(token,
        access => authority.ListUsersAsync(access, installation.TenantId, installation.StoreId, ct), ct);
    public Task<RegisteredDevice> RegisterDeviceAsync(string token, RegisterDeviceRequest request, CancellationToken ct) => Administer(token,
        access => authority is IDeviceAuthority devices
            ? devices.RegisterDeviceAsync(access, installation.TenantId, installation.StoreId, request, ct)
            : throw new CloudUnavailable("La autoridad no admite registro de dispositivos."), ct);
    public Task<IReadOnlyList<CloudAuditView>> AuditAsync(string token, CancellationToken ct) => Administer(token,
        access => authority is ICloudAuditAuthority audit
            ? audit.AuditAsync(access, installation.TenantId, installation.StoreId, ct)
            : throw new CloudUnavailable("La auditoría central no está disponible."), ct);
    public Task<ReviewPage> ReviewsAsync(string token, bool all, long after, CancellationToken ct) => Review(token, (reviews, access) =>
        reviews.ReviewsAsync(access, installation.TenantId, installation.StoreId, all, after, ct), ct);
    public Task<ReviewPage> DecideAsync(string token, ReviewDecision decision, CancellationToken ct) => Review(token, (reviews, access) =>
        reviews.DecideAsync(access, installation.TenantId, installation.StoreId, decision, ct), ct);
    public Task<ReviewHealth> ReviewHealthAsync(string token, CancellationToken ct) => Review(token, (reviews, access) =>
        reviews.HealthAsync(access, installation.TenantId, installation.StoreId, ct), ct);
    private Task<T> Review<T>(string token, Func<IReviewAuthority, string, Task<T>> action, CancellationToken ct) => Administer(token, access =>
        action(authority as IReviewAuthority ?? throw new CloudUnavailable("La conciliación central no está disponible."), access), ct);
    public Task<UserView> CreateUserAsync(string token, CreateUserRequest request, CancellationToken ct) => Administer(token,
        access => authority.CreateUserAsync(access, installation.TenantId, installation.StoreId, request, ct), ct);
    public Task<UserView> UpdateUserAsync(string token, Guid id, UpdateUserRequest request, CancellationToken ct) => Administer(token, async access =>
    {
        var result = await authority.UpdateUserAsync(access, installation.TenantId, installation.StoreId, id, request, ct);
        cache.RevokeCloudUser(id); return result;
    }, ct);
    public Task ResetPasswordAsync(string token, Guid id, string password, CancellationToken ct) => Administer(token, async access =>
    {
        await authority.ResetPasswordAsync(access, installation.TenantId, installation.StoreId, id, password, ct);
        cache.RevokeCloudUser(id); return true;
    }, ct);
    public Task ResetMfaAsync(string token, Guid id, CancellationToken ct) => Administer(token, async access =>
    {
        await authority.ResetMfaAsync(access, installation.TenantId, installation.StoreId, id, ct);
        cache.RevokeCloudUser(id); return true;
    }, ct);
    public Task ChangePasswordAsync(string token, ChangePasswordRequest request, CancellationToken ct) => Administer(token, async access =>
    {
        var actor = cache.AuthenticateCloudSession(token) ?? throw new CloudIdentityRejected(CloudIdentityRejected.Expired);
        await authority.ChangePasswordAsync(access, installation.TenantId, installation.StoreId, request, ct);
        EndRemotely(held?.Tokens); held = null;
        cache.RevokeCloudUser(actor.Id); return true;
    }, ct);

    private async Task<T> WithSession<T>(string token, Func<CachedCloudSession, Task<T>> action, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await action(cache.GetCloudSession(token) ?? throw new CloudIdentityRejected(CloudIdentityRejected.Expired)); }
        finally { gate.Release(); }
    }
    private Task<T> Administer<T>(string token, Func<string, Task<T>> action, CancellationToken ct) => WithSession(token, async session =>
    {
        try { return await WithToken(session, action, ct); }
        catch (AccessDenied)
        {
            await ValidateAsync(session, ct); // The cached role is out of date: adopt the current one, or end the session.
            throw;
        }
    }, ct);

    private async Task ValidateAsync(CachedCloudSession session, CancellationToken ct)
    {
        try { cache.RenewCloudSession(session, await WithToken(session, access => authority.AuthorizeAsync(access, Request, ct), ct)); }
        catch (Exception ex) when (ex is AccessDenied or CloudIdentityRejected or StepUpRequired)
        {
            // The authority answered: no active membership, or a role that this session cannot prove.
            Revoke(session);
            if (ex is AccessDenied) throw new CloudIdentityRejected();
            throw;
        }
    }
    private async Task<T> WithToken<T>(CachedCloudSession session, Func<string, Task<T>> action, CancellationToken ct)
    {
        try
        {
            var usable = held is { } current && current.Session == session.TokenHash && current.Tokens.ExpiresAtUtc - (time ?? TimeProvider.System).GetUtcNow() > RenewBefore;
            if (usable)
            {
                try { return await action(held!.Value.Tokens.AccessToken); }
                catch (CloudIdentityRejected) { } // Only the provider can tell an old token from a closed session.
            }
            Keep(session, await provider.RefreshAsync(held?.Session == session.TokenHash ? held.Value.Tokens.RefreshToken : session.RefreshToken, ct));
            return await action(held!.Value.Tokens.AccessToken);
        }
        catch (CloudIdentityRejected) { Revoke(session); throw; }
    }
    // The provider already spent the previous token, so the new one is stored before any other step can fail.
    private void Keep(CachedCloudSession session, IdentityTokens tokens)
    {
        cache.SaveRefreshToken(session, tokens.RefreshToken);
        held = (session.TokenHash, tokens);
    }
    private void Revoke(CachedCloudSession session)
    {
        if (held?.Session == session.TokenHash) held = null;
        cache.RevokeCloudSession(session);
    }
    // Best effort. The refresh token is already deleted here, so an unreachable provider leaves nothing usable on this terminal.
    private void EndRemotely(IdentityTokens? tokens)
    {
        if (tokens == null) return;
        _ = Task.Run(async () =>
        {
            try { await provider.SignOutAsync(tokens.AccessToken, CancellationToken.None); }
            catch (Exception ex) when (ex is CloudUnavailable or CloudIdentityRejected) { }
        });
    }
}
