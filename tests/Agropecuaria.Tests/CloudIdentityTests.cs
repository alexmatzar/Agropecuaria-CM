using System.Security.Cryptography;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Agropecuaria.Infrastructure;
using Xunit;

namespace Agropecuaria.Tests;

public sealed class CloudIdentityTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), "agropecuaria-cloud-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private readonly InstallationIdentity installation = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "GTQ");
    private readonly Clock clock = new();
    private readonly FakeProvider provider;
    private readonly FakeAuthority authority;
    private readonly SqlitePosStore cache;
    private readonly CloudOperatorService service;
    public CloudIdentityTests()
    {
        provider = new(clock);
        cache = new SqlitePosStore(Path.Combine(path, "secure.db"), installation, key, clock); cache.Initialize();
        authority = new FakeAuthority(new(installation.TenantId, installation.StoreId, "uid-one",
            new(Guid.NewGuid(), "owner@example.test", "Owner", "Admin", true, false), 1, clock.GetUtcNow(), clock.GetUtcNow().AddHours(24)));
        service = new(provider, authority, cache, cache, installation, clock);
    }
    [Fact]
    public async Task LoginAlwaysRequiresOnlineIdentityAndNeverFallsBackToStoredPasswords()
    {
        cache.BootstrapAdministrator("owner", "Local owner", "Local password for tests 123!");
        provider.Available = false;
        await Assert.ThrowsAsync<CloudUnavailable>(() => service.LoginAsync(new("owner", "Local password for tests 123!"), default));
        Assert.Empty(cache.ActiveCloudSessions());
    }
    [Fact]
    public async Task GrantedSessionContinuesOfflineButCannotBeExtendedByNetworkFailure()
    {
        var login = await service.LoginAsync(new("owner@example.test", "password"), default);
        Assert.NotNull(service.Authenticate(login.AccessToken));
        provider.Available = false; clock.Advance(TimeSpan.FromHours(23)); await service.RevalidateAsync(default);
        Assert.NotNull(service.Authenticate(login.AccessToken));
        clock.Advance(TimeSpan.FromHours(2)); Assert.Null(service.Authenticate(login.AccessToken));
    }
    [Fact]
    public async Task FailedAccountSwitchPreservesSessionAndSuccessfulSwitchRevokesPreviousToken()
    {
        var first = await service.LoginAsync(new("owner@example.test", "password"), default);
        provider.Available = false;
        await Assert.ThrowsAsync<CloudUnavailable>(() => service.LoginAsync(new("other@example.test", "password"), default));
        Assert.NotNull(service.Authenticate(first.AccessToken));
        provider.Available = true;
        var second = await service.LoginAsync(new("owner@example.test", "password"), default);
        Assert.Null(service.Authenticate(first.AccessToken)); Assert.NotNull(service.Authenticate(second.AccessToken));
    }
    [Fact]
    public async Task CloudRevocationRemovesCachedSessionOnReconnection()
    {
        var login = await service.LoginAsync(new("owner@example.test", "password"), default);
        authority.Rejected = true; await service.RevalidateAsync(default); Assert.Null(service.Authenticate(login.AccessToken));
    }
    [Fact]
    public async Task CurrentCloudRoleReplacesOldCachedRole()
    {
        var login = await service.LoginAsync(new("owner@example.test", "password"), default);
        authority.Grant = authority.Grant with { User = authority.Grant.User with { Role = "Viewer" }, MembershipVersion = 2 };
        await service.RevalidateAsync(default); Assert.Equal(OperatorRole.Viewer, service.Authenticate(login.AccessToken)!.Role);
    }
    [Fact]
    public async Task LocalPasswordsAreNeverStoredAndScopeCannotBeSpoofed()
    {
        var login = await service.LoginAsync(new("owner@example.test", "password"), default);
        using var connection = SqliteDatabase.Open(Path.Combine(path, "secure.db"), key);
        using var command = connection.CreateCommand(); command.CommandText = "SELECT password_hash FROM operators WHERE firebase_uid='uid-one'";
        Assert.Equal("", command.ExecuteScalar());
        authority.Grant = authority.Grant with { TenantId = Guid.NewGuid() };
        await Assert.ThrowsAsync<CloudIdentityRejected>(() => service.LoginAsync(new("owner@example.test", "password"), default));
        Assert.NotNull(service.Authenticate(login.AccessToken));
    }
    [Fact]
    public async Task FreshInstallationRestoresSameUserIdentityAndRoleFromAuthority()
    {
        var first = await service.LoginAsync(new("owner@example.test", "password"), default);
        var newKey = RandomNumberGenerator.GetBytes(32);
        var fresh = new SqlitePosStore(Path.Combine(path, "fresh.db"), installation with { DeviceId = Guid.NewGuid() }, newKey, clock); fresh.Initialize();
        var replacement = new CloudOperatorService(provider, authority, fresh, fresh, installation);
        var recovered = await replacement.LoginAsync(new("owner@example.test", "password"), default);
        Assert.Equal(first.User.Id, recovered.User.Id); Assert.Equal(first.User.Role, recovered.User.Role);
        CryptographicOperations.ZeroMemory(newKey);
    }
    [Fact]
    public async Task LogoutWorksOfflineAndCachedUserCannotBeUsedForOfflineLogin()
    {
        var login = await service.LoginAsync(new("owner@example.test", "password"), default); provider.Available = false;
        service.Logout(login.AccessToken); Assert.Null(service.Authenticate(login.AccessToken));
        await Assert.ThrowsAsync<CloudUnavailable>(() => service.LoginAsync(new("owner@example.test", "password"), default));
    }
    [Fact]
    public async Task LogoutNeverWaitsForARenewalInProgressAndStillEndsTheRenewedSession()
    {
        var login = await service.LoginAsync(new("owner@example.test", "password"), default);
        clock.Advance(TimeSpan.FromMinutes(58)); authority.Refresh(clock); provider.Blocked = new();
        var renewal = service.RevalidateAsync(default);
        await Task.Run(() => service.Logout(login.AccessToken)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(service.Authenticate(login.AccessToken)); Assert.False(renewal.IsCompleted);
        provider.Blocked.SetResult(); await renewal;
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref provider.SignOuts) == 1, 5000)); // The provider learns about it afterwards.
        Assert.Empty(cache.ActiveCloudSessions());
    }
    [Theory]
    [InlineData(10)]
    [InlineData(-10)]
    [InlineData(25 * 60)]
    public async Task WrongLocalClockNeverRevokesNorExtendsAValidSession(int minutes)
    {
        var login = await service.LoginAsync(new("owner@example.test", "password"), default);
        var granted = authority.Grant.OfflineUntilUtc;
        authority.Grant = authority.Grant with { User = authority.Grant.User with { Role = "Viewer" }, MembershipVersion = 2 };
        clock.Advance(TimeSpan.FromMinutes(minutes)); // The authority keeps the real time.
        Assert.Equal(CloudUnavailable.Clock, (await Assert.ThrowsAsync<CloudUnavailable>(() => service.LoginAsync(new("owner@example.test", "password"), default))).Code);
        if (clock.GetUtcNow() < granted)
        {
            Assert.Equal(CloudUnavailable.Clock, (await Assert.ThrowsAsync<CloudUnavailable>(() => service.RevalidateSessionAsync(login.AccessToken, default))).Code);
            Assert.Equal(OperatorRole.Viewer, service.Authenticate(login.AccessToken)!.Role); // A confirmed change of role still applies.
        }
        clock.Advance(granted - clock.GetUtcNow() - TimeSpan.FromSeconds(1)); Assert.NotNull(service.Authenticate(login.AccessToken));
        clock.Advance(TimeSpan.FromSeconds(2)); Assert.Null(service.Authenticate(login.AccessToken));
    }
    [Fact]
    public async Task UserAdministrationRequiresConnectivityEvenForCachedAdmin()
    {
        var login = await service.LoginAsync(new("owner@example.test", "password"), default); authority.Failure = new CloudUnavailable();
        await Assert.ThrowsAsync<CloudUnavailable>(() => service.CreateUserAsync(login.AccessToken, new("other@example.test", "Other", "Cashier", "long enough password"), default));
        Assert.NotNull(service.Authenticate(login.AccessToken));
    }
    [Fact]
    public async Task MinuteRevalidationReusesTheAccessTokenAndRenewsOnlyNearItsExpiry()
    {
        await service.LoginAsync(new("owner@example.test", "password"), default);
        for (var minute = 0; minute < 54; minute++)
        {
            clock.Advance(TimeSpan.FromMinutes(1)); authority.Refresh(clock);
            Assert.True((await service.RevalidateAsync(default)).Healthy);
        }
        Assert.Equal(0, provider.Refreshes); Assert.Equal(55, authority.Tokens.Count);
        clock.Advance(TimeSpan.FromMinutes(2)); authority.Refresh(clock); await service.RevalidateAsync(default);
        Assert.Equal(1, provider.Refreshes);
    }
    [Fact]
    public async Task ParallelOperationsSpendTheRotatingTokenOnlyOnce()
    {
        var login = await service.LoginAsync(new("owner@example.test", "password"), default);
        clock.Advance(TimeSpan.FromMinutes(58)); authority.Refresh(clock);
        await Task.WhenAll(Enumerable.Range(0, 12).Select<int, Task>(i => i % 3 == 0 ? service.RevalidateAsync(default) : service.ListUsersAsync(login.AccessToken, default)));
        Assert.Equal(1, provider.Refreshes); Assert.NotNull(service.Authenticate(login.AccessToken));
        Assert.Equal(provider.Active, Assert.Single(cache.ActiveCloudSessions()).RefreshToken);
    }
    [Fact]
    public async Task LostRenewalResponseAndRestartRecoverWithThePersistedToken()
    {
        var login = await service.LoginAsync(new("owner@example.test", "password"), default);
        clock.Advance(TimeSpan.FromMinutes(58)); authority.Refresh(clock); provider.LoseNextResponse = true;
        Assert.False((await service.RevalidateAsync(default)).Healthy);
        Assert.NotNull(service.Authenticate(login.AccessToken));
        // The process restarts: memory is gone and only the token before the lost rotation is stored.
        var restarted = new CloudOperatorService(provider, authority, cache, cache, installation, clock);
        Assert.True((await restarted.RevalidateAsync(default)).Healthy);
        Assert.Equal(provider.Active, Assert.Single(cache.ActiveCloudSessions()).RefreshToken);
        Assert.NotNull(restarted.Authenticate(login.AccessToken));
    }
    [Fact]
    public async Task RotatedTokenIsPersistedBeforeAuthorityFailureCanLoseIt()
    {
        await service.LoginAsync(new("owner@example.test", "password"), default);
        clock.Advance(TimeSpan.FromMinutes(58)); authority.Failure = new CloudUnavailable(retryAfter: TimeSpan.FromSeconds(9));
        Assert.Equal(new SyncRun(false, TimeSpan.FromSeconds(9)), await service.RevalidateAsync(default));
        Assert.Equal(1, provider.Refreshes); Assert.Equal(provider.Active, Assert.Single(cache.ActiveCloudSessions()).RefreshToken);
    }
    [Fact]
    public async Task OldAccessTokenIsRenewedOnceButAClosedSessionEnds()
    {
        var login = await service.LoginAsync(new("owner@example.test", "password"), default);
        authority.Failure = new CloudIdentityRejected(CloudIdentityRejected.Expired); provider.Available = false;
        Assert.False((await service.RevalidateAsync(default)).Healthy); // The provider cannot confirm it, so nothing is revoked.
        Assert.NotNull(service.Authenticate(login.AccessToken));
        provider.Available = true; provider.Closed = true; await service.RevalidateAsync(default);
        Assert.Null(service.Authenticate(login.AccessToken)); Assert.False(service.HasExpired(login.AccessToken));
    }
    [Fact]
    public async Task DeniedAdministrationKeepsTheSessionAndStepUpNeverRevokesIt()
    {
        var login = await service.LoginAsync(new("owner@example.test", "password"), default);
        authority.Failure = new StepUpRequired(StepUpRequired.Recent);
        await Assert.ThrowsAsync<StepUpRequired>(() => service.ListUsersAsync(login.AccessToken, default));
        Assert.NotNull(service.Authenticate(login.AccessToken));
        await Assert.ThrowsAsync<StepUpRequired>(() => service.ConfirmMfaAsync(login.AccessToken, "000000", default));
        authority.Failure = null; await service.ConfirmMfaAsync(login.AccessToken, "123456", default);
        Assert.Equal(provider.Active, Assert.Single(cache.ActiveCloudSessions()).RefreshToken);
        await service.ListUsersAsync(login.AccessToken, default);
    }
    [Fact]
    public async Task AdministratorWithoutSecondFactorIsToldToEnrollAndGetsNoSession()
    {
        authority.Failure = new StepUpRequired(StepUpRequired.Mfa);
        var missing = await Assert.ThrowsAsync<StepUpRequired>(() => service.LoginAsync(new("owner@example.test", "password"), default));
        Assert.Equal(StepUpRequired.Enroll, missing.Code); Assert.Empty(cache.ActiveCloudSessions());
        provider.HasMfa = true;
        var code = await Assert.ThrowsAsync<StepUpRequired>(() => service.LoginAsync(new("owner@example.test", "password"), default));
        Assert.Equal(StepUpRequired.Mfa, code.Code);
        await Assert.ThrowsAsync<StepUpRequired>(() => service.EnrollMfaAsync(new("owner@example.test", "password"), default));
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref provider.SignOuts) == 3, 5000)); // No partial session stays open at the provider.
    }
    [Fact]
    public async Task ExpiredLeaseIsReportedApartFromRevocationAndKeepsPendingSales()
    {
        var login = await service.LoginAsync(new("owner@example.test", "password"), default); provider.Available = false;
        cache.CreateProduct(new(Guid.NewGuid(), Guid.NewGuid(), "Pendiente", "Count", "Piece", 5, [new("Piece", 100)]), service.Authenticate(login.AccessToken));
        clock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1)); await service.RevalidateAsync(default);
        Assert.Null(service.Authenticate(login.AccessToken)); Assert.True(service.HasExpired(login.AccessToken));
        Assert.Equal(1, cache.PendingCount());
    }
    [Theory]
    [InlineData(System.Net.HttpStatusCode.OK)]
    [InlineData(System.Net.HttpStatusCode.Forbidden)]
    [InlineData(System.Net.HttpStatusCode.Unauthorized)]
    public async Task PageWithAnUnknownCharsetIsAnOutageOfTheAuthority(System.Net.HttpStatusCode status)
    {
        using var http = new HttpClient(new Page(status));
        var remote = new HttpCloudAuthority(http, new Uri("https://authority.example/"));
        var error = await Assert.ThrowsAsync<CloudUnavailable>(() => remote.AuthorizeAsync("token", new(installation.TenantId, installation.StoreId, installation.DeviceId), default));
        Assert.Equal(CloudUnavailable.Authority, error.Code);
    }
    private sealed class Page(System.Net.HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { var body = new StringContent("<html>"); body.Headers.ContentType!.CharSet = "unknown"; return Task.FromResult(new HttpResponseMessage(status) { Content = body }); }
    }
    [Fact]
    public void PasswordLimitCountsBytesLikeTheProviderDoes()
    {
        foreach (var valid in new[] { new string('a', 15), new string('a', 72), new string('ñ', 36) }) CloudPassword.Validate(valid);
        foreach (var invalid in new[] { null, new string('a', 14), new string(' ', 20), new string('a', 73), new string('ñ', 37) })
            Assert.Throws<RuleViolation>(() => CloudPassword.Validate(invalid));
    }
    public void Dispose() { CryptographicOperations.ZeroMemory(key); Directory.Delete(path, true); }
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now += delta;
    }
    // Rotates like Supabase: a used token returns the active one only while it is its direct parent.
    private sealed class FakeProvider(TimeProvider clock) : IIdentityProvider
    {
        private readonly List<string> chain = ["refresh-0"];
        public bool Available { get; set; } = true;
        public bool LoseNextResponse { get; set; }
        public bool Closed { get; set; }
        public bool HasMfa { get; set; }
        public TaskCompletionSource? Blocked { get; set; }
        public int Refreshes { get; private set; }
        public int SignOuts;
        public string Active => chain[^1];
        private IdentityTokens Tokens() => new("access-" + chain.Count, Active, clock.GetUtcNow().AddHours(1), HasMfa);
        public Task<IdentityTokens> SignInAsync(string email, string password, CancellationToken ct) => Available ? Task.FromResult(Tokens()) : throw new CloudUnavailable();
        public async Task<IdentityTokens> RefreshAsync(string refresh, CancellationToken ct)
        {
            await Task.Yield();
            if (Blocked != null) await Blocked.Task;
            if (!Available) throw new CloudUnavailable(code: CloudUnavailable.Identity);
            var index = chain.IndexOf(refresh);
            if (Closed || index < chain.Count - 2 || index < 0) throw new CloudIdentityRejected(CloudIdentityRejected.Expired);
            Refreshes++;
            if (index == chain.Count - 1) chain.Add("refresh-" + chain.Count);
            if (LoseNextResponse) { LoseNextResponse = false; throw new CloudUnavailable(); }
            return Tokens();
        }
        public Task<IdentityTokens> VerifyMfaAsync(string access, string code, CancellationToken ct)
        { if (code != "123456") throw new StepUpRequired(StepUpRequired.WrongCode); chain.Add("refresh-" + chain.Count); HasMfa = true; return Task.FromResult(Tokens()); }
        public Task<MfaEnrollment> EnrollMfaAsync(string access, CancellationToken ct) => Task.FromResult(new MfaEnrollment("SECRET", "otpauth://totp/x"));
        public Task SignOutAsync(string access, CancellationToken ct) { Interlocked.Increment(ref SignOuts); return Task.CompletedTask; }
        public Task RequestRecoveryAsync(string email, CancellationToken ct) => Task.CompletedTask;
        public Task<IdentityTokens> VerifyEmailAsync(string email, string code, CancellationToken ct) =>
            code == "87654321" ? Task.FromResult(Tokens()) : throw new CloudIdentityRejected(CloudIdentityRejected.WrongRecoveryCode);
        public Task RecoverAsync(RecoverPasswordRequest request, CancellationToken ct) => Task.CompletedTask;
    }
    private sealed class FakeAuthority(CloudGrant grant) : ICloudAuthority
    {
        public CloudGrant Grant { get; set; } = grant;
        public void Refresh(TimeProvider clock) => Grant = Grant with { ValidatedAtUtc = clock.GetUtcNow(), OfflineUntilUtc = clock.GetUtcNow().AddHours(24) };
        public bool Rejected { get; set; }
        public Exception? Failure { get; set; }
        public List<string> Tokens { get; } = [];
        public Task<IReadOnlyList<StoreAccess>> DiscoverAsync(string token, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<StoreAccess>>([new(Grant.TenantId, Grant.StoreId, Grant.User.Role)]);
        public Task<CloudGrant> AuthorizeAsync(string token, CloudAuthorizationRequest request, CancellationToken ct)
        { lock (Tokens) Tokens.Add(token); return Failure != null ? throw Failure : Rejected ? throw new AccessDenied() : Task.FromResult(Grant); }
        public Task<IReadOnlyList<UserView>> ListUsersAsync(string token, Guid tenant, Guid store, CancellationToken ct) =>
            Failure != null ? throw Failure : Task.FromResult<IReadOnlyList<UserView>>([Grant.User]);
        public Task<UserView> CreateUserAsync(string token, Guid tenant, Guid store, CreateUserRequest request, CancellationToken ct) => throw Failure ?? new NotImplementedException();
        public Task<UserView> UpdateUserAsync(string token, Guid tenant, Guid store, Guid id, UpdateUserRequest request, CancellationToken ct) => throw new NotImplementedException();
        public Task ResetPasswordAsync(string token, Guid tenant, Guid store, Guid id, string password, CancellationToken ct) => throw new NotImplementedException();
        public Task ResetMfaAsync(string token, Guid tenant, Guid store, Guid id, CancellationToken ct) => throw new NotImplementedException();
        public Task ChangePasswordAsync(string token, Guid tenant, Guid store, ChangePasswordRequest request, CancellationToken ct) => Task.CompletedTask;
    }
}
