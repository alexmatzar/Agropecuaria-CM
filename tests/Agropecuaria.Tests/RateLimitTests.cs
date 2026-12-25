using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;
using Xunit;
using static Agropecuaria.Tests.IdentityIntegrationTests;

namespace Agropecuaria.Tests;

// Group D, against a real Cloud.Api process. The limits are lowered by configuration so that a test can reach them.
[Trait("Category", "Supabase")]
public sealed class RateLimitTests
{
    private static async Task<(HttpStatusCode Status, string? Code, int? Wait)> Ask(HttpClient http, string path, string? forwarded = null, string? secret = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (forwarded != null) request.Headers.Add("X-Forwarded-For", forwarded);
        if (secret != null) request.Headers.Authorization = new AuthenticationHeaderValue("Device", secret);
        using var response = await http.SendAsync(request);
        var code = response.IsSuccessStatusCode ? null : (await response.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("code", out var value) ? value.GetString() : null;
        return (response.StatusCode, code, (int?)response.Headers.RetryAfter?.Delta?.TotalSeconds);
    }
    private static (string Path, string Secret) Device(Demo demo, Membership owner)
    {
        var id = Guid.NewGuid(); var secret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var device = new CloudReplication(demo.Database.Open).Register(owner, new(id, false, false, false, secret));
        return ($"v1/tenants/{owner.TenantId}/stores/{owner.StoreId}/devices/{id}/replication/changes?after=0&limit=10", device.Secret);
    }

    [Fact]
    public async Task ADeviceThatExceedsItsLimitWaitsAloneAndThenContinues()
    {
        using var demo = new Demo(); demo.CloudSettings["Cloud__Limits__SyncBurst"] = "8"; demo.CloudSettings["Cloud__Limits__SyncPerSecond"] = "4";
        var one = demo.Database.Bootstrap("one", "one@example.test"); var two = demo.Database.Bootstrap("two", "two@example.test");
        var noisy = Device(demo, one); var sibling = Device(demo, one); var foreign = Device(demo, two);
        demo.StartAuthority(); await demo.WaitForAuthorityAsync(); using var http = new HttpClient { BaseAddress = new Uri(demo.AuthorityUrl) };
        var answers = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => Ask(http, noisy.Path, secret: noisy.Secret)));
        Assert.InRange(answers.Count(a => a.Status == HttpStatusCode.OK), 8, 16);
        var refused = answers.Where(a => a.Status != HttpStatusCode.OK).ToList();
        Assert.NotEmpty(refused); Assert.All(refused, a => Assert.Equal((HttpStatusCode.TooManyRequests, SyncCodes.RateLimited), (a.Status, a.Code))); Assert.All(refused, a => Assert.InRange(a.Wait!.Value, 1, 5));
        // Neither another terminal of the store nor another business pays for it.
        Assert.Equal(HttpStatusCode.OK, (await Ask(http, sibling.Path, secret: sibling.Secret)).Status); Assert.Equal(HttpStatusCode.OK, (await Ask(http, foreign.Path, secret: foreign.Secret)).Status);
        await Task.Delay(TimeSpan.FromSeconds(refused[0].Wait!.Value + 1)); Assert.Equal(HttpStatusCode.OK, (await Ask(http, noisy.Path, secret: noisy.Secret)).Status);
        Assert.Contains("Límite aplicado", demo.AllLogs()); Assert.DoesNotContain(noisy.Secret, demo.AllLogs());
    }

    [Fact]
    public async Task LegitimateSimultaneousRequestsWaitTheirTurnAndOneBusinessCannotTakeEveryPlace()
    {
        using var demo = new Demo(); foreach (var (name, value) in new[] { ("ConcurrentPerBusiness", "2"), ("WaitingPerBusiness", "60") }) demo.CloudSettings["Cloud__Limits__" + name] = value;
        using var shop = new Shop("busy", demo.Database); shop.Product(); var envelope = shop.Store.ReadPending(1)[0];
        var foreign = Device(demo, demo.Database.Bootstrap("two", "two@example.test"));
        demo.StartAuthority(); await demo.WaitForAuthorityAsync(); using var http = new HttpClient { BaseAddress = new Uri(demo.AuthorityUrl) };
        async Task<HttpStatusCode> Deliver()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"v1/tenants/{shop.Identity.TenantId}/stores/{shop.Identity.StoreId}/devices/{shop.Identity.DeviceId}/replication/events") { Content = JsonContent.Create(envelope) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Device", shop.Store.Credential()!.Secret);
            using var response = await http.SendAsync(request); return response.StatusCode;
        }
        // The store of the first business is busy, so its two places stay taken while the second business works.
        using var holder = demo.Database.OpenOwner(); using var transaction = holder.BeginTransaction();
        using (var hold = new Npgsql.NpgsqlCommand($"SELECT 1 FROM cloud_replication WHERE store_id='{shop.Identity.StoreId}' FOR UPDATE", holder, transaction)) hold.ExecuteNonQuery();
        var burst = Enumerable.Range(0, 50).Select(_ => Deliver()).ToList();
        Assert.Equal(HttpStatusCode.OK, (await Ask(http, foreign.Path, secret: foreign.Secret).WaitAsync(TimeSpan.FromSeconds(10))).Status);
        Assert.DoesNotContain(burst, b => b.IsCompleted); transaction.Commit();
        Assert.All(await Task.WhenAll(burst), status => Assert.Equal(HttpStatusCode.OK, status)); // Everybody waited a turn and nobody was refused.
        Assert.Equal(1, demo.Database.Scalar<long>("SELECT count(*) FROM cloud_events"));
    }

    [Fact]
    public async Task AddressLimitComesBeforeAuthenticationAndAForgedHeaderDoesNotAvoidIt()
    {
        using var demo = new Demo(); demo.CloudSettings["Cloud__Limits__AddressBurst"] = "12"; demo.CloudSettings["Cloud__Limits__AddressPerSecond"] = "1";
        demo.StartAuthority(); await demo.WaitForAuthorityAsync();
        using (var http = new HttpClient { BaseAddress = new Uri(demo.AuthorityUrl) })
        {
            var answers = new List<HttpStatusCode>(); for (var i = 0; i < 20; i++) answers.Add((await Ask(http, "health", $"203.0.113.{i}")).Status);
            Assert.Contains(HttpStatusCode.TooManyRequests, answers);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-token"); // Refused before anybody checks the token.
            Assert.Equal((HttpStatusCode.TooManyRequests, SyncCodes.RateLimited), await Ask(http, "v1/auth/stores") is var (status, code, _) ? (status, code) : default);
        }
        // With the proxy named by the operator, each real client has its own count.
        demo.StopAuthority(); demo.CloudSettings["Cloud__TrustedProxies"] = "127.0.0.1"; demo.StartAuthority(); await demo.WaitForAuthorityAsync();
        using var behind = new HttpClient { BaseAddress = new Uri(demo.AuthorityUrl) };
        for (var i = 0; i < 20; i++) Assert.Equal(HttpStatusCode.OK, (await Ask(behind, "health", $"203.0.113.{i}")).Status);
    }

    [Fact]
    public async Task ATerminalUnderLimitsLosesNothingKeepsItsSessionAndDrainsItsQueue()
    {
        using var demo = new Demo(); await demo.BootstrapAsync();
        demo.StartAuthority(); var (till, product, shift) = await NetworkFaultTests.OpenTill(demo); using var _ = till;
        demo.StopAuthority();
        for (var i = 0; i < 40; i++) (await till.Http.PostAsJsonAsync("api/sales", new CreateSaleRequest(Guid.NewGuid(), [new(product, "Piece", 1)], shift, new(100)))).EnsureSuccessStatusCode();
        foreach (var (name, value) in new[] { ("SyncBurst", "10"), ("SyncPerSecond", "5"), ("SessionsPerMinute", "2") }) demo.CloudSettings["Cloud__Limits__" + name] = value;
        demo.StartAuthority();
        await Eventually(async () => (await till.Http.GetFromJsonAsync<SyncStatus>("api/sync/status")) is { State: "Offline", ErrorCode: SyncCodes.RateLimited });
        // Selling continues while the center asks for time, and a refused validation does not close the session.
        (await till.Http.PostAsJsonAsync("api/sales", new CreateSaleRequest(Guid.NewGuid(), [new(product, "Piece", 1)], shift, new(100)))).EnsureSuccessStatusCode();
        (HttpStatusCode, string?) last = default; for (var i = 0; i < 4; i++) last = await PostCode(till.Http, "api/auth/revalidate");
        Assert.Equal((HttpStatusCode.ServiceUnavailable, SyncCodes.RateLimited), last);
        (await till.Http.GetAsync("api/auth/me")).EnsureSuccessStatusCode();
        await CloudIntegrationTests.AutomaticallySynchronized(till.Http);
        Assert.Equal((41L, 959L), (demo.Database.Scalar<long>("SELECT count(*) FROM cloud_sales"), demo.Database.Scalar<long>("SELECT stock_base FROM cloud_products")));
        Assert.Equal(0, demo.Database.Scalar<long>("SELECT count(*) FROM cloud_reviews"));
    }
    private static async Task<(HttpStatusCode, string?)> PostCode(HttpClient http, string path)
    {
        using var response = await http.PostAsync(path, null);
        return (response.StatusCode, response.IsSuccessStatusCode ? null : (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }
}
