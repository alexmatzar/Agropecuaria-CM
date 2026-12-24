using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Agropecuaria.Application;
using Agropecuaria.Cloud.Infrastructure;
using Agropecuaria.Contracts;
using Agropecuaria.Infrastructure;
using Xunit;

namespace Agropecuaria.Tests;

[Trait("Category", "Supabase")]
public sealed class CloudIntegrationTests
{
    [Fact]
    public async Task OfflinePhotosShareOneObjectAndReachAnotherEncryptedTerminal()
    {
        using var demo = new IdentityIntegrationTests.Demo();
        await demo.BootstrapAsync();
        demo.StartAuthority();
        await demo.WaitForAuthorityAsync();
        using var source = demo.StartTerminal(commercial: true);
        var http = source.Http;
        await demo.ReadyAsync(http);
        await demo.LoginOwnerAsync(http);
        (await http.PostAsJsonAsync("api/admin/sync/enroll", new EnrollSyncRequest(true, false))).EnsureSuccessStatusCode();
        demo.StopAuthority();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var bytes = ProductImageTests.Sample();
        foreach (var id in ids)
        {
            var product = new CreateProductRequest(Guid.NewGuid(), id, "Producto", "Count", "Piece", 5, [new("Piece", 100)]);
            (await http.PostAsJsonAsync("api/products", product)).EnsureSuccessStatusCode();
            using var photo = ProductImageTests.Body(bytes);
            (await http.PutAsync($"api/admin/products/{id}/image?operationId={Guid.NewGuid()}", photo)).EnsureSuccessStatusCode();
        }
        Assert.Equal(1, (await http.GetFromJsonAsync<ImageTransferStatus>("api/admin/images/status"))!.PendingUploads);
        var original = await http.GetByteArrayAsync($"api/products/{ids[0]}/image");
        var shift = new OpenShiftRequest(Guid.NewGuid(), 0);
        (await http.PostAsJsonAsync("api/cash/open", shift)).EnsureSuccessStatusCode();
        var sale = new CreateSaleRequest(Guid.NewGuid(), [new(ids[0], "Piece", 1)], shift.OperationId, new(100));
        (await http.PostAsJsonAsync("api/sales", sale)).EnsureSuccessStatusCode();
        demo.StartAuthority();
        await AutomaticallySynchronized(http);
        await ImagesReady(http);
        Assert.Equal(1, demo.Database.Scalar<long>("SELECT count(DISTINCT hash) FROM cloud_product_images"));
        Assert.Equal(1, await StoredObjects(demo.Identity));
        using var replica = demo.StartTerminal(commercial: true);
        await demo.ReadyAsync(replica.Http);
        await demo.LoginOwnerAsync(replica.Http);
        (await replica.Http.PostAsJsonAsync("api/admin/sync/enroll", new EnrollSyncRequest(false, false))).EnsureSuccessStatusCode();
        await Synchronized(replica.Http);
        await ImagesReady(replica.Http);
        Assert.Single((await replica.Http.GetFromJsonAsync<List<SaleResult>>("api/sales"))!);
        foreach (var id in ids) Assert.Equal(original, await replica.Http.GetByteArrayAsync($"api/products/{id}/image"));
        (await http.DeleteAsync($"api/admin/products/{ids[0]}/image?operationId={Guid.NewGuid()}")).EnsureSuccessStatusCode();
        await Synchronized(http);
        await Synchronized(replica.Http);
        Assert.Equal(HttpStatusCode.NotFound, (await replica.Http.GetAsync($"api/products/{ids[0]}/image")).StatusCode);
        Assert.Equal(original, await replica.Http.GetByteArrayAsync($"api/products/{ids[1]}/image"));
    }

