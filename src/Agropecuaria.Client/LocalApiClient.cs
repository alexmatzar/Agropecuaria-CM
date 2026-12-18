using System.Net.Http.Headers;
using System.Net.Http.Json;
using Agropecuaria.Contracts;

namespace Agropecuaria.Client;

public sealed class LocalApiClient(HttpClient http, string accessToken)
{
    public Task<SyncStatus> GetSyncStatusAsync(CancellationToken ct = default) => Get<SyncStatus>("api/sync/status", ct);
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
