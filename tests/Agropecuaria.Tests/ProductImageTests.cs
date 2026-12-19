using System.Net;
using System.Net.Http.Headers;
using Google.Cloud.Storage.V1;
using StorageObject = Google.Apis.Storage.v1.Data.Object;
using System.Security.Cryptography;
using Agropecuaria.Application;
using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;
using Agropecuaria.Infrastructure;
using SkiaSharp;
using Xunit;

namespace Agropecuaria.Tests;

public sealed class ProductImageTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "agro-images-" + Guid.NewGuid().ToString("N"));
    private readonly InstallationIdentity identity = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "GTQ");
    private readonly Guid first = Guid.NewGuid(), second = Guid.NewGuid();

    internal static byte[] Sample(SKEncodedImageFormat format = SKEncodedImageFormat.Png, int width = 100, int height = 50, bool noise = false)
    {
        using var pixels = new SKBitmap(width, height);
        if (noise) new Random(42).NextBytes(pixels.GetPixelSpan());
        else pixels.Erase(new SKColor(12, 95, 73, 180));
        using var image = SKImage.FromBitmap(pixels);
        using var encoded = image.Encode(format, 92);
        return encoded.ToArray();
    }

    internal static ByteArrayContent Body(byte[] bytes, string mime = "image/png")
    {
        var body = new ByteArrayContent(bytes);
        body.Headers.ContentType = new MediaTypeHeaderValue(mime);
        return body;
    }

    [Theory]
    [InlineData(SKEncodedImageFormat.Jpeg, "image/jpeg")]
    [InlineData(SKEncodedImageFormat.Png, "image/png")]
    [InlineData(SKEncodedImageFormat.Webp, "image/webp")]
    public void NormalizePreservesAspectWithoutUpscalingOrKeepingTrailingMetadata(SKEncodedImageFormat format, string mime)
    {
        var input = Sample(format);
        var compressed = ImageCodec.Compress(input, mime);
        ImageCodec.Verify(ImageCodec.Hash(compressed), compressed);
        using var output = SKBitmap.Decode(compressed);
        Assert.Equal(100, output.Width);
        Assert.Equal(50, output.Height);
        Assert.Equal(compressed, ImageCodec.Compress(input, mime));
        if (format == SKEncodedImageFormat.Png)
            Assert.Equal(compressed, ImageCodec.Compress([.. input, .. "location data"u8], mime));
    }

    [Fact]
    public void DenseImageHonorsBothLimits()
    {
        var input = Sample(SKEncodedImageFormat.Png, 1400, 700, true);
        var output = ImageCodec.Compress(input, "image/png");
        Assert.InRange(output.Length, 1, ProductImages.MaxBytes);
        Assert.True(output.Length < input.Length / 4);
        ImageCodec.Verify(ImageCodec.Hash(output), output);
        using var result = SKBitmap.Decode(output);
        Assert.InRange(result.Width, 1, ProductImages.Edge);
        Assert.Equal(result.Width, 2 * result.Height);
    }

    [Fact]
    public void RejectInvalidBytesSpoofingDimensionsOversizeAndCorruption()
    {
        var input = Sample();
        Assert.Throws<RuleViolation>(() => ImageCodec.Compress(input, "image/jpeg"));
        Assert.Throws<RuleViolation>(() => ImageCodec.Compress(input[..20], "image/png"));
        Assert.Throws<RuleViolation>(() => ImageCodec.Compress(Sample(width: 8193, height: 1), "image/png"));
        Assert.Throws<RuleViolation>(() => ImageCodec.Compress(new byte[ProductImages.MaxInput + 1], "image/png"));
        Assert.Throws<RuleViolation>(() => ImageCodec.Compress("<svg onload='alert()'/>"u8.ToArray(), "image/svg+xml"));
        Assert.Throws<RuleViolation>(() => ImageCodec.Verify(ImageCodec.Hash(input), input));
        var webp = ImageCodec.Compress(input, "image/png");
        Assert.Throws<RuleViolation>(() => ImageCodec.Verify(new string('0', 64), webp));
        var altered = webp.Concat(input).ToArray();
        Assert.Throws<RuleViolation>(() => ImageCodec.Verify(ImageCodec.Hash(altered), altered));
    }

    [Fact]
    public void EncryptedDedupSurvivesReopenAndRecoveryWithMissingAck()
    {
        var keyFile = Path.Combine(root, "keyring.json");
        var recovery = Path.Combine(root, "recovery.key");
        var archive = Path.Combine(root, "backup");
        var db = Path.Combine(root, "db");
        var key = KeyVault.Create(keyFile, recovery, "Long enough test-only master passphrase");
        var store = new SqlitePosStore(db, identity, key);
        store.Initialize();
        store.EnrollDevice(new(identity.DeviceId, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), true, 0));
        var admin = CashFixture.Login(store, identity, Guid.NewGuid(), "Admin");
        foreach (var id in new[] { first, second })
            store.CreateProduct(new(Guid.NewGuid(), id, "Producto", "Count", "Piece", 10, [new("Piece", 100)]));
        var data = ImageCodec.Compress(Sample(), "image/png");
        var op = Guid.NewGuid();
        var change = store.ChangeImage(first, op, data, admin);
        Assert.Equal(change, store.ChangeImage(first, op, data, admin));
        Assert.Throws<OperationConflict>(() => store.ChangeImage(first, op, null, admin));
        store.ChangeImage(second, Guid.NewGuid(), data, admin);
        Assert.Equal(1, store.ImageStatus("Pending").PendingUploads);
        Assert.Null(store.NextImage());
        Assert.Equal(4, store.PendingCount());
        Assert.DoesNotContain(Convert.ToBase64String(data), store.ReadPending(10).Last().Payload);
        store = new SqlitePosStore(db, identity, key);
        store.Initialize();
        Assert.Equal(data, store.ProductImage(first, admin));
        var cashier = CashFixture.Login(store, identity, Guid.NewGuid());
        Assert.Throws<AccessDenied>(() => store.ChangeImage(first, Guid.NewGuid(), null, cashier));
        Assert.Equal(data, store.ProductImage(first, cashier));
        var items = store.ReadPending(10);
        var manifest = BackupArchive.Create(db, keyFile, key, archive, identity);
        var other = identity with { DeviceId = Guid.NewGuid() };
        var restored = new SqlitePosStore(Path.Combine(root, "target"), other, RandomNumberGenerator.GetBytes(32));
        restored.Initialize();
        restored.StageRestore(archive, recovery);
        var request = restored.PrepareEnrollment(true, true, manifest.Id);
        restored.EnrollDevice(new(other.DeviceId, request.Secret, true, 4, manifest.Id));
        restored.ApplyPage(new(0, 4, 4, items.Select(e => new CloudChange(e.Sequence, e)).ToList()));
        var newAdmin = CashFixture.Login(restored, other, admin.Id, "Admin");
        Assert.Equal(data, restored.ProductImage(second, newAdmin));
        var next = restored.NextImage()!.Value;
        Assert.Equal(data, next.Bytes);
        restored.ConfirmImage(next.Hash, null);
        Assert.Null(restored.NextImage());
        restored.ChangeImage(first, Guid.NewGuid(), null, newAdmin);
        Assert.Null(restored.ProductImage(first, newAdmin));
        Assert.Equal(data, restored.ProductImage(second, newAdmin));
        restored.ChangeImage(second, Guid.NewGuid(), null, newAdmin);
        restored.ConfirmImage(next.Hash, data);
        Assert.Null(restored.ProductImage(second, newAdmin));
        Assert.Equal(0, restored.ImageStatus("UpToDate").PendingUploads);
    }

    [Fact]
    public async Task ParallelStorageRetriesNeverOverwriteAnObject()
    {
        var storage = new DevelopmentImageObjects(root);
        var image = ImageCodec.Compress(Sample(), "image/png");
        const string name = "images/v1/shop/key.webp";
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => storage.CreateAsync(name, image, default)));
        Assert.Equal(image, await storage.ReadAsync(name, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => storage.CreateAsync(name, [1, 2], default));
        Assert.Single(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task LostUploadResponseUsesHeadOnRetryWithoutSendingBytesAgain()
    {
        var store = new SqlitePosStore(Path.Combine(root, "db"), identity, RandomNumberGenerator.GetBytes(32));
        store.Initialize();
        store.EnrollDevice(new(identity.DeviceId, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), true, 0));
        var image = ImageCodec.Compress(Sample(), "image/png");
        var hash = ImageCodec.Hash(image);
        using var handler = new LostReceipt(hash);
        using var client = new HttpClient(handler);
        var transport = new CloudSyncTransport(client, new Uri("https://example.test"), identity, store);
        await Assert.ThrowsAsync<CloudUnavailable>(() => transport.UploadAsync(hash, image, default));
        await transport.UploadAsync(hash, image, default);
        Assert.Equal(1, handler.Writes);
    }

    private sealed class LostReceipt(string hash) : HttpMessageHandler
    {
        public int Writes { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("Device", request.Headers.Authorization?.Scheme);
            Assert.EndsWith("/images/" + hash, request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Put)
            {
                Writes++;
                throw new HttpRequestException("Lost response");
            }
            Assert.Equal(HttpMethod.Head, request.Method);
            var response = new HttpResponseMessage(Writes == 0 ? HttpStatusCode.NotFound : HttpStatusCode.OK);
            if (Writes != 0) response.Headers.ETag = new EntityTagHeaderValue($"\"{hash}\"");
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task GoogleAdapterUsesCreateOnlyAndChecksConflictingContent()
    {
        var client = new FakeStorage();
        var objects = new GoogleImageObjects(client, "test-only");
        var image = ImageCodec.Compress(Sample(), "image/png");
        const string name = "images/v1/key.webp";
        Assert.Null(await objects.ReadAsync(name, default));
        await objects.CreateAsync(name, image, default);
        await objects.CreateAsync(name, image, default);
        Assert.Equal(image, await objects.ReadAsync(name, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => objects.CreateAsync(name, [1], default));
    }

    private sealed class FakeStorage : StorageClient
    {
        private byte[]? saved;
        public override async Task<StorageObject> UploadObjectAsync(string bucket, string objectName, string contentType,
            Stream source, UploadObjectOptions? options, CancellationToken cancellationToken,
            IProgress<Google.Apis.Upload.IUploadProgress>? progress)
        {
            Assert.Equal(0, options!.IfGenerationMatch);
            Assert.Equal("image/webp", contentType);
            if (saved != null) throw new Google.GoogleApiException("test", "exists") { HttpStatusCode = HttpStatusCode.PreconditionFailed };
            using var buffer = new MemoryStream();
            await source.CopyToAsync(buffer, cancellationToken);
            saved = buffer.ToArray();
            return new StorageObject();
        }

        public override async Task<StorageObject> DownloadObjectAsync(string bucket, string objectName, Stream destination,
            DownloadObjectOptions? options, CancellationToken cancellationToken,
            IProgress<Google.Apis.Download.IDownloadProgress>? progress)
        {
            if (saved == null) throw new Google.GoogleApiException("test", "not found") { HttpStatusCode = HttpStatusCode.NotFound };
            await destination.WriteAsync(saved, cancellationToken);
            return new StorageObject();
        }
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
