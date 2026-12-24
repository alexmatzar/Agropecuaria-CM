using System.Net.Http.Headers;
using Agropecuaria.Application;
using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Domain;
using Agropecuaria.Infrastructure;
using Xunit;

namespace Agropecuaria.Tests;

[Trait("Category", "Supabase")]
public sealed class SupabaseStorageTests : IDisposable
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly SupabaseImageObjects objects;
    private readonly string key = $"images/v1/test-{Guid.NewGuid():N}/a.webp";
    private readonly byte[] image = ImageCodec.Compress(ProductImageTests.Sample(), "image/png");
    public SupabaseStorageTests() => objects = new(new SupabaseClient(http, new Uri(TestStack.Url), TestStack.Get("SECRET_KEY")));

    [Fact]
    public async Task SimultaneousUploadsStoreOneObjectAndNeverOverwriteIt()
    {
        Assert.Null(await objects.ReadAsync(key, default));
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => objects.CreateAsync(key, image, default)));
        await objects.CreateAsync(key, image, default); // Retry after a lost response.
        await Assert.ThrowsAsync<OperationConflict>(() => objects.CreateAsync(key, [1, 2], default));
        Assert.Equal(image, await objects.ReadAsync(key, default));
    }

    [Fact]
    public async Task DeniedOrFailedReadsAreNeverReportedAsMissing()
    {
        await objects.CreateAsync(key, image, default);
        var denied = new SupabaseImageObjects(new(http, new Uri(TestStack.Url), "sb_secret_not_a_real_key"));
        await Assert.ThrowsAsync<CloudUnavailable>(() => denied.ReadAsync(key, default));
        var unreachable = new SupabaseImageObjects(new(http, new Uri("http://127.0.0.1:1/"), TestStack.Get("SECRET_KEY")));
        await Assert.ThrowsAsync<CloudUnavailable>(() => unreachable.ReadAsync(key, default));
        await Assert.ThrowsAsync<CloudUnavailable>(() => unreachable.CreateAsync(key, image, default));
    }

    [Theory]
    [InlineData("object/public/product-images/", null)]
    [InlineData("object/authenticated/product-images/", "PUBLISHABLE_KEY")]
    [InlineData("object/product-images/", "PUBLISHABLE_KEY")]
    public async Task ObjectsAreNotReadableWithoutTheServerKey(string route, string? credential)
    {
        await objects.CreateAsync(key, image, default);
        using var request = new HttpRequestMessage(HttpMethod.Get, TestStack.Url + "storage/v1/" + route + key);
        if (credential != null) request.Headers.Add("apikey", TestStack.Get(credential));
        using var response = await http.SendAsync(request);
        Assert.False(response.IsSuccessStatusCode);
        Assert.NotEqual(image, await response.Content.ReadAsByteArrayAsync());
    }

    // The bucket is a second barrier behind ImageCodec: it applies to the server key as well.
    [Theory]
    [InlineData("image/webp", ProductImages.MaxBytes + 1)]
    [InlineData("image/png", 100)]
    [InlineData("text/html", 100)]
    public async Task BucketRejectsOversizedAndForeignContent(string type, int size)
    {
        using var content = new ByteArrayContent(new byte[size]); content.Headers.ContentType = new MediaTypeHeaderValue(type);
        using var request = new HttpRequestMessage(HttpMethod.Post, TestStack.Url + "storage/v1/object/product-images/" + key) { Content = content };
        request.Headers.Add("apikey", TestStack.Get("SECRET_KEY"));
        using var response = await http.SendAsync(request);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Null(await objects.ReadAsync(key, default));
    }
    public void Dispose() => http.Dispose();
}