    [Fact]
    public async Task CentralImageRouteRefusesWrongTypeSizeAndContentAndReportsAMissingObject()
    {
        using var demo = new IdentityIntegrationTests.Demo(); var path = Directory.CreateTempSubdirectory("agro-image-route-");
        var owner = demo.Database.Bootstrap(tenant: demo.Identity.TenantId, store: demo.Identity.StoreId);
        var cloud = new CloudReplication(demo.Database.Open);
        var device = cloud.Register(owner, new(demo.Identity.DeviceId, true, false, false, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
        var photo = ImageCodec.Compress(ProductImageTests.Sample(), "image/png");
        // The reference arrives as an ordinary event; the object does not.
        var store = new SqlitePosStore(Path.Combine(path.FullName, "pos.db"), demo.Identity, RandomNumberGenerator.GetBytes(32)); store.Initialize();
        var admin = CashFixture.Login(store, demo.Identity, owner.Id, "Admin", owner.Uid, owner.View.Username);
        var product = store.CreateProduct(new(Guid.NewGuid(), Guid.NewGuid(), "Producto", "Count", "Piece", 1, [new("Piece", 100)]));
        var hash = store.ChangeImage(product.Id, Guid.NewGuid(), photo, admin).Hash!;
        foreach (var pending in store.ReadPending(10)) cloud.Accept(cloud.Authenticate(owner.TenantId, owner.StoreId, device.DeviceId, device.Secret)!, pending);
        path.Delete(true);
        demo.StartAuthority(); await demo.WaitForAuthorityAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"{demo.AuthorityUrl}v1/tenants/{owner.TenantId}/stores/{owner.StoreId}/devices/{device.DeviceId}/replication/images/") };
        http.DefaultRequestHeaders.Authorization = new("Device", device.Secret);
        async Task<HttpStatusCode> Put(byte[] bytes, string type) { using var body = ProductImageTests.Body(bytes, type); return (await http.PutAsync(hash, body)).StatusCode; }
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, await Put(photo, "image/png"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Put(new byte[ProductImages.MaxBytes + 1], "image/webp"));
        Assert.Equal(HttpStatusCode.BadRequest, await Put([.. photo[..^1], (byte)(photo[^1] ^ 1)], "image/webp"));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(hash)).StatusCode); // Referenced, never uploaded.
        Assert.Equal(0, await StoredObjects(demo.Identity));
        Assert.Equal(HttpStatusCode.OK, await Put(photo, "image/webp"));
        Assert.Equal(photo, await http.GetByteArrayAsync(hash));
    }

    private static async Task<long> StoredObjects(InstallationIdentity store)
    {
        using var http = new HttpClient { BaseAddress = new Uri(TestStack.Url) }; http.DefaultRequestHeaders.Add("apikey", TestStack.Get("SECRET_KEY"));
        long count = 0; var root = $"images/v1/{store.TenantId:N}/{store.StoreId:N}/";
        foreach (var folder in await List(root)) count += (await List(root + folder + "/")).Count;
        return count;
        async Task<List<string>> List(string prefix)
        {
            using var response = await http.PostAsJsonAsync("storage/v1/object/list/product-images", new { prefix, limit = 100 }); response.EnsureSuccessStatusCode();
            return [.. (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).EnumerateArray().Select(o => o.GetProperty("name").GetString()!)];
        }
    }

    private static async Task ImagesReady(HttpClient http)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var status = await http.GetFromJsonAsync<ImageTransferStatus>("api/admin/images/status");
            if (status is { State: "UpToDate", PendingUploads: 0, PendingDownloads: 0 }) return;
            await Task.Delay(200);
        }
        Assert.Fail("No se completó la transferencia de imágenes.");
    }

    [Fact]
    public async Task OfflineBackupRecoversInANewProcessAfterTheOriginalTerminalIsLost()
    {
        using var demo = new IdentityIntegrationTests.Demo();
        await demo.BootstrapAsync();
        demo.StartAuthority();
        var product = new CreateProductRequest(Guid.NewGuid(), Guid.NewGuid(), "Concentrado", "Weight", "Quintal", 5, [new("Pound", 500)]);
        var shift = new OpenShiftRequest(Guid.NewGuid(), 5000);
        var sale = new CreateSaleRequest(Guid.NewGuid(), [new(product.ProductId, "Pound", 18)], shift.OperationId, new(10000));
        SaleResult receipt;
        string original;
        using (var source = demo.StartTerminal(commercial: true))
        {
            original = source.Workspace;
            var client = source.Http;
            await demo.ReadyAsync(client);
            await demo.LoginOwnerAsync(client);
            (await client.PostAsJsonAsync("api/admin/sync/enroll", new EnrollSyncRequest(true, false))).EnsureSuccessStatusCode();
            (await client.PostAsJsonAsync("api/products", product)).EnsureSuccessStatusCode();
            await Synchronized(client);
            demo.StopAuthority();
            (await client.PostAsJsonAsync("api/cash/open", shift)).EnsureSuccessStatusCode();
            using var response = await client.PostAsJsonAsync("api/sales", sale);
            response.EnsureSuccessStatusCode();
            receipt = (await response.Content.ReadFromJsonAsync<SaleResult>())!;
            using var copy = await client.PostAsync("api/admin/backups", null);
            copy.EnsureSuccessStatusCode();
            var status = await client.GetFromJsonAsync<BackupStatus>("api/admin/backups/status");
            Assert.Equal(2, status!.PendingAtBackup);
        }

        using var replacement = await demo.RestoreNewTerminalAsync(original);
        var http = replacement.Http;
        demo.StartAuthority();
        await demo.WaitForAuthorityAsync();
        await demo.ReadyAsync(http);
        await demo.LoginOwnerAsync(http);
        Assert.Equal(HttpStatusCode.Conflict, (await http.GetAsync("api/products")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync("api/admin/sync/enroll", new EnrollSyncRequest(true, true))).StatusCode);
        var staged = (await http.GetFromJsonAsync<RecoveryResponse>("api/admin/recovery"))!.Recovery!;
        Assert.Equal("AwaitingAdmin", staged.Stage);
        Assert.Equal(2, staged.OriginalPending);
        var request = new EnrollSyncRequest(true, true, staged.RecoveryId);
        (await http.PostAsJsonAsync("api/admin/sync/enroll", request)).EnsureSuccessStatusCode();
        await AutomaticallySynchronized(http);
        var completed = (await http.GetFromJsonAsync<RecoveryResponse>("api/admin/recovery"))!.Recovery!;
        Assert.Equal(new RecoveryProgress(staged.RecoveryId, "Complete", 2, 0, 2, 0), completed);
        using var retry = await http.PostAsJsonAsync("api/sales", sale);
        retry.EnsureSuccessStatusCode();
        Assert.Equal(receipt, await retry.Content.ReadFromJsonAsync<SaleResult>());
        Assert.Equal(receipt, Assert.Single((await http.GetFromJsonAsync<List<SaleResult>>("api/sales"))!));
        Assert.Equal(482_000_000, Assert.Single((await http.GetFromJsonAsync<List<ProductView>>("api/products"))!).StockBase);
        Assert.Equal(14000, Assert.Single((await http.GetFromJsonAsync<CashHistory>("api/cash/shifts"))!.Shifts).ExpectedMinor);
    }

    [Fact]
    public async Task RealSupabaseAndLocalHttpRecoverOfflineSalesIntoFreshTerminal()
    {
        using var demo = new IdentityIntegrationTests.Demo();
        await demo.BootstrapAsync(); demo.StartAuthority();
        using var source = demo.StartTerminal(commercial: true); await demo.ReadyAsync(source.Http);
        await demo.LoginOwnerAsync(source.Http);
        (await source.Http.PostAsJsonAsync("api/admin/sync/enroll", new EnrollSyncRequest(true, false))).EnsureSuccessStatusCode();
        var product = new CreateProductRequest(Guid.NewGuid(), Guid.NewGuid(), "Concentrado", "Weight", "Quintal", 5,
            [new("Pound", 500)], new("001234567890", "Alimento", "Marca", "Prueba"));
        (await source.Http.PostAsJsonAsync("api/products", product)).EnsureSuccessStatusCode();
        await Synchronized(source.Http);

        demo.StopAuthority();
        var shift = new OpenShiftRequest(Guid.NewGuid(), 5000);
        (await source.Http.PostAsJsonAsync("api/cash/open", shift)).EnsureSuccessStatusCode();
        var request = new CreateSaleRequest(Guid.NewGuid(), [new(product.ProductId, "Pound", 18)],
            shift.OperationId, new(10000, 2000, 1000, "C-138", "T-239"));
        using var response = await source.Http.PostAsJsonAsync("api/sales", request); response.EnsureSuccessStatusCode();
        var receipt = (await response.Content.ReadFromJsonAsync<SaleResult>())!;
        Assert.Equal(9_000, receipt.TotalMinor);
        Assert.Equal(4000, receipt.ChangeMinor);
        var count = new CashCountRequest(Guid.NewGuid(), shift.OperationId, 2, 11000);
        (await source.Http.PostAsJsonAsync("api/cash/count", count)).EnsureSuccessStatusCode();
        var withdrawal = new CashMovementRequest(Guid.NewGuid(), shift.OperationId, 3, "Withdrawal", 2000, "Depósito al banco");
        (await source.Http.PostAsJsonAsync("api/cash/movements", withdrawal)).EnsureSuccessStatusCode();
        var close = new CashCountRequest(Guid.NewGuid(), shift.OperationId, 4, 8999, "Falta un centavo");
        using var closed = await source.Http.PostAsJsonAsync("api/cash/close", close);
        closed.EnsureSuccessStatusCode();
        var final = (await closed.Content.ReadFromJsonAsync<CashEntry>())!;
        Assert.Equal(-1, final.Count!.DifferenceMinor);
        using var offline = await source.Http.PostAsync("api/admin/sync/run", null); offline.EnsureSuccessStatusCode();
        Assert.Equal("Offline", (await offline.Content.ReadFromJsonAsync<SyncStatus>())!.State);
        Assert.Equal(482_000_000, Assert.Single((await source.Http.GetFromJsonAsync<List<ProductView>>("api/products"))!).StockBase);

        var purchase = new InventoryRequest(Guid.NewGuid(), "Purchase",
            [new(product.ProductId, "Quintal", 1, 40000)], "Proveedor 1", "FAC-88");
        var loss = new InventoryRequest(Guid.NewGuid(), "Decrease",
            [new(product.ProductId, "Ounce", 8)], Reason: "Merma");
        (await source.Http.PostAsJsonAsync("api/admin/inventory", purchase)).EnsureSuccessStatusCode();
        (await source.Http.PostAsJsonAsync("api/admin/inventory", purchase)).EnsureSuccessStatusCode();
        (await source.Http.PostAsJsonAsync("api/admin/inventory", loss)).EnsureSuccessStatusCode();
        Assert.Equal(581_500_000, Assert.Single((await source.Http.GetFromJsonAsync<List<ProductView>>("api/products"))!).StockBase);
        demo.StartAuthority(); await AutomaticallySynchronized(source.Http);
        using var reader = demo.StartTerminal(commercial: true); await demo.ReadyAsync(reader.Http);
        await demo.LoginOwnerAsync(reader.Http);
        (await reader.Http.PostAsJsonAsync("api/admin/sync/enroll", new EnrollSyncRequest(false, false))).EnsureSuccessStatusCode();
        await Synchronized(reader.Http);
        Assert.Equal(HttpStatusCode.Conflict, (await reader.Http.PostAsJsonAsync("api/admin/inventory", purchase)).StatusCode);
        var drawer = await reader.Http.GetFromJsonAsync<CashHistory>("api/cash/shifts");
        Assert.False(drawer!.Occupied);
        Assert.Equal(final.Shift, Assert.Single(drawer.Shifts));
        var entries = await reader.Http.GetFromJsonAsync<List<CashEntry>>($"api/cash/shifts/{shift.OperationId}/entries?afterRevision=1");
        Assert.Equal(4, entries!.Count);
        Assert.Equal(final, entries[^1]);
        Assert.Equal(request.Payment, entries[0].Payment);
        Assert.Equal(HttpStatusCode.Conflict, (await reader.Http.PostAsJsonAsync("api/cash/open", new OpenShiftRequest(Guid.NewGuid(), 0))).StatusCode);
        var history = await reader.Http.GetFromJsonAsync<List<InventoryDocument>>("api/admin/inventory");
        Assert.Equal(new[] { loss.OperationId, purchase.OperationId }, history!.Select(x => x.OperationId));
        Assert.Equal(581_500_000, Assert.Single((await reader.Http.GetFromJsonAsync<List<ProductView>>("api/products"))!).StockBase);
        Assert.Equal(receipt, Assert.Single((await reader.Http.GetFromJsonAsync<List<SaleResult>>("api/sales"))!));
        Assert.Equal(HttpStatusCode.Conflict, (await reader.Http.PostAsJsonAsync("api/sales", request)).StatusCode);

        using var replacement = demo.StartTerminal(commercial: true); await demo.ReadyAsync(replacement.Http);
        await demo.LoginOwnerAsync(replacement.Http);
        (await replacement.Http.PostAsJsonAsync("api/admin/sync/enroll", new EnrollSyncRequest(true, true))).EnsureSuccessStatusCode();
        await Synchronized(replacement.Http);
        (await source.Http.PostAsync("api/admin/sync/run", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await source.Http.PostAsJsonAsync("api/sales", request with { OperationId = Guid.NewGuid() })).StatusCode);
        using var retry = await replacement.Http.PostAsJsonAsync("api/cash/close", close);
        retry.EnsureSuccessStatusCode();
        Assert.Equal(final, await retry.Content.ReadFromJsonAsync<CashEntry>());
        var next = new OpenShiftRequest(Guid.NewGuid(), 8999);
        (await replacement.Http.PostAsJsonAsync("api/cash/open", next)).EnsureSuccessStatusCode();
        (await replacement.Http.PostAsJsonAsync("api/sales", new CreateSaleRequest(Guid.NewGuid(), [new(product.ProductId, "Pound", 1)], next.OperationId, new(500)))).EnsureSuccessStatusCode();
        await Synchronized(replacement.Http); await Synchronized(reader.Http);
        Assert.Equal(580_500_000, Assert.Single((await reader.Http.GetFromJsonAsync<List<ProductView>>("api/products"))!).StockBase);
        Assert.Equal(2, (await reader.Http.GetFromJsonAsync<List<SaleResult>>("api/sales"))!.Count);
    }
    [Fact]
    public async Task OfflineDiscountRefundAndVoidAutomaticallyReconcileInADifferentTerminal()
    {
        using var demo = new IdentityIntegrationTests.Demo();
        await demo.BootstrapAsync();
        demo.StartAuthority();
        using var source = demo.StartTerminal(commercial: true);
        var http = source.Http;
        await demo.ReadyAsync(http);
        await demo.LoginOwnerAsync(http);
        (await http.PostAsJsonAsync("api/admin/sync/enroll", new EnrollSyncRequest(true, false))).EnsureSuccessStatusCode();
        var id = Guid.NewGuid();
        var product = new CreateProductRequest(Guid.NewGuid(), id, "Alimento", "Weight", "Quintal", 5, [new("Pound", 500)]);
        (await http.PostAsJsonAsync("api/products", product)).EnsureSuccessStatusCode();
        await Synchronized(http);
        demo.StopAuthority();
        var shift = new OpenShiftRequest(Guid.NewGuid(), 5000);
        (await http.PostAsJsonAsync("api/cash/open", shift)).EnsureSuccessStatusCode();
        var request = new CreateSaleRequest(Guid.NewGuid(), [new(id, "Pound", 18)], shift.OperationId,
            new(6000, 3000, CardReference: "C-303"), new("Promoción", new(BasisPoints: 1000)));
        using var preview = await http.PostAsJsonAsync("api/sales/quote", new QuoteSaleRequest(request.Lines, request.Discount));
        preview.EnsureSuccessStatusCode();
        Assert.Equal(8100, (await preview.Content.ReadFromJsonAsync<SaleQuote>())!.TotalMinor);
        using var paid = await http.PostAsJsonAsync("api/sales", request);
        paid.EnsureSuccessStatusCode();
        var sale = (await paid.Content.ReadFromJsonAsync<SaleResult>())!;
        var path = $"api/admin/sales/{sale.SaleId}";
        var items = new List<ReturnItem> { new(1, "Ounce", 32, true) };
        using var refundQuote = await http.PostAsJsonAsync(path + "/returns/quote", items);
        refundQuote.EnsureSuccessStatusCode();
        Assert.Equal(900, (await refundQuote.Content.ReadFromJsonAsync<ReturnQuote>())!.TotalMinor);
        var refund = new SaleAdjustmentRequest(Guid.NewGuid(), shift.OperationId, 2, "Excedente devuelto",
            new(450, 450, CardReference: "RC-303"), items);
        (await http.PostAsJsonAsync(path + "/returns", refund)).EnsureSuccessStatusCode();
        (await http.PostAsJsonAsync(path + "/returns", refund)).EnsureSuccessStatusCode();
        using var second = await http.PostAsJsonAsync("api/sales",
            new CreateSaleRequest(Guid.NewGuid(), [new(id, "Pound", 1)], shift.OperationId, new(500)));
        second.EnsureSuccessStatusCode();
        var voidPath = $"api/admin/sales/{(await second.Content.ReadFromJsonAsync<SaleResult>())!.SaleId}";
        var cancel = new SaleAdjustmentRequest(Guid.NewGuid(), shift.OperationId, 4, "Venta equivocada", new(500));
        (await http.PostAsJsonAsync(voidPath + "/void", cancel)).EnsureSuccessStatusCode();
        (await http.PostAsJsonAsync("api/cash/close", new CashCountRequest(Guid.NewGuid(), shift.OperationId, 5, 9650))).EnsureSuccessStatusCode();
        demo.StartAuthority();
        await AutomaticallySynchronized(http);
        using var reader = demo.StartTerminal(commercial: true);
        await demo.ReadyAsync(reader.Http);
        await demo.LoginOwnerAsync(reader.Http);
        (await reader.Http.PostAsJsonAsync("api/admin/sync/enroll", new EnrollSyncRequest(false, false))).EnsureSuccessStatusCode();
        await Synchronized(reader.Http);
        var detail = (await reader.Http.GetFromJsonAsync<SaleDetails>(path))!;
        Assert.Equal(900, detail.Original.DiscountMinor);
        Assert.Equal(900, Assert.Single(detail.Adjustments).TotalMinor);
        Assert.Equal(new RefundBalance(4650, 2550, 0), detail.Available);
        Assert.True((await reader.Http.GetFromJsonAsync<SaleDetails>(voidPath))!.Voided);
        Assert.Equal(484_000_000, Assert.Single((await reader.Http.GetFromJsonAsync<List<ProductView>>("api/products"))!).StockBase);
        var final = Assert.Single((await reader.Http.GetFromJsonAsync<CashHistory>("api/cash/shifts"))!.Shifts);
        Assert.Equal(9650, final.ExpectedMinor);
        Assert.Equal(0, final.Closing!.DifferenceMinor);
        Assert.Equal(950, final.RefundedCashMinor);
        Assert.Equal(450, final.RefundedCardMinor);
        Assert.Equal(HttpStatusCode.Conflict, (await reader.Http.PostAsJsonAsync(path + "/returns", refund)).StatusCode);
    }

    private static async Task Synchronized(HttpClient http)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30); SyncStatus? status = null;
        while (DateTime.UtcNow < deadline)
        {
            using var response = await http.PostAsync("api/admin/sync/run", null); response.EnsureSuccessStatusCode();
            status = await response.Content.ReadFromJsonAsync<SyncStatus>();
            if (status is { State: "UpToDate", PendingCount: 0 }) return;
            Assert.NotEqual("AttentionRequired", status!.State);
            await Task.Delay(150);
        }
        Assert.Fail("Sincronización no completada: " + status?.State + "/" + status?.ErrorCode);
    }
    internal static async Task AutomaticallySynchronized(HttpClient http)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var status = await http.GetFromJsonAsync<SyncStatus>("api/sync/status");
            if (status is { State: "UpToDate", PendingCount: 0 }) return;
            await Task.Delay(200);
        }
        Assert.Fail("El trabajador no reanudó automáticamente el envío tras recuperar la conexión.");
    }
}
