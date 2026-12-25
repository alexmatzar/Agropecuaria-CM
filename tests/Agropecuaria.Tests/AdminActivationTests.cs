using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agropecuaria.Contracts;
using Agropecuaria.Infrastructure;
using Npgsql;
using Xunit;
using static Agropecuaria.Tests.IdentityIntegrationTests;

namespace Agropecuaria.Tests;

// Group E: who may become an administrator the first time, with the real identity provider and its local mailbox.
[Trait("Category", "Supabase")]
public sealed class AdminActivationTests
{
    [Fact]
    public async Task AKnownTemporaryPasswordNeverTakesAnAdministratorAccount()
    {
        using var demo = new Demo(); await demo.BootstrapAsync(); demo.StartAuthority();
        using var office = demo.StartTerminal(); using var stranger = demo.StartTerminal(); await demo.ReadyAsync(office.Http); await demo.ReadyAsync(stranger.Http); await demo.WaitForAuthorityAsync();
        await demo.LoginOwnerAsync(office.Http);
        var email = $"hired-{Guid.NewGuid():N}@example.test";
        using var created = await office.Http.PostAsJsonAsync("api/admin/users", new CreateUserRequest(email, "Hired", "Admin", demo.Password, Guid.NewGuid())); created.EnsureSuccessStatusCode();
        var hired = (await created.Content.ReadFromJsonAsync<UserView>())!;

        // Somebody saw the temporary password. They register their own authenticator, by the terminal and by the provider itself.
        using var direct = new HttpClient(); var provider = new SupabaseIdentity(direct, new Uri(TestStack.Url), TestStack.Get("PUBLISHABLE_KEY"));
        var session = await provider.SignInAsync(email, demo.Password, default); var stolen = (await provider.EnrollMfaAsync(session.AccessToken, default)).Secret;
        var strong = await provider.VerifyMfaAsync(session.AccessToken, TestIdentity.Totp(stolen), default);
        Assert.Equal((HttpStatusCode.Forbidden, "email_verification_required"), await Post(stranger.Http, "api/auth/login", new LoginRequest(email, demo.Password, TestIdentity.Totp(stolen))));
        Assert.Equal((HttpStatusCode.Unauthorized, "invalid_recovery_code"), await Post(stranger.Http, "api/auth/login", new LoginRequest(email, demo.Password, TestIdentity.Totp(stolen), "12345678")));
        async Task<HttpStatusCode> Central(string path, object? body = null)
        {
            using var http = new HttpClient { BaseAddress = new Uri(demo.AuthorityUrl) }; http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", strong.AccessToken);
            using var response = body == null ? await http.GetAsync(path) : await http.PostAsJsonAsync(path, body); return response.StatusCode;
        }
        var scope = $"v1/tenants/{demo.Identity.TenantId}/stores/{demo.Identity.StoreId}/";
        Assert.Equal(HttpStatusCode.Forbidden, await Central("v1/auth/authorize", new CloudAuthorizationRequest(demo.Identity.TenantId, demo.Identity.StoreId, Guid.NewGuid())));
        foreach (var path in new[] { "users", "audit", "reviews" }) Assert.Equal(HttpStatusCode.Forbidden, await Central(scope + path));
        // Not even with a mailbox of their own, if the provider ever let them change the address of the account.
        var theirs = $"thief-{Guid.NewGuid():N}@example.test"; TestIdentity.ChangeEmail(email, theirs);
        await provider.RequestRecoveryAsync(theirs, default);
        Assert.Equal((HttpStatusCode.Forbidden, "email_verification_required"), await Post(stranger.Http, "api/auth/login",
            new LoginRequest(theirs, demo.Password, TestIdentity.Totp(stolen), await TestIdentity.RecoveryCode(theirs))));
        TestIdentity.ChangeEmail(theirs, email); TestIdentity.Backdate(email, TimeSpan.FromMinutes(2));
        Assert.Equal(1, demo.Database.Scalar<long>("SELECT count(*) FROM cloud_admin_factors")); // Only the owner.

        // The person cannot enter either, says so, and the owner removes the foreign authenticator. The mailbox decides from there.
        Assert.Equal((HttpStatusCode.NoContent, null), await Post(office.Http, $"api/admin/users/{hired.Id}/reset-mfa", null));
        Assert.Equal((HttpStatusCode.NoContent, null), await Post(office.Http, $"api/admin/users/{hired.Id}/reset-password", new ResetPasswordRequest("Another fictitious password 7!")));
        var own = await Demo.EnrollAsync(stranger.Http, email, "Another fictitious password 7!");
        Assert.NotEqual(own, stolen); Assert.Equal(HttpStatusCode.Unauthorized, await Central(scope + "users"));
        await Assert.ThrowsAnyAsync<Exception>(() => provider.SignInAsync(email, demo.Password, default));
        await Login(stranger.Http, email, "Another fictitious password 7!", TestIdentity.Totp(own));
        var audit = (await office.Http.GetFromJsonAsync<List<CloudAuditView>>("api/admin/cloud-audit"))!;
        Assert.Contains(audit, a => a.Action == "AdminFactorConfirmed" && a.SubjectId == hired.Id);
        var everything = demo.Database.Scalar<string>("SELECT string_agg(a::text,'') FROM cloud_account_audit a") + demo.Database.Scalar<string>("SELECT string_agg(f::text,'') FROM cloud_admin_factors f") + demo.AllLogs();
        foreach (var secret in new[] { own, stolen, demo.Password, strong.AccessToken }) Assert.DoesNotContain(secret, everything);
    }

