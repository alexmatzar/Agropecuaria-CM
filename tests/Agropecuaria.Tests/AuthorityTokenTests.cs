using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;
using Agropecuaria.Infrastructure;
using Xunit;

namespace Agropecuaria.Tests;

// The real Cloud.Api process against forged and rotated keys. The forger holds the signing key of the disposable stack,
// so each case fails for exactly one reason.
[Trait("Category", "Supabase")]
public sealed class AuthorityTokenTests
{
    private static async Task<(HttpStatusCode Status, string? Code)> Call(HttpClient http, string token, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body == null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request); var text = await response.Content.ReadAsStringAsync();
        if (response.StatusCode == HttpStatusCode.Unauthorized) Assert.Contains(response.Headers.WwwAuthenticate, h => h.Scheme == "Bearer");
        return (response.StatusCode, text.StartsWith('{') && JsonDocument.Parse(text).RootElement.TryGetProperty("code", out var code) ? code.GetString() : null);
    }

    [Fact]
    public async Task ForgedExpiredAndForeignTokensNeverReachTheDirectory()
    {
        using var demo = new IdentityIntegrationTests.Demo(); await demo.BootstrapAsync(); demo.StartAuthority(); await demo.WaitForAuthorityAsync();
        using var http = new HttpClient { BaseAddress = new Uri(demo.AuthorityUrl) };
        var terminal = new SupabaseIdentity(http, new Uri(TestStack.Url), TestStack.Get("PUBLISHABLE_KEY"));
        var weak = await terminal.SignInAsync(demo.Email, demo.Password, default);
        var secret = (await terminal.EnrollMfaAsync(weak.AccessToken, default)).Secret;
        var real = SupabaseIdentityTests.Claims((await terminal.VerifyMfaAsync(weak.AccessToken, TestIdentity.Totp(secret), default)).AccessToken);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Dictionary<string, object?> With(params (string Name, object? Value)[] changes)
        {
            var claims = real.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
            foreach (var (name, value) in changes) if (value == null) claims.Remove(name); else claims[name] = value;
            return claims;
        }
        var scope = $"v1/tenants/{demo.Identity.TenantId}/stores/{demo.Identity.StoreId}/";
        var authorize = new CloudAuthorizationRequest(demo.Identity.TenantId, demo.Identity.StoreId, demo.Identity.DeviceId);
        Task<(HttpStatusCode, string?)> Authorize(string token) => Call(http, token, HttpMethod.Post, "v1/auth/authorize", authorize);

        // An authenticator that nobody confirmed from the mailbox does not make an administrator, however recent it is.
        Assert.Equal((HttpStatusCode.Forbidden, "email_verification_required"), await Authorize(TestIdentity.Token(With())));
        object[] Mailbox(long sent) => [new { method = "otp", timestamp = sent }, new { method = "totp", timestamp = now }];
        Assert.Equal((HttpStatusCode.Forbidden, "email_verification_required"), await Authorize(TestIdentity.Token(With(("amr", Mailbox(now - 16 * 60))))));
        Assert.Equal(HttpStatusCode.OK, (await Authorize(TestIdentity.Token(With(("amr", Mailbox(now)))))).Item1);
        Assert.Equal(HttpStatusCode.OK, (await Authorize(TestIdentity.Token(With()))).Item1); // Confirmed once, the untouched copy works.
        using var foreign = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var token in new[]
        {
            TestIdentity.Token(With(), alg: "none"), TestIdentity.Token(With(), alg: "HS256"), TestIdentity.Token(With(), foreign),
            TestIdentity.Token(With(("exp", now - 60))), TestIdentity.Token(With(("exp", null))),
            TestIdentity.Token(With(("iss", "https://other.supabase.co/auth/v1"))), TestIdentity.Token(With(("aud", "other"))), TestIdentity.Token(With(("aud", null))),
            TestIdentity.Token(With(("role", "service_role"))), TestIdentity.Token(With(("role", "anon"))), TestIdentity.Token(With(("is_anonymous", true))),
            TestIdentity.Token(With(("sub", null))), TestIdentity.Token(With(("session_id", null))),
            TestIdentity.Token(With(("session_id", Guid.NewGuid().ToString()))), // Signed, but the session does not exist.
            TestStack.Get("SERVICE_JWT"), TestStack.Get("ANON_JWT"), "not-a-token"
        })
            Assert.Equal(HttpStatusCode.Unauthorized, (await Authorize(token)).Item1);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("v1/auth/stores")).StatusCode);

        // Claims that a person or the provider can edit never grant anything.
        var other = demo.Database.Bootstrap("other-owner", "other@example.test");
        var boasting = TestIdentity.Token(With(("app_metadata", new { principal = "other-owner", role = "Admin" }), ("user_metadata", new { tenant = other.TenantId, role = "Admin" })));
        Assert.Equal((HttpStatusCode.Forbidden, "access_denied"), await Call(http, boasting, HttpMethod.Post, "v1/auth/authorize", new CloudAuthorizationRequest(other.TenantId, other.StoreId, Guid.NewGuid())));
        Assert.Equal((HttpStatusCode.Forbidden, "access_denied"), await Call(http, boasting, HttpMethod.Get, $"v1/tenants/{other.TenantId}/stores/{other.StoreId}/users"));

        // Second factor: absent, then too old for a sensitive change but still valid for reading.
        Assert.Equal((HttpStatusCode.Forbidden, "mfa_required"), await Authorize(TestIdentity.Token(With(("aal", "aal1")))));
        var old = TestIdentity.Token(With(("amr", new object[] { new { method = "password", timestamp = now }, new { method = "totp", timestamp = now - 16 * 60 } })));
        Assert.Equal(HttpStatusCode.OK, (await Call(http, old, HttpMethod.Get, scope + "users")).Status); Assert.Equal(HttpStatusCode.OK, (await Call(http, old, HttpMethod.Get, scope + "reviews")).Status);
        var cashier = new CreateUserRequest("cashier@example.test", "Cashier", "Cashier", demo.Password, Guid.NewGuid());
        var device = new RegisterDeviceRequest(Guid.NewGuid(), true, false, false, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        foreach (var (path, body) in new (string, object?)[] { ("users", cashier), ("devices", device), ($"devices/{Guid.NewGuid()}/revoke", null), ("reviews/decisions", new ReviewDecision(Guid.NewGuid(), ReviewActions.Regularize, [Guid.NewGuid()], "Sin código reciente")), ($"users/{Guid.NewGuid()}/reset-mfa", null), ($"users/{Guid.NewGuid()}/reset-password", new ResetPasswordRequest(demo.Password)) })
            Assert.Equal((HttpStatusCode.Forbidden, "reauthentication_required"), await Call(http, old, HttpMethod.Post, scope + path, body));
        Assert.Equal(1, demo.Database.Scalar<long>($"SELECT count(*) FROM cloud_memberships WHERE store_id='{demo.Identity.StoreId}'"));
    }

    [Fact]
    public async Task RotatedSigningKeyIsAcceptedWithoutRestartAndAnUnknownKeyIsAnOutage()
    {
        using var first = ECDsa.Create(ECCurve.NamedCurves.nistP256); using var second = ECDsa.Create(ECCurve.NamedCurves.nistP256); using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var provider = new Provider(first);
        using var demo = new IdentityIntegrationTests.Demo { Provider = provider.Url };
        var issuer = provider.Url + "auth/v1"; var subject = Guid.NewGuid().ToString();
        new CloudDirectory(demo.Database.OpenOwner, issuer).Bootstrap(demo.Identity.TenantId, demo.Identity.StoreId, "owner", subject, demo.Email, "Owner");
        demo.StartAuthority(); await demo.WaitForAuthorityAsync();
        using var http = new HttpClient { BaseAddress = new Uri(demo.AuthorityUrl) };
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string Token(ECDsa key, string kid) => TestIdentity.Token(new
        { iss = issuer, sub = subject, aud = "authenticated", role = "authenticated", exp = now + 600, session_id = Guid.NewGuid(), is_anonymous = false, aal = "aal2", amr = new[] { new { method = "totp", timestamp = now } } }, key, kid);
        Task<(HttpStatusCode Status, string? Code)> Stores(ECDsa key, string kid) => Call(http, Token(key, kid), HttpMethod.Get, "v1/auth/stores");
        Assert.Equal(HttpStatusCode.OK, (await Stores(first, "key-1")).Status);
        provider.Keys = [("key-1", first), ("key-2", second)];
        var status = await Stores(second, "key-2");
        // The first use of a new key may arrive before the download ends. It must read as an outage, never as a rejection.
        for (var i = 0; i < 50 && status.Status != HttpStatusCode.OK; i++)
        { Assert.Equal((HttpStatusCode.ServiceUnavailable, "identity_unavailable"), status); await Task.Delay(100); status = await Stores(second, "key-2"); }
        Assert.Equal(HttpStatusCode.OK, status.Status);
        Assert.Equal(HttpStatusCode.OK, (await Stores(first, "key-1")).Status);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "identity_unavailable"), await Stores(stranger, "key-3"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Stores(stranger, "key-1")).Status);
        provider.Down = true; // Signature keys are cached, but the live session cannot be confirmed.
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "identity_unavailable"), await Stores(second, "key-2"));
    }

    [Fact]
    public async Task OwnerBootstrapRunsOnceAndNeverAdoptsAnExistingAccount()
    {
        using var demo = new IdentityIntegrationTests.Demo(); await demo.BootstrapAsync();
        Assert.NotEqual(0, (await demo.RunCloudAsync("--bootstrap-owner")).Code);
        Assert.Equal(1, demo.Database.Scalar<long>("SELECT count(*) FROM cloud_memberships"));
        using var other = new IdentityIntegrationTests.Demo { Email = demo.Email }; // Another business, the same address.
        var (code, output) = await other.RunCloudAsync("--bootstrap-owner"); Assert.NotEqual(0, code);
        Assert.DoesNotContain(demo.Password, output);
        Assert.Equal(0, other.Database.Scalar<long>("SELECT count(*) FROM cloud_memberships"));
    }

    [Fact]
    public async Task MembersOfThePreviousProviderEnterOnlyAfterProvingTheirMailbox()
    {
        using var demo = new IdentityIntegrationTests.Demo(); await demo.BootstrapAsync();
        var owner = new Membership(demo.Identity.TenantId, demo.Identity.StoreId, Guid.Empty, "", "", "", "Admin", true, false, 1);
        // Unique per run: the account outlives the test in the shared Auth service.
        var email = $"previous-{Guid.NewGuid():N}@example.test"; var historic = "AbC123" + Guid.NewGuid().ToString("N");
        demo.Database.Add(owner, historic, email, "Cajera", "Cashier", mustChange: false);
        demo.Database.Execute($"INSERT INTO cloud_stores VALUES('{owner.TenantId}','{Guid.Empty}')");
        demo.Database.Add(owner with { StoreId = Guid.Empty }, "historic-uid-of-a-shared-address", demo.Email, "Homónimo", "Admin", mustChange: false); // Must not inherit the owner's login.
        var (code, output) = await demo.RunCloudAsync("--link-identities"); Assert.True(code == 0, output);
        Assert.Contains("manual: 1", output); Assert.DoesNotContain(email, output);
        Assert.Equal(1, demo.Database.Scalar<long>($"SELECT count(*) FROM cloud_identities WHERE principal='{historic}'"));
        Assert.Equal(0, demo.Database.Scalar<long>("SELECT count(*) FROM cloud_identities WHERE principal='historic-uid-of-a-shared-address'"));
        Assert.Equal(0, (await demo.RunCloudAsync("--link-identities")).Code); // Repeatable.
        demo.StartAuthority(); using var till = demo.StartTerminal(); await demo.ReadyAsync(till.Http);
        (await till.Http.PostAsJsonAsync("api/auth/recovery", new RecoveryRequest(email))).EnsureSuccessStatusCode();
        const string chosen = "Chosen fictitious password 33!";
        (await till.Http.PostAsJsonAsync("api/auth/recovery/confirm", new RecoverPasswordRequest(email, await TestIdentity.RecoveryCode(email), chosen))).EnsureSuccessStatusCode();
        Assert.Equal("Cashier", (await IdentityIntegrationTests.Login(till.Http, email, chosen)).User.Role);
    }

    // Discovery document, key set and live-session answer of an identity provider.
    private sealed class Provider : IDisposable
    {
        private readonly HttpListener listener = new();
        public string Url { get; }
        public (string Kid, ECDsa Key)[] Keys { get; set; }
        public bool Down { get; set; }
        public Provider(ECDsa key)
        {
            Keys = [("key-1", key)]; Url = $"http://127.0.0.1:{IdentityIntegrationTests.Demo.Port()}/"; listener.Prefixes.Add(Url); listener.Start(); _ = Task.Run(Serve);
        }
        private async Task Serve()
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); } catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                var path = context.Request.Url!.AbsolutePath;
                object body = path.EndsWith("openid-configuration", StringComparison.Ordinal) ? new { issuer = Url + "auth/v1", jwks_uri = Url + "auth/v1/.well-known/jwks.json" }
                    : path.EndsWith("jwks.json", StringComparison.Ordinal) ? new { keys = Keys.Select(k => { var p = k.Key.ExportParameters(false); return new { kty = "EC", crv = "P-256", alg = "ES256", use = "sig", kid = k.Kid, x = System.Buffers.Text.Base64Url.EncodeToString(p.Q.X), y = System.Buffers.Text.Base64Url.EncodeToString(p.Q.Y) }; }) }
                    : new { id = "user" };
                context.Response.StatusCode = Down ? 503 : 200; context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body))); context.Response.Close();
            }
        }
        public void Dispose() => listener.Close();
    }
}
