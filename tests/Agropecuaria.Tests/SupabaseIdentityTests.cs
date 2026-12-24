using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Agropecuaria.Infrastructure;
using Xunit;

namespace Agropecuaria.Tests;

// The terminal adapter and the server's account adapter against the real local Supabase Auth.
[Trait("Category", "Supabase")]
public sealed class SupabaseIdentityTests : IDisposable
{
    private const string Password = "Fictitious account password 123!", Other = "Another fictitious password 456!";
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly SupabaseIdentity terminal;
    private readonly SupabaseAccounts accounts;
    private readonly string principal = "cm2-" + Guid.NewGuid().ToString("N"), email = $"user-{Guid.NewGuid():N}@example.test";
    public SupabaseIdentityTests()
    {
        terminal = Terminal(http);
        accounts = new(new SupabaseClient(http, new Uri(TestStack.Url), TestStack.Get("SECRET_KEY")));
    }
    private static SupabaseIdentity Terminal(HttpClient client, string? url = null) => new(client, new Uri(url ?? TestStack.Url), TestStack.Get("PUBLISHABLE_KEY"));
    private static async Task<string> Rejected(Func<Task> action) => (await Assert.ThrowsAsync<CloudIdentityRejected>(action)).Code;
    private async Task<JsonElement> Admin(HttpMethod method, string path, object? body = null, string key = "SECRET_KEY")
    {
        using var request = new HttpRequestMessage(method, TestStack.Url + "auth/v1/" + path) { Content = body == null ? null : JsonContent.Create(body) };
        request.Headers.Add("apikey", TestStack.Get(key)); request.Headers.Add("X-Supabase-Api-Version", "2024-01-01");
        using var response = await http.SendAsync(request); return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task AccountCreationIsIdempotentAndNeverChangesAnExistingPassword()
    {
        var subjects = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => accounts.EnsureAsync(principal, email, Password, default)));
        Assert.Single(subjects.Distinct());
        Assert.Equal(subjects[0], await accounts.EnsureAsync(principal, email, Other, default));
        await terminal.SignInAsync(email, Password, default);
        Assert.Equal(CloudIdentityRejected.InvalidCredentials, await Rejected(() => terminal.SignInAsync(email, Other, default)));
        await Assert.ThrowsAsync<CloudAccountConflict>(() => accounts.EnsureAsync("cm2-someone-else", email, Password, default));
        using var losing = new HttpClient(new DropResponse()) { Timeout = TimeSpan.FromSeconds(10) };
        var second = $"lost-{Guid.NewGuid():N}@example.test";
        await Assert.ThrowsAsync<CloudUnavailable>(() => new SupabaseAccounts(new(losing, new Uri(TestStack.Url), TestStack.Get("SECRET_KEY"))).EnsureAsync(principal + "2", second, Password, default));
        Assert.Equal(SupabaseAccounts.Subject(principal + "2"), await accounts.EnsureAsync(principal + "2", second, Other, default));
        await terminal.SignInAsync(second, Password, default); // The account of the lost response kept its first password.
    }

    [Fact]
    public async Task WrongPasswordUnknownAndBannedAccountsAreRejectedWithoutRevealingWhichExists()
    {
        var subject = await accounts.EnsureAsync(principal, email, Password, default);
        var wrong = await Rejected(() => terminal.SignInAsync(email, Other, default));
        Assert.Equal(wrong, await Rejected(() => terminal.SignInAsync("nobody-" + email, Password, default)));
        Assert.Equal(wrong, await Rejected(() => terminal.SignInAsync("not an email", Password, default)));
        var tokens = await terminal.SignInAsync(email, Password, default);
        await Admin(HttpMethod.Put, "admin/users/" + subject, new { ban_duration = "1h" });
        Assert.False((await accounts.SessionAsync(tokens.AccessToken, default)).Active);
        Assert.Equal(CloudIdentityRejected.Revoked, await Rejected(() => terminal.RefreshAsync(tokens.RefreshToken, default)));
        Assert.Equal(CloudIdentityRejected.Revoked, await Rejected(() => terminal.SignInAsync(email, Password, default)));
        await Assert.ThrowsAsync<CloudAccountConflict>(() => accounts.EnsureAsync(principal, email, Password, default)); // Not silently reused.
    }

    [Fact]
    public async Task PublicRegistrationIsClosedAndTheTerminalKeyHasNoAdministrativePower()
    {
        Assert.Equal("signup_disabled", (await Admin(HttpMethod.Post, "signup", new { email, password = Password }, "PUBLISHABLE_KEY")).GetProperty("code").GetString());
        Assert.NotEqual(JsonValueKind.Undefined, (await Admin(HttpMethod.Post, "signup", new { }, "PUBLISHABLE_KEY")).GetProperty("code").ValueKind);
        Assert.Equal("not_admin", (await Admin(HttpMethod.Get, "admin/users", null, "PUBLISHABLE_KEY")).GetProperty("code").GetString());
        Assert.Equal("not_admin", (await Admin(HttpMethod.Post, "admin/users", new { email, password = Password }, "PUBLISHABLE_KEY")).GetProperty("code").GetString());
    }

    [Fact]
    public async Task ConcurrentAndLostRenewalsKeepOneSessionButASpentAncestorIsRejected()
    {
        await accounts.EnsureAsync(principal, email, Password, default);
        var first = await terminal.SignInAsync(email, Password, default);
        var parallel = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => terminal.RefreshAsync(first.RefreshToken, default)));
        Assert.Single(parallel.Select(t => t.RefreshToken).Distinct()); Assert.NotEqual(first.RefreshToken, parallel[0].RefreshToken);
        using var losing = new HttpClient(new DropResponse());
        await Assert.ThrowsAsync<CloudUnavailable>(() => Terminal(losing).RefreshAsync(parallel[0].RefreshToken, default)); // Rotated, answer lost.
        var recovered = await terminal.RefreshAsync(parallel[0].RefreshToken, default);
        Assert.True((await accounts.SessionAsync(recovered.AccessToken, default)).Active);
        await Task.Delay(TimeSpan.FromSeconds(11)); // Past the documented reuse interval.
        Assert.Equal(CloudIdentityRejected.Expired, await Rejected(() => terminal.RefreshAsync(first.RefreshToken, default)));
        Assert.Equal(CloudIdentityRejected.Expired, await Rejected(() => terminal.RefreshAsync("AMf-old-firebase-refresh-token", default)));
    }

    [Fact]
    public async Task RecoveryUsesOneShortCodeAndClosesTheOtherSessions()
    {
        await accounts.EnsureAsync(principal, email, Password, default);
        var before = await terminal.SignInAsync(email, Password, default);
        await terminal.RequestRecoveryAsync("nobody-" + email, default); // Same answer for an unknown address.
        await terminal.RequestRecoveryAsync(email, default);
        var code = await TestIdentity.RecoveryCode(email);
        // Only an address with an account reaches the limit of messages. The terminal must not tell the difference.
        Assert.Equal("over_email_send_rate_limit", (await Admin(HttpMethod.Post, "recover", new { email }, "PUBLISHABLE_KEY")).GetProperty("code").GetString());
        await terminal.RequestRecoveryAsync(email, default); await terminal.RequestRecoveryAsync("nobody-" + email, default);
        var wrong = code == "12345678" ? "87654321" : "12345678";
        Assert.Equal(CloudIdentityRejected.WrongRecoveryCode, await Rejected(() => terminal.RecoverAsync(new(email, wrong, Other), default)));
        Assert.Equal(CloudIdentityRejected.WrongRecoveryCode, await Rejected(() => terminal.RecoverAsync(new("nobody-" + email, code, Other), default)));
        await Assert.ThrowsAsync<RuleViolation>(() => terminal.RecoverAsync(new(email, code, "short"), default)); // Checked before spending the code.
        using var deaf = new HttpClient(new NoLogout()); // The password changes even if closing the temporary session fails.
        await Terminal(deaf).RecoverAsync(new(email, code, Other), default);
        Assert.False((await accounts.SessionAsync(before.AccessToken, default)).Active);
        Assert.Equal(CloudIdentityRejected.InvalidCredentials, await Rejected(() => terminal.SignInAsync(email, Password, default)));
        await terminal.SignInAsync(email, Other, default);
        Assert.Equal(CloudIdentityRejected.WrongRecoveryCode, await Rejected(() => terminal.RecoverAsync(new(email, code, Password), default)));
    }

    [Fact]
    public async Task SecondFactorIsRequiredForRecoveryAndPasswordChangeUntilAnAdministratorRemovesIt()
    {
        var subject = await accounts.EnsureAsync(principal, email, Password, default);
        var session = await terminal.SignInAsync(email, Password, default); Assert.False(session.HasMfa);
        Assert.Equal(StepUpRequired.Enroll, (await Assert.ThrowsAsync<StepUpRequired>(() => terminal.VerifyMfaAsync(session.AccessToken, "123456", default))).Code);
        await terminal.EnrollMfaAsync(session.AccessToken, default); // Abandoned: only the last secret counts.
        var secret = (await terminal.EnrollMfaAsync(session.AccessToken, default)).Secret;
        Assert.Equal(StepUpRequired.WrongCode, (await Assert.ThrowsAsync<StepUpRequired>(() => terminal.VerifyMfaAsync(session.AccessToken, "abc", default))).Code);
        var stale = TestIdentity.Totp(secret, DateTimeOffset.UtcNow.AddMinutes(-10));
        Assert.Equal(StepUpRequired.WrongCode, (await Assert.ThrowsAsync<StepUpRequired>(() => terminal.VerifyMfaAsync(session.AccessToken, stale, default))).Code);
        var strong = await terminal.VerifyMfaAsync(session.AccessToken, TestIdentity.Totp(secret), default);
        Assert.Equal("aal2", Claims(strong.AccessToken).GetProperty("aal").GetString());

        var weak = await terminal.SignInAsync(email, Password, default); Assert.True(weak.HasMfa);
        Assert.Equal("aal1", Claims(weak.AccessToken).GetProperty("aal").GetString());
        await Assert.ThrowsAsync<StepUpRequired>(() => accounts.ChangePasswordAsync(weak.AccessToken, Password, Other, default));
        await Assert.ThrowsAsync<RuleViolation>(() => accounts.ChangePasswordAsync(strong.AccessToken, Other, "Third fictitious password 789!", default));
        await terminal.RequestRecoveryAsync(email, default);
        var code = await TestIdentity.RecoveryCode(email);
        await Assert.ThrowsAsync<StepUpRequired>(() => terminal.RecoverAsync(new(email, code, Other), default));
        await terminal.SignInAsync(email, Password, default); // The mailbox alone did not change anything.

        await accounts.ResetPasswordAsync(subject, Other, default);
        Assert.False((await accounts.SessionAsync(strong.AccessToken, default)).Active);
        await accounts.RemoveFactorsAsync(subject, default); await accounts.RemoveFactorsAsync(subject, default);
        Assert.False((await terminal.SignInAsync(email, Other, default)).HasMfa);
        // The provider reads 72 bytes: the same limit that CloudPassword announces.
        await accounts.ResetPasswordAsync(subject, new string('ñ', 36), default); await terminal.SignInAsync(email, new string('ñ', 36), default);
        await Assert.ThrowsAsync<CloudUnavailable>(() => accounts.ResetPasswordAsync(subject, new string('ñ', 37), default));
    }

    [Theory]
    [InlineData(500, "{}")]
    [InlineData(429, "{\"code\":\"over_request_rate_limit\"}")]
    [InlineData(403, "<html>Portal cautivo</html>")]
    [InlineData(401, "{\"message\":\"Invalid API key\"}")]
    [InlineData(200, "<html>Portal cautivo</html>")]
    [InlineData(200, "<html>Portal con charset inexistente</html>")]
    [InlineData(200, "{}")]
    public async Task UnrecognizedAnswersAreOutagesAndNeverRevocations(int status, string body)
    {
        using var client = new HttpClient(new Answer((HttpStatusCode)status, body));
        var error = await Assert.ThrowsAsync<CloudUnavailable>(() => Terminal(client).RefreshAsync("token", default));
        Assert.Equal(CloudUnavailable.Identity, error.Code);
        if (body == "{}" && status == 200) return;
        // A page with status 200 must never read as "password changed" or "account created".
        var server = new SupabaseAccounts(new(client, new Uri(TestStack.Url), "sb_secret_x"));
        await Assert.ThrowsAsync<CloudUnavailable>(() => server.ResetPasswordAsync("subject", Password, default));
        await Assert.ThrowsAsync<CloudUnavailable>(() => server.ChangePasswordAsync("token", Password, Other, default));
        await Assert.ThrowsAsync<CloudUnavailable>(() => server.EnsureAsync(principal, email, Password, default));
        await Assert.ThrowsAsync<CloudUnavailable>(() => new SupabaseAccounts(new(client, new Uri(TestStack.Url), "sb_secret_x")).SessionAsync("token", default));
    }

    [Fact]
    public async Task MissingInternetIsToldApartFromAnUnavailableProvider()
    {
        Assert.Equal(CloudUnavailable.NoInternet, (await Assert.ThrowsAsync<CloudUnavailable>(() => Terminal(http, "http://project.invalid/").RefreshAsync("x", default))).Code);
        Assert.Equal(CloudUnavailable.Identity, (await Assert.ThrowsAsync<CloudUnavailable>(() => Terminal(http, "http://127.0.0.1:1/").RefreshAsync("x", default))).Code);
        using var slow = new HttpClient(new Answer(HttpStatusCode.OK, "{}", TimeSpan.FromSeconds(30))) { Timeout = TimeSpan.FromMilliseconds(200) };
        Assert.Equal(CloudUnavailable.Identity, (await Assert.ThrowsAsync<CloudUnavailable>(() => Terminal(slow).RefreshAsync("x", default))).Code);
    }

    internal static JsonElement Claims(string token) => JsonDocument.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(token.Split('.')[1])).RootElement;
    public void Dispose() => http.Dispose();

    private sealed class DropResponse() : DelegatingHandler(new HttpClientHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.Method == HttpMethod.Get) return response;
            response.Dispose(); throw new HttpRequestException("Response lost after the server processed it");
        }
    }
    private sealed class NoLogout() : DelegatingHandler(new HttpClientHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            request.RequestUri!.AbsolutePath.EndsWith("/logout", StringComparison.Ordinal) ? throw new HttpRequestException("Unreachable") : base.SendAsync(request, ct);
    }
    private sealed class Answer(HttpStatusCode status, string body, TimeSpan delay = default) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(delay, ct);
            var content = new StringContent(body, Encoding.UTF8, body[0] == '<' ? "text/html" : "application/json");
            if (body.Contains("charset")) content.Headers.ContentType!.CharSet = "unknown";
            return new(status) { Content = content };
        }
    }
}