    [Fact]
    public async Task TheMailedCodeWorksOnceAndExpires()
    {
        using var demo = new Demo(); await demo.BootstrapAsync(); demo.StartAuthority();
        using var till = demo.StartTerminal(); await demo.ReadyAsync(till.Http); await demo.WaitForAuthorityAsync();
        using var enrolled = await till.Http.PostAsJsonAsync("api/auth/mfa/enroll", new LoginRequest(demo.Email, demo.Password)); enrolled.EnsureSuccessStatusCode();
        var secret = (await enrolled.Content.ReadFromJsonAsync<MfaEnrollment>())!.Secret;
        Task<(HttpStatusCode, string?)> Enter(string code) => Post(till.Http, "api/auth/login", new LoginRequest(demo.Email, demo.Password, TestIdentity.Totp(secret), code));

        await Post(till.Http, "api/auth/recovery", new RecoveryRequest(demo.Email)); var late = await TestIdentity.RecoveryCode(demo.Email);
        TestIdentity.Backdate(demo.Email, TimeSpan.FromMinutes(16));
        Assert.Equal((HttpStatusCode.Unauthorized, "invalid_recovery_code"), await Enter(late));
        await Post(till.Http, "api/auth/recovery", new RecoveryRequest(demo.Email));
        string fresh = late; await Eventually(async () => (fresh = await TestIdentity.RecoveryCode(demo.Email)) != late);
        Assert.Equal((HttpStatusCode.OK, null), await Enter(fresh));
        Assert.Equal((HttpStatusCode.Unauthorized, "invalid_recovery_code"), await Enter(fresh)); // Spent.
        await Login(till.Http, demo.Email, demo.Password, TestIdentity.Totp(secret)); // The ordinary login never asks for it again.
    }

    [Fact]
    public void TheProofBelongsToOneAuthenticatorOfOnePersonInOneStore()
    {
        using var database = new PostgresFixture(); var one = database.Bootstrap("one", "one@example.test"); var two = database.Bootstrap("two", "two@example.test");
        Assert.False(database.Directory.ConfirmFactors(one, "a", mailbox: false)); Assert.False(database.Directory.ConfirmFactors(one, "", mailbox: true));
        Assert.True(database.Directory.ConfirmFactors(one, "a", mailbox: true)); Assert.True(database.Directory.ConfirmFactors(one, "a", mailbox: false));
        Assert.False(database.Directory.ConfirmFactors(one, "a,b", mailbox: false)); Assert.False(database.Directory.ConfirmFactors(one, "b", mailbox: false)); // Another one, added or in its place.
        Assert.False(database.Directory.ConfirmFactors(two, "a", mailbox: false));
        Assert.Equal(1, database.Scalar<long>("SELECT count(*) FROM cloud_account_audit WHERE action='AdminFactorConfirmed'"));
        using var db = database.Open(); using var tx = db.BeginTransaction();
        using var command = new NpgsqlCommand($"SELECT set_config('app.tenant_id','{two.TenantId}',true),set_config('app.store_id','{two.StoreId}',true)", db); command.ExecuteNonQuery();
        command.CommandText = "SELECT count(*) FROM cloud_admin_factors"; Assert.Equal(0L, command.ExecuteScalar());
        command.CommandText = "DELETE FROM cloud_admin_factors"; Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, Assert.Throws<PostgresException>(() => command.ExecuteNonQuery()).SqlState);
    }
}
