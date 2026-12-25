using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;
using Agropecuaria.Domain;

namespace Agropecuaria.Infrastructure;

public sealed class HttpCloudAuthority(HttpClient http, Uri? endpoint) : ICloudAuthority, IDeviceAuthority, ICloudAuditAuthority, IReviewAuthority
{
    private static string Reviews(Guid tenant, Guid store) => $"v1/tenants/{tenant}/stores/{store}/reviews";
    public Task<ReviewPage> ReviewsAsync(string token, Guid tenant, Guid store, bool all, long after, CancellationToken ct) =>
        Send<ReviewPage>(token, HttpMethod.Get, $"{Reviews(tenant, store)}?all={(all ? "true" : "false")}&after={after}", null, ct);
    public Task<ReviewPage> DecideAsync(string token, Guid tenant, Guid store, ReviewDecision decision, CancellationToken ct) =>
        Send<ReviewPage>(token, HttpMethod.Post, Reviews(tenant, store) + "/decisions", decision, ct);
    public Task<ReviewHealth> HealthAsync(string token, Guid tenant, Guid store, CancellationToken ct) =>
        Send<ReviewHealth>(token, HttpMethod.Get, Reviews(tenant, store) + "/health", null, ct);
    public async Task<IReadOnlyList<CloudAuditView>> AuditAsync(string token, Guid tenant, Guid store, CancellationToken ct) =>
        await Send<List<CloudAuditView>>(token, HttpMethod.Get, $"v1/tenants/{tenant}/stores/{store}/audit", null, ct);
    public Task<RegisteredDevice> RegisterDeviceAsync(string token, Guid tenant, Guid store, RegisterDeviceRequest request, CancellationToken ct) =>
        Send<RegisteredDevice>(token, HttpMethod.Post, $"v1/tenants/{tenant}/stores/{store}/devices", request, ct);
    public async Task<IReadOnlyList<StoreAccess>> DiscoverAsync(string token, CancellationToken ct) =>
        await Send<List<StoreAccess>>(token, HttpMethod.Get, "v1/auth/stores", null, ct);
    public Task<CloudGrant> AuthorizeAsync(string token, CloudAuthorizationRequest request, CancellationToken ct) =>
        Send<CloudGrant>(token, HttpMethod.Post, "v1/auth/authorize", request, ct);
    private static string Scope(Guid tenant, Guid store) => $"v1/tenants/{tenant}/stores/{store}/users";
    public async Task<IReadOnlyList<UserView>> ListUsersAsync(string token, Guid tenant, Guid store, CancellationToken ct) =>
        await Send<List<UserView>>(token, HttpMethod.Get, Scope(tenant, store), null, ct);
    public Task<UserView> CreateUserAsync(string token, Guid tenant, Guid store, CreateUserRequest request, CancellationToken ct) =>
        Send<UserView>(token, HttpMethod.Post, Scope(tenant, store), request, ct);
    public Task<UserView> UpdateUserAsync(string token, Guid tenant, Guid store, Guid id, UpdateUserRequest request, CancellationToken ct) =>
        Send<UserView>(token, HttpMethod.Patch, $"{Scope(tenant, store)}/{id}", request, ct);
    public async Task ResetPasswordAsync(string token, Guid tenant, Guid store, Guid id, string password, CancellationToken ct) =>
        await Send<object>(token, HttpMethod.Post, $"{Scope(tenant, store)}/{id}/reset-password", new ResetPasswordRequest(password), ct);
    public async Task ResetMfaAsync(string token, Guid tenant, Guid store, Guid id, CancellationToken ct) =>
        await Send<object>(token, HttpMethod.Post, $"{Scope(tenant, store)}/{id}/reset-mfa", null, ct);
    public async Task ChangePasswordAsync(string token, Guid tenant, Guid store, ChangePasswordRequest request, CancellationToken ct) =>
        await Send<object>(token, HttpMethod.Post, $"{Scope(tenant, store)}/me/password", request, ct);

    private async Task<T> Send<T>(string token, HttpMethod method, string path, object? value, CancellationToken ct)
    {
        if (endpoint == null) throw new CloudUnavailable("La API de nube aún no está configurada.");
        try
        {
            using var request = new HttpRequestMessage(method, new Uri(endpoint, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (value != null) request.Content = JsonContent.Create(value);
            using var response = await http.SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw Unavailable();
            throw await Failure(response, ct);
        }
        catch (HttpRequestException ex) { throw CloudHttp.Unreachable(CloudUnavailable.Authority, Message, ex); }
        catch (Exception ex) when (CloudHttp.Unreadable(ex)) { throw Unavailable(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw CloudHttp.Unreachable(CloudUnavailable.Authority, Message); }
    }
    private const string Message = "La autoridad central no está disponible.";
    private static CloudUnavailable Unavailable() => new(Message);

    // Only an answer that this authority signs with its own codes changes the session. A proxy's 401 or 403 is an outage.
    private static async Task<Exception> Failure(HttpResponseMessage response, CancellationToken ct)
    {
        var problem = default(JsonElement);
        try { problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct); } catch (Exception ex) when (CloudHttp.Unreadable(ex)) { }
        string? Text(string name) => problem.ValueKind == JsonValueKind.Object && problem.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return (response.StatusCode, Text("code")) switch
        {
            (HttpStatusCode.Unauthorized, _) when response.Headers.WwwAuthenticate.Any(h => h.Scheme == "Bearer") => new CloudIdentityRejected(CloudIdentityRejected.Expired),
            (HttpStatusCode.Forbidden, "access_denied") => new AccessDenied(),
            (HttpStatusCode.Forbidden, StepUpRequired.Mfa or StepUpRequired.Recent or StepUpRequired.Mailbox) => new StepUpRequired(Text("code")!),
            (HttpStatusCode.Conflict, _) => new OperationConflict(Text("detail") ?? "La operación de usuarios entra en conflicto con el estado de nube.", Text("code")),
            (HttpStatusCode.BadRequest, _) => new RuleViolation(Text("detail") ?? "Solicitud de usuarios inválida.", Text("code")),
            (_, CloudUnavailable.Identity) => new CloudUnavailable("El proveedor de identidad no está disponible.", CloudHttp.RetryAfter(response), CloudUnavailable.Identity),
            (HttpStatusCode.TooManyRequests, SyncCodes.RateLimited) => new CloudUnavailable("La nube recibió demasiadas solicitudes. Espere y reintente.", CloudHttp.RetryAfter(response), SyncCodes.RateLimited),
            _ => new CloudUnavailable(Message, CloudHttp.RetryAfter(response))
        };
    }
}
