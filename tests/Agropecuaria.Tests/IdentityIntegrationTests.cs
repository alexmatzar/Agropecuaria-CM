using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Infrastructure;
using Xunit;

namespace Agropecuaria.Tests;

[Trait("Category", "Supabase")]
public sealed class IdentityIntegrationTests
{
    [Fact]
    public async Task RealLoginOfflineContinuityAndUserRecoveryOnFreshTerminal()
    {
        using var demo = new Demo();
        await demo.BootstrapAsync(); demo.StartAuthority();
        using var first = demo.StartTerminal(); await demo.ReadyAsync(first.Http);
        var login = await demo.LoginOwnerAsync(first.Http);
        using var products = await first.Http.GetAsync("api/products"); products.EnsureSuccessStatusCode();
        var request = new CreateProductRequest(Guid.NewGuid(), Guid.NewGuid(), "Offline product", "Count", "Piece", 10, [new("Piece", 100)]);
        (await first.Http.PostAsJsonAsync("api/products", request)).EnsureSuccessStatusCode();
        demo.StopAuthority();
        var noLogin = await first.Http.PostAsJsonAsync("api/auth/login", new LoginRequest(demo.Email, demo.Password));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, noLogin.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await first.Http.GetAsync("api/products")).StatusCode);
        var shift = new OpenShiftRequest(Guid.NewGuid(), 0);
        (await first.Http.PostAsJsonAsync("api/cash/open", shift)).EnsureSuccessStatusCode();
        var sale = await first.Http.PostAsJsonAsync("api/sales", new CreateSaleRequest(Guid.NewGuid(), [new(request.ProductId, "Piece", 1)], shift.OperationId, new(100)));
        sale.EnsureSuccessStatusCode();
        var adminOffline = await first.Http.GetAsync("api/admin/users"); Assert.Equal(HttpStatusCode.ServiceUnavailable, adminOffline.StatusCode);
        demo.StartAuthority();
        using var fresh = await demo.EnrollFreshTerminalAsync(); await demo.ReadyAsync(fresh.Http);
        var recovered = await demo.LoginOwnerAsync(fresh.Http);
        Assert.Equal(login.User.Id, recovered.User.Id); Assert.Equal("Admin", recovered.User.Role);
        // This identity-only fixture does not enroll commercial replication.
        Assert.Empty((await fresh.Http.GetFromJsonAsync<List<ProductView>>("api/products"))!);
        var users = await fresh.Http.GetFromJsonAsync<List<UserView>>("api/admin/users"); Assert.Single(users!);
    }

    [Fact]
    public async Task UsersRolesPasswordsAndTenantIsolationAreEnforcedByAuthority()
    {
        using var demo = new Demo(); await demo.BootstrapAsync(); demo.StartAuthority();
        using var owner = demo.StartTerminal(); await demo.ReadyAsync(owner.Http); await demo.LoginOwnerAsync(owner.Http);
        var cashierEmail = $"cashier-{Guid.NewGuid():N}@example.test";
        var newUser = new CreateUserRequest(cashierEmail, "Cashier", "Cashier", demo.Password, Guid.NewGuid());
        using var create = await owner.Http.PostAsJsonAsync("api/admin/users", newUser);
        create.EnsureSuccessStatusCode(); var user = (await create.Content.ReadFromJsonAsync<UserView>())!;
        using var retry = await owner.Http.PostAsJsonAsync("api/admin/users", newUser); retry.EnsureSuccessStatusCode();
        Assert.Equal(user.Id, (await retry.Content.ReadFromJsonAsync<UserView>())!.Id);
        var audit = (await owner.Http.GetFromJsonAsync<List<CloudAuditView>>("api/admin/cloud-audit"))!;
        Assert.Single(audit, e => e.Action == "UserCreated" && e.SubjectId == user.Id);
        using var cashier = demo.StartTerminal(); await demo.ReadyAsync(cashier.Http);
        var login = await Login(cashier.Http, cashierEmail, demo.Password); Assert.True(login.User.MustChangePassword);
        Assert.Equal(HttpStatusCode.Forbidden, (await cashier.Http.GetAsync("api/products")).StatusCode);
        var newPassword = "New cashier password 456789!";
        using var change = await cashier.Http.PostAsJsonAsync("api/auth/password", new ChangePasswordRequest(demo.Password, newPassword)); change.EnsureSuccessStatusCode();
        await Login(cashier.Http, cashierEmail, newPassword);
        Assert.Equal(HttpStatusCode.OK, (await cashier.Http.GetAsync("api/products")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await cashier.Http.GetAsync("api/admin/users")).StatusCode);
        var before = (await owner.Http.GetFromJsonAsync<List<UserView>>("api/admin/users"))!.Single(u => u.Id == user.Id);
        var limit = new UpdateUserRequest("Cashier", true, 500, before.Version);
        Assert.Equal(HttpStatusCode.Forbidden, (await cashier.Http.PatchAsJsonAsync($"api/admin/users/{user.Id}", limit)).StatusCode);
        (await owner.Http.PatchAsJsonAsync($"api/admin/users/{user.Id}", limit)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await owner.Http.PatchAsJsonAsync($"api/admin/users/{user.Id}", limit)).StatusCode);
        (await cashier.Http.PostAsync("api/auth/revalidate", null)).EnsureSuccessStatusCode();
        Assert.Equal(500, (await cashier.Http.GetFromJsonAsync<UserView>("api/auth/me"))!.MaxDiscountBasisPoints);
        using var update = await owner.Http.PatchAsJsonAsync($"api/admin/users/{user.Id}", new UpdateUserRequest("Viewer", true)); update.EnsureSuccessStatusCode();
        (await cashier.Http.PostAsync("api/auth/revalidate", null)).EnsureSuccessStatusCode();
        Assert.Equal("Viewer", (await cashier.Http.GetFromJsonAsync<UserView>("api/auth/me"))!.Role);
        Assert.Equal(HttpStatusCode.Forbidden, (await cashier.Http.PostAsJsonAsync("api/sales", new CreateSaleRequest(Guid.NewGuid(), [new(Guid.NewGuid(), "Piece", 1)], Guid.NewGuid(), new(100)))).StatusCode);
        using var wrongStore = demo.StartTerminal(Guid.NewGuid()); await demo.ReadyAsync(wrongStore.Http);
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrongStore.Http.PostAsJsonAsync("api/auth/login", new LoginRequest(demo.Email, demo.Password, demo.Code))).StatusCode);
        using var disabled = await owner.Http.PatchAsJsonAsync($"api/admin/users/{user.Id}", new UpdateUserRequest("Viewer", false)); disabled.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await cashier.Http.PostAsync("api/auth/revalidate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await cashier.Http.GetAsync("api/products")).StatusCode);
    }

    internal static async Task<(HttpStatusCode Status, string? Code)> Post(HttpClient http, string path, object? body)
    {
        using var response = body == null ? await http.PostAsync(path, null) : await http.PostAsJsonAsync(path, body);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.StartsWith('{') && JsonDocument.Parse(text).RootElement.TryGetProperty("code", out var code) ? code.GetString() : null);
    }

    [Fact]
    public async Task SecondFactorRecoveryAndResetWorkThroughTheTerminalAndFailuresAreToldApart()
    {
        using var demo = new Demo(); await demo.BootstrapAsync(); demo.StartAuthority();
        using var owner = demo.StartTerminal(); using var second = demo.StartTerminal(); await demo.ReadyAsync(owner.Http); await demo.ReadyAsync(second.Http);
        Assert.Equal((HttpStatusCode.Unauthorized, "invalid_credentials"), await Post(owner.Http, "api/auth/login", new LoginRequest(demo.Email, "A wrong fictitious password")));
        Assert.Equal((HttpStatusCode.Forbidden, "mfa_enrollment_required"), await Post(owner.Http, "api/auth/login", new LoginRequest(demo.Email, demo.Password)));
        await demo.LoginOwnerAsync(owner.Http);
        Assert.Equal((HttpStatusCode.Forbidden, "mfa_required"), await Post(second.Http, "api/auth/login", new LoginRequest(demo.Email, demo.Password)));
        Assert.Equal((HttpStatusCode.Forbidden, "mfa_required"), await Post(second.Http, "api/auth/mfa/enroll", new LoginRequest(demo.Email, demo.Password)));
        Assert.Equal((HttpStatusCode.Forbidden, "mfa_invalid_code"), await Post(second.Http, "api/auth/login", new LoginRequest(demo.Email, demo.Password, "x")));
        Assert.Equal((HttpStatusCode.NoContent, null), await Post(owner.Http, "api/auth/mfa/verify", new MfaCodeRequest(demo.Code)));

        var email = $"admin-{Guid.NewGuid():N}@example.test"; const string recovered = "Recovered fictitious password 1!", chosen = "Chosen fictitious password 22!";
        (await owner.Http.PostAsJsonAsync("api/admin/users", new CreateUserRequest(email, "Second", "Admin", demo.Password, Guid.NewGuid()))).EnsureSuccessStatusCode();
        var secret = await Demo.EnrollAsync(second.Http, email, demo.Password);
        var login = await Login(second.Http, email, demo.Password, TestIdentity.Totp(secret)); Assert.True(login.User.MustChangePassword);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(second.Http, "api/auth/password", new ChangePasswordRequest("Not the current password", chosen))).Status);
        Assert.Equal((HttpStatusCode.NoContent, null), await Post(second.Http, "api/auth/password", new ChangePasswordRequest(demo.Password, chosen)));
        Assert.Equal((HttpStatusCode.Unauthorized, "session_revoked"), await Post(second.Http, "api/auth/revalidate", null));
        await Login(second.Http, email, chosen, TestIdentity.Totp(secret)); (await second.Http.GetAsync("api/admin/users")).EnsureSuccessStatusCode();

        using (var visitor = new HttpClient { BaseAddress = second.Http.BaseAddress })
        {
            Assert.Equal((HttpStatusCode.Accepted, null), await Post(visitor, "api/auth/recovery", new RecoveryRequest("nobody-" + email)));
            Assert.Equal((HttpStatusCode.Accepted, null), await Post(visitor, "api/auth/recovery", new RecoveryRequest(email)));
            var code = await TestIdentity.RecoveryCode(email);
            Assert.Equal((HttpStatusCode.Unauthorized, "invalid_recovery_code"), await Post(visitor, "api/auth/recovery/confirm", new RecoverPasswordRequest(email, code == "12345678" ? "87654321" : "12345678", recovered)));
            Assert.Equal((HttpStatusCode.NoContent, null), await Post(visitor, "api/auth/recovery/confirm", new RecoverPasswordRequest(email, code, recovered, TestIdentity.Totp(secret))));
        }
        // Recovery closed the session of the person, wherever it was open.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(second.Http, "api/auth/revalidate", null)).Status);
        await Login(second.Http, email, recovered, TestIdentity.Totp(secret));

        var self = login.User.Id;
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(second.Http, $"api/admin/users/{self}/reset-mfa", null)).Status); // Never for oneself.
        int MustChange() => demo.Database.Scalar<int>($"SELECT must_change FROM cloud_memberships WHERE operator_id='{self}'");
        // Refused before anything changes: a password the provider would truncate, and an account that another business also uses.
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(owner.Http, $"api/admin/users/{self}/reset-password", new ResetPasswordRequest(new string('ñ', 37)))).Status);
        var elsewhere = demo.Database.Bootstrap("elsewhere", "elsewhere@example.test");
        demo.Database.Add(elsewhere, demo.Database.Scalar<string>($"SELECT uid FROM cloud_memberships WHERE operator_id='{self}'"), email, "Second", "Viewer");
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(owner.Http, $"api/admin/users/{self}/reset-password", new ResetPasswordRequest(chosen))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(owner.Http, $"api/admin/users/{self}/reset-mfa", null)).Status);
        Assert.Equal(0, MustChange()); (await second.Http.GetAsync("api/admin/users")).EnsureSuccessStatusCode();
        demo.Database.Execute($"DELETE FROM cloud_memberships WHERE store_id='{elsewhere.StoreId}' AND email='{email}'");

        Assert.Equal((HttpStatusCode.NoContent, null), await Post(owner.Http, $"api/admin/users/{self}/reset-mfa", null));
        Assert.Equal(HttpStatusCode.Forbidden, (await second.Http.GetAsync("api/admin/users")).StatusCode); // Its open session proved a factor that no longer exists.
        Assert.Equal((HttpStatusCode.Forbidden, "mfa_enrollment_required"), await Post(second.Http, "api/auth/login", new LoginRequest(email, recovered)));
        Assert.Equal((HttpStatusCode.NoContent, null), await Post(owner.Http, $"api/admin/users/{self}/reset-password", new ResetPasswordRequest(chosen)));
        Assert.Equal((HttpStatusCode.Unauthorized, "invalid_credentials"), await Post(second.Http, "api/auth/login", new LoginRequest(email, recovered)));

        var audit = (await owner.Http.GetFromJsonAsync<List<CloudAuditView>>("api/admin/cloud-audit"))!;
        foreach (var action in new[] { "UserCreated", "PasswordChanged", "MfaResetRequested", "MfaResetCompleted", "PasswordResetCompleted" }) Assert.Contains(audit, a => a.Action == action && a.SubjectId == self);
        var everything = demo.Database.Scalar<string>("SELECT string_agg(a::text,'') FROM cloud_account_audit a") + demo.Database.Scalar<string>("SELECT string_agg(p::text,'') FROM cloud_user_provisioning p") + demo.AllLogs();
        foreach (var sensitive in new[] { demo.Password, chosen, recovered, secret, "eyJ", "sb_secret_", TestStack.Get("POS_APP_PASSWORD"), TestStack.Get("POS_OWNER_PASSWORD") }) Assert.DoesNotContain(sensitive, everything);

        demo.StopAuthority();
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "authority_unavailable"), await Post(second.Http, "api/auth/login", new LoginRequest(demo.Email, demo.Password, demo.Code)));
        using var lost = demo.StartTerminal(identityUrl: "http://127.0.0.1:1/"); await demo.ReadyAsync(lost.Http);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "identity_unavailable"), await Post(lost.Http, "api/auth/login", new LoginRequest(demo.Email, demo.Password, demo.Code)));
        // Logout needs no connection.
        Assert.Equal((HttpStatusCode.NoContent, null), await Post(owner.Http, "api/auth/logout", null));
        Assert.Equal((HttpStatusCode.Unauthorized, "session_revoked"), await Post(owner.Http, "api/auth/revalidate", null));
    }

    [Fact]
    public async Task OnlyAdministratorRecoversALostSecondFactorThroughTheServerOperator()
    {
        using var demo = new Demo(); await demo.BootstrapAsync(); demo.StartAuthority();
        using var till = demo.StartTerminal(); await demo.ReadyAsync(till.Http); await demo.LoginOwnerAsync(till.Http);
        (await till.Http.GetAsync("api/admin/users")).EnsureSuccessStatusCode();
        var (code, output) = await demo.RunCloudAsync("--reset-admin-mfa"); Assert.True(code == 0, output); Assert.DoesNotContain(demo.Email, output);
        Assert.Equal((HttpStatusCode.Forbidden, "mfa_required"), await Post(till.Http, "api/admin/users", new CreateUserRequest("x@example.test", "X", "Admin", demo.Password, Guid.NewGuid())));
        Assert.Equal((HttpStatusCode.Forbidden, "mfa_enrollment_required"), await Post(till.Http, "api/auth/login", new LoginRequest(demo.Email, demo.Password)));
        await Login(till.Http, demo.Email, demo.Password, TestIdentity.Totp(await Demo.EnrollAsync(till.Http, demo.Email, demo.Password)));
        var audit = (await till.Http.GetFromJsonAsync<List<CloudAuditView>>("api/admin/cloud-audit"))!.Select(a => a.Action);
        Assert.Equal(["MfaResetCompleted", "MfaResetRequestedByServerOperator"], audit.Where(a => a.StartsWith("Mfa", StringComparison.Ordinal))); // Newest first.
    }

    [Fact]
    public async Task OrdinaryPullAnnouncesRoleChangesAndRevokedDeviceKeepsItsPendingSales()
    {
        using var demo = new Demo(); await demo.BootstrapAsync(); demo.StartAuthority();
        using var office = demo.StartTerminal(); using var till = demo.StartTerminal(commercial: true); await demo.ReadyAsync(office.Http); await demo.ReadyAsync(till.Http);
        await demo.LoginOwnerAsync(office.Http); await demo.LoginOwnerAsync(till.Http);
        (await till.Http.PostAsJsonAsync("api/admin/sync/enroll", new EnrollSyncRequest(true, false))).EnsureSuccessStatusCode();
        var product = new CreateProductRequest(Guid.NewGuid(), Guid.NewGuid(), "Producto", "Count", "Piece", 10, [new("Piece", 100)]);
        (await till.Http.PostAsJsonAsync("api/products", product)).EnsureSuccessStatusCode();
        await Eventually(async () => (await till.Http.GetFromJsonAsync<SyncStatus>("api/sync/status"))!.State == "UpToDate");
        var email = $"cashier-{Guid.NewGuid():N}@example.test";
        using var created = await office.Http.PostAsJsonAsync("api/admin/users", new CreateUserRequest(email, "Cashier", "Cashier", demo.Password, Guid.NewGuid()));
        created.EnsureSuccessStatusCode(); var cashier = (await created.Content.ReadFromJsonAsync<UserView>())!;
        await Login(till.Http, email, demo.Password);
        (await till.Http.PostAsJsonAsync("api/auth/password", new ChangePasswordRequest(demo.Password, "Cashier fictitious password 9!"))).EnsureSuccessStatusCode();
        await Login(till.Http, email, "Cashier fictitious password 9!");
        var shift = new OpenShiftRequest(Guid.NewGuid(), 0); (await till.Http.PostAsJsonAsync("api/cash/open", shift)).EnsureSuccessStatusCode();
        await Eventually(async () => (await till.Http.GetFromJsonAsync<SyncStatus>("api/sync/status"))!.PendingCount == 0);

        // Nobody asks the till to revalidate: its next sale triggers a pull that carries the new permission version.
        (await office.Http.PatchAsJsonAsync($"api/admin/users/{cashier.Id}", new UpdateUserRequest("Cashier", true, 700, await Version(office.Http, cashier.Id)))).EnsureSuccessStatusCode();
        var sale = new CreateSaleRequest(Guid.NewGuid(), [new(product.ProductId, "Piece", 1)], shift.OperationId, new(100));
        (await till.Http.PostAsJsonAsync("api/sales", sale)).EnsureSuccessStatusCode();
        await Eventually(async () => (await till.Http.GetFromJsonAsync<UserView>("api/auth/me"))!.MaxDiscountBasisPoints == 700);
        await SyncReaches(till.Http, new("UpToDate", 0, null, null)); // A pull already in flight may bring the change before the sale leaves.

        demo.StopAuthority();
        (await till.Http.PostAsJsonAsync("api/sales", sale with { OperationId = Guid.NewGuid() })).EnsureSuccessStatusCode();
        await SyncReaches(till.Http, new("Offline", 1, null, "authority_unavailable"));
        demo.Database.Execute($"UPDATE cloud_devices SET active=FALSE WHERE store_id='{demo.Identity.StoreId}'"); demo.StartAuthority();
        await SyncReaches(till.Http, new("AttentionRequired", 1, null, "device_revoked"));
        Assert.Equal(HttpStatusCode.Conflict, (await till.Http.PostAsJsonAsync("api/sales", sale with { OperationId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(1, demo.Database.Scalar<long>("SELECT count(*) FROM cloud_sales"));
    }
    private static async Task SyncReaches(HttpClient http, SyncStatus expected)
    {
        SyncStatus? last = null;
        for (var deadline = DateTime.UtcNow.AddSeconds(30); DateTime.UtcNow < deadline; await Task.Delay(100))
            if ((last = (await http.GetFromJsonAsync<SyncStatus>("api/sync/status"))! with { LastSuccessUtc = null }) == expected) return;
        Assert.Equal(expected, last);
    }
    private static async Task<long> Version(HttpClient admin, Guid id) => (await admin.GetFromJsonAsync<List<UserView>>("api/admin/users"))!.Single(u => u.Id == id).Version;
    internal static async Task Eventually(Func<Task<bool>> condition, int seconds = 30)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < deadline; await Task.Delay(100)) if (await condition()) return;
        Assert.Fail("La condición esperada no se cumplió a tiempo.");
    }

    internal static async Task<LoginResult> Login(HttpClient client, string email, string password, string? code = null)
    {
        client.DefaultRequestHeaders.Authorization = null;
        using var response = await client.PostAsJsonAsync("api/auth/login", new LoginRequest(email, password, code));
        Assert.True(response.IsSuccessStatusCode, (int)response.StatusCode + " " + await response.Content.ReadAsStringAsync());
        var login = (await response.Content.ReadFromJsonAsync<LoginResult>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken); return login;
    }
    internal sealed class Demo : IDisposable
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, System.Collections.Concurrent.ConcurrentQueue<string>> Logs = new();
        private readonly string root;
        private readonly string configuration;
        private readonly string path = Path.Combine(Path.GetTempPath(), "agropecuaria-identity-" + Guid.NewGuid().ToString("N"));
        private readonly InstallationIdentity identity = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "GTQ");
        private readonly int cloudPort = Port();
        private Process? cloud;
        public PostgresFixture Database { get; } = new();
        public string Email { get; init; } = $"owner-{Guid.NewGuid():N}@example.test";
        public string Password => "Fictitious owner password 12345!";
        private const string Master = "Master passphrase for local tests only";
        private string? authenticator;
        public string Code => TestIdentity.Totp(authenticator!);
        public string AuthorityUrl => $"http://127.0.0.1:{cloudPort}/";
        public InstallationIdentity Identity => identity;
        public Demo()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(directory.FullName, "Agropecuaria.slnx"))) directory = directory.Parent!;
            root = directory.FullName; configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            Directory.CreateDirectory(path);
        }
        // The first administrator login registers the second factor, as a person would do with an authenticator app.
        public async Task<LoginResult> LoginOwnerAsync(HttpClient client)
        {
            if (authenticator == null) authenticator = await EnrollAsync(client, Email, Password);
            return await Login(client, Email, Password, Code);
        }
        public static async Task<string> EnrollAsync(HttpClient client, string email, string password)
        {
            using var response = await client.PostAsJsonAsync("api/auth/mfa/enroll", new LoginRequest(email, password)); response.EnsureSuccessStatusCode();
            var secret = (await response.Content.ReadFromJsonAsync<MfaEnrollment>())!.Secret;
            // Password and authenticator are not enough the first time: the mailbox confirms this authenticator once.
            Assert.Equal((HttpStatusCode.Forbidden, "email_verification_required"), await Post(client, "api/auth/login", new LoginRequest(email, password, TestIdentity.Totp(secret))));
            Assert.Equal((HttpStatusCode.Accepted, null), await Post(client, "api/auth/recovery", new RecoveryRequest(email)));
            Assert.Equal((HttpStatusCode.OK, null), await Post(client, "api/auth/login", new LoginRequest(email, password, TestIdentity.Totp(secret), await TestIdentity.RecoveryCode(email))));
            TestIdentity.Backdate(email, TimeSpan.FromMinutes(2)); // The provider sends one message a minute to each account.
            return secret;
        }
        // Another store or another business of the same authority has its own scope and its own owner.
        public async Task BootstrapAsync(InstallationIdentity? place = null, string? email = null)
        { var (code, output) = await RunCloudAsync("--bootstrap-owner", place, email); Assert.True(code == 0, output); }
        public async Task<(int Code, string Output)> RunCloudAsync(string command, InstallationIdentity? place = null, string? email = null)
        {
            using var process = StartCloud(command, place, email);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { Assert.Fail(command + " timeout: " + string.Join("\n", Logs[process.Id])); }
            finally { if (!process.HasExited) { process.Kill(true); process.WaitForExit(); } }
            process.WaitForExit(); // Drains the redirected output.
            return (process.ExitCode, string.Join("\n", Logs[process.Id]));
        }
        public Dictionary<string, string> CloudSettings { get; } = []; // Limits of the authority, for the tests that must reach them.
        public string? Provider { get; set; }
        public string? Route { get; set; } // How terminals reach the authority, when it is not directly.
        // The process dies without notice and starts again over the same files.
        public Terminal Crash(Terminal terminal) { terminal.Dispose(); return StartPreparedTerminal(terminal.Workspace, commercial: true); }
        public void StartAuthority() => cloud = StartCloud();
        public async Task WaitForAuthorityAsync()
        {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{cloudPort}/") };
            await ReadyAsync(client);
        }
        public void StopAuthority() { if (cloud != null) { Stop(cloud); cloud.Dispose(); cloud = null; } }
        private Process StartCloud(string? argument = null, InstallationIdentity? place = null, string? email = null)
        {
            var info = Info("Agropecuaria.Cloud.Api");
            info.Environment["Supabase__Url"] = Provider ?? TestStack.Url;
            info.Environment["Supabase__SecretKey"] = TestStack.Get("SECRET_KEY");
            info.Environment["ConnectionStrings__Cloud"] = Database.ConnectionString;
            if (argument != null) info.Environment["ConnectionStrings__CloudMigrations"] = Database.OwnerConnectionString;
            info.Environment["Cloud__Port"] = cloudPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            info.Environment["Bootstrap__TenantId"] = (place ?? identity).TenantId.ToString(); info.Environment["Bootstrap__StoreId"] = (place ?? identity).StoreId.ToString();
            info.Environment["Bootstrap__Email"] = email ?? Email; info.Environment["AGROPECUARIA_CLOUD_OWNER_PASSWORD"] = Password;
            foreach (var (name, value) in CloudSettings) info.Environment[name] = value;
            if (argument != null) info.ArgumentList.Add(argument);
            return Start(info);
        }
        private string PrepareTerminal(Guid? store = null, Guid? tenant = null)
        {
            var terminalPath = Path.Combine(path, Guid.NewGuid().ToString("N"));
            var data = Path.Combine(terminalPath, ".data"); Directory.CreateDirectory(data);
            var scope = identity with { TenantId = tenant ?? identity.TenantId, StoreId = store ?? identity.StoreId, DeviceId = Guid.NewGuid() };
            File.WriteAllText(Path.Combine(data, "development.json"), JsonSerializer.Serialize(new
            { Installation = scope, Sync = new { Enabled = false } }));
            var key = KeyVault.Create(Path.Combine(data, "security", "keyring.json"), Path.Combine(terminalPath, "recovery.key"), Master);
            CryptographicOperations.ZeroMemory(key);
            return terminalPath;
        }
        public string AllLogs() { lock (started) return string.Join('\n', started.SelectMany(id => Logs[id])); }
        private readonly List<int> started = [];
        public Terminal StartTerminal(Guid? store = null, bool commercial = false, string? identityUrl = null, Guid? tenant = null) => StartPreparedTerminal(PrepareTerminal(store, tenant), commercial, identityUrl);
        public async Task<Terminal> RestoreNewTerminalAsync(string sourcePath)
        {
            var destination = PrepareTerminal();
            var folder = Directory.EnumerateDirectories(Path.Combine(sourcePath, ".data", "backups"), "pos-*")
                .Single(p => BackupArchive.Verify(p, Path.Combine(sourcePath, "recovery.key")).Pending == 2);
            var info = Info("Agropecuaria.Security.Cli", tooling: true);
            info.Environment["AGROPECUARIA_WORKSPACE"] = destination;
            info.Environment["AGROPECUARIA_MASTER_PASSWORD"] = Master;
            info.ArgumentList.Add("stage-restore");
            info.ArgumentList.Add(folder);
            info.ArgumentList.Add(Path.Combine(sourcePath, "recovery.key"));
            using var process = Start(info);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.ExitCode == 0, string.Join("\n", Logs[process.Id]));
            return StartPreparedTerminal(destination, commercial: true);
        }
        public async Task<Terminal> EnrollFreshTerminalAsync()
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{cloudPort}/") };
            await ReadyAsync(http);
            var terminalPath = PrepareTerminal(Guid.NewGuid());
            var settings = Path.Combine(terminalPath, ".data", "development.json");
            var info = Info("Agropecuaria.Security.Cli", tooling: true); info.ArgumentList.Add("enroll");
            info.Environment["AGROPECUARIA_WORKSPACE"] = terminalPath;
            info.Environment["Identity__AuthorityEndpoint"] = $"http://127.0.0.1:{cloudPort}/";
            info.Environment["Supabase__Url"] = TestStack.Url; info.Environment["Supabase__PublishableKey"] = TestStack.Get("PUBLISHABLE_KEY");
            info.Environment["AGROPECUARIA_ENROLL_EMAIL"] = Email; info.Environment["AGROPECUARIA_ENROLL_PASSWORD"] = Password;
            using (var enroll = Start(info))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await enroll.WaitForExitAsync(timeout.Token);
                Assert.True(enroll.ExitCode == 0, string.Join("\n", Logs[enroll.Id]));
            }
            using var document = JsonDocument.Parse(File.ReadAllText(settings));
            var actual = document.RootElement.GetProperty("Installation").Deserialize<InstallationIdentity>()!;
            Assert.Equal(identity.TenantId, actual.TenantId); Assert.Equal(identity.StoreId, actual.StoreId);
            Assert.NotEqual(identity.DeviceId, actual.DeviceId);
            Assert.DoesNotContain(Password, File.ReadAllText(settings));
            return StartPreparedTerminal(terminalPath);
        }
        private Terminal StartPreparedTerminal(string terminalPath, bool commercial = false, string? identityUrl = null)
        {
            var port = Port(); var info = Info("Agropecuaria.LocalApi");
            info.Environment["AGROPECUARIA_WORKSPACE"] = terminalPath; info.Environment["AGROPECUARIA_MASTER_PASSWORD"] = Master;
            info.Environment["Identity__AuthorityEndpoint"] = Route ?? AuthorityUrl;
            info.Environment["Supabase__Url"] = identityUrl ?? TestStack.Url; info.Environment["Supabase__PublishableKey"] = TestStack.Get("PUBLISHABLE_KEY");
            info.Environment["Sync__Enabled"] = commercial ? "true" : "false";
            info.Environment["Sync__Mode"] = commercial ? "Cloud" : "Development";
            info.Environment["LocalApi__Port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return new Terminal(terminalPath, Start(info), new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromSeconds(15) });
        }
        private ProcessStartInfo Info(string project, bool tooling = false)
        {
            var info = new ProcessStartInfo("dotnet") { WorkingDirectory = root, RedirectStandardError = true, RedirectStandardOutput = true };
            info.ArgumentList.Add(Path.Combine(root, $"{(tooling ? "tools" : "src")}/{project}/bin/{configuration}/net10.0/{project}.dll"));
            info.Environment["ASPNETCORE_ENVIRONMENT"] = "Development"; return info;
        }
        private Process Start(ProcessStartInfo info)
        {
            var process = Process.Start(info)!;
            var logs = new System.Collections.Concurrent.ConcurrentQueue<string>(); Logs[process.Id] = logs; lock (started) started.Add(process.Id);
            process.OutputDataReceived += (_, e) => { if (e.Data != null && logs.Count < 50_000) logs.Enqueue(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null && logs.Count < 50_000) logs.Enqueue(e.Data); };
            process.BeginOutputReadLine(); process.BeginErrorReadLine(); return process;
        }
        public async Task ReadyAsync(HttpClient client)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                try { if ((await client.GetAsync("health")).IsSuccessStatusCode) return; }
                catch (HttpRequestException) { }
                await Task.Delay(100);
            }
            Assert.Fail("El backend no arrancó en el tiempo esperado.");
        }
        internal static int Port() { using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port; }
        private static void Stop(Process process) { if (!process.HasExited) { process.Kill(true); process.WaitForExit(); } }
        public void Dispose() { StopAuthority(); Database.Dispose(); Directory.Delete(path, true); }
        public sealed class Terminal(string workspace, Process process, HttpClient http) : IDisposable
        {
            public string Workspace => workspace;
            public HttpClient Http => http;
            public void Dispose() { http.Dispose(); Stop(process); process.Dispose(); }
        }
    }
}
