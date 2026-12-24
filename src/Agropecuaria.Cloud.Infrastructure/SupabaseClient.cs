using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agropecuaria.Application;

namespace Agropecuaria.Cloud.Infrastructure;

// Server side only. The secret key identifies this API at the Supabase gateway; it never leaves the server
// and is sent only in "apikey", because "Authorization" carries a person's token.
public sealed class SupabaseClient(HttpClient http, Uri project, string secretKey)
{
    internal async Task<(HttpStatusCode Status, string Code, JsonElement Body)> AuthAsync(HttpMethod method, string path, object? body, string? userToken, CancellationToken ct)
    {
        using var response = await SendAsync(method, "auth/v1/" + path, body == null ? null : JsonContent.Create(body), userToken, null, ct);
        try
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            // Auth reports a stable string in "code"; the HTTP status alone does not tell a bad password from a revoked account.
            var code = !response.IsSuccessStatusCode && json.ValueKind == JsonValueKind.Object && json.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()! : "";
            return (response.StatusCode, code, json);
        }
        // A successful status with a page instead of JSON did not come from Auth, so nothing was created or changed.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        { return response.IsSuccessStatusCode ? throw new CloudUnavailable("El proveedor de nube no respondió.", code: CloudUnavailable.Identity) : (response.StatusCode, "", default); }
    }

    internal async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, string? userToken, string? upsert, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(project, path)) { Content = content };
        request.Headers.Add("apikey", secretKey);
        request.Headers.Add("X-Supabase-Api-Version", "2024-01-01");
        if (upsert != null) request.Headers.Add("x-upsert", upsert);
        if (userToken != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", userToken);
        try { return await http.SendAsync(request, ct); }
        catch (HttpRequestException) { throw new CloudUnavailable("El proveedor de nube no respondió.", code: CloudUnavailable.Identity); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new CloudUnavailable("El proveedor de nube no respondió.", code: CloudUnavailable.Identity); }
    }
}
