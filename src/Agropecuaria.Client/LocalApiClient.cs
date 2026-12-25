using System.Net.Http.Headers;
using System.Net.Http.Json;
using Agropecuaria.Contracts;

namespace Agropecuaria.Client;

public sealed class LocalApiClient(HttpClient http, string accessToken)
{
    public Task<ImageTransferStatus> GetImageStatusAsync(CancellationToken ct = default) =>
        Get<ImageTransferStatus>("api/admin/images/status", ct);
    public async Task<byte[]?> GetProductImageAsync(Guid productId, CancellationToken ct = default)
    {
        using var request = Request(HttpMethod.Get, $"api/products/{productId}/image");
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct);
    }
    public Task<ProductImageChange> SetProductImageAsync(Guid productId, Guid operationId, byte[] bytes, string mime, CancellationToken ct = default) =>
        ChangeImageAsync(productId, operationId, new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } }, ct);
    public Task<ProductImageChange> RemoveProductImageAsync(Guid productId, Guid operationId, CancellationToken ct = default) =>
        ChangeImageAsync(productId, operationId, null, ct);

    private async Task<ProductImageChange> ChangeImageAsync(Guid productId, Guid operationId, HttpContent? body, CancellationToken ct)
    {
        using var request = Request(body == null ? HttpMethod.Delete : HttpMethod.Put, $"api/admin/products/{productId}/image?operationId={operationId}");
        request.Content = body;
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ProductImageChange>(ct) ?? throw new HttpRequestException("Respuesta vacía.");
    }

    public Task<BackupStatus> GetBackupStatusAsync(CancellationToken ct = default) =>
        Get<BackupStatus>("api/admin/backups/status", ct);
    public Task<BackupStatus> CreateBackupAsync(CancellationToken ct = default) =>
        Post<BackupStatus>("api/admin/backups", new { }, ct);
    public Task<RecoveryResponse> GetRecoveryAsync(CancellationToken ct = default) =>
        Get<RecoveryResponse>("api/admin/recovery", ct);
    public Task<SyncStatus> GetSyncStatusAsync(CancellationToken ct = default) => Get<SyncStatus>("api/sync/status", ct);
    public Task<SyncHealth> GetSyncHealthAsync(CancellationToken ct = default) => Get<SyncHealth>("api/sync/health", ct);
    public Task<List<SyncOperation>> GetSyncOperationsAsync(CancellationToken ct = default) => Get<List<SyncOperation>>("api/sync/operations", ct);
    public Task<ReviewPage> GetReviewsAsync(bool all = false, long after = 0, CancellationToken ct = default) =>
        Get<ReviewPage>($"api/admin/reviews?all={(all ? "true" : "false")}&after={after}", ct);
    public Task<ReviewHealth> GetReviewHealthAsync(CancellationToken ct = default) => Get<ReviewHealth>("api/admin/reviews/health", ct);
    public Task<ReviewPage> DecideReviewsAsync(ReviewDecision decision, CancellationToken ct = default) =>
        Post<ReviewPage>("api/admin/reviews/decisions", decision, ct);
    public Task<List<ProductView>> GetProductsAsync(CancellationToken ct = default) => Get<List<ProductView>>("api/products", ct);
    public Task<InventoryDocument> RecordInventoryAsync(InventoryRequest request, CancellationToken ct = default) =>
        Post<InventoryDocument>("api/admin/inventory", request, ct);
    public Task<List<InventoryDocument>> GetInventoryHistoryAsync(CancellationToken ct = default) =>
        Get<List<InventoryDocument>>("api/admin/inventory", ct);
    public Task<CashEntry> OpenShiftAsync(OpenShiftRequest request, CancellationToken ct = default) =>
        Post<CashEntry>("api/cash/open", request, ct);
    public Task<CashEntry> CountCashAsync(CashCountRequest request, CancellationToken ct = default) =>
        Post<CashEntry>("api/cash/count", request, ct);
    public Task<CashEntry> CloseShiftAsync(CashCountRequest request, CancellationToken ct = default) =>
        Post<CashEntry>("api/cash/close", request, ct);
    public Task<CashEntry> MoveCashAsync(CashMovementRequest request, CancellationToken ct = default) =>
        Post<CashEntry>("api/cash/movements", request, ct);
    public Task<CashHistory> GetCashHistoryAsync(CancellationToken ct = default) => Get<CashHistory>("api/cash/shifts", ct);
    public Task<List<CashEntry>> GetCashEntriesAsync(Guid shiftId, long afterRevision = 0, CancellationToken ct = default) =>
        Get<List<CashEntry>>($"api/cash/shifts/{shiftId}/entries?afterRevision={afterRevision}", ct);
    public Task<List<UserView>> GetUsersAsync(CancellationToken ct = default) =>
        Get<List<UserView>>("api/admin/users", ct);
    public async Task<UserView> SetCashierLimitAsync(UserView cashier, int basisPoints, CancellationToken ct = default)
    {
        if (cashier is not { Role: "Cashier", IsActive: true }) throw new ArgumentException("Se requiere un cajero activo.", nameof(cashier));
        using var request = Request(HttpMethod.Patch, $"api/admin/users/{cashier.Id}");
        request.Content = JsonContent.Create(new UpdateUserRequest(cashier.Role, cashier.IsActive, basisPoints, cashier.Version));
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<UserView>(ct) ?? throw new HttpRequestException("Respuesta vacía.");
    }
    public Task<SaleQuote> QuoteSaleAsync(QuoteSaleRequest request, CancellationToken ct = default) =>
        Post<SaleQuote>("api/sales/quote", request, ct);
    public Task<SaleDetails> GetSaleDetailsAsync(Guid saleId, CancellationToken ct = default) =>
        Get<SaleDetails>($"api/admin/sales/{saleId}", ct);
    public Task<ReturnQuote> QuoteReturnAsync(Guid saleId, List<ReturnItem> lines, CancellationToken ct = default) =>
        Post<ReturnQuote>($"api/admin/sales/{saleId}/returns/quote", lines, ct);
    public Task<SaleAdjustment> ReturnItemsAsync(Guid saleId, SaleAdjustmentRequest request, CancellationToken ct = default) =>
        Post<SaleAdjustment>($"api/admin/sales/{saleId}/returns", request, ct);
    public Task<SaleAdjustment> VoidSaleAsync(Guid saleId, SaleAdjustmentRequest request, CancellationToken ct = default) =>
        Post<SaleAdjustment>($"api/admin/sales/{saleId}/void", request, ct);
    public Task<SaleResult> CompleteSaleAsync(CreateSaleRequest request, CancellationToken ct = default) => Post<SaleResult>("api/sales", request, ct);

    private async Task<T> Get<T>(string path, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, path);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new HttpRequestException("Respuesta vacía.");
    }
    private async Task<T> Post<T>(string path, object value, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, path); request.Content = JsonContent.Create(value);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new HttpRequestException("Respuesta vacía.");
    }
    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }
}
