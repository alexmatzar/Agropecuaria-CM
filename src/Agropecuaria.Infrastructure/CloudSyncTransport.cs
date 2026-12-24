using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agropecuaria.Application;
using Agropecuaria.Contracts;

namespace Agropecuaria.Infrastructure;

public sealed partial class CloudSyncTransport(HttpClient client, Uri? authority, InstallationIdentity identity, IReplicationStore store) : IChangeTransport
{
    public bool IsConfigured => authority != null && store.Credential() != null;
    private Uri Endpoint(string path) => new(authority!, $"v1/tenants/{identity.TenantId}/stores/{identity.StoreId}/devices/{identity.DeviceId}/replication/{path}");
    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var credential = store.Credential() ?? throw new CloudIdentityRejected();
        using var request = new HttpRequestMessage(method, Endpoint(path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Device", credential.Secret);
        if (body != null) request.Content = body as HttpContent ?? JsonContent.Create(body);
        HttpResponseMessage response;
        try { response = await client.SendAsync(request, ct); }
        catch (HttpRequestException ex) { throw CloudHttp.Unreachable(CloudUnavailable.Authority, Unavailable, ex); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw CloudHttp.Unreachable(CloudUnavailable.Authority, Unavailable); }
        var outcome = Outcome(response.StatusCode);
        if (outcome == DeliveryOutcome.Unauthorized ? await FromAuthority(response, ct) : outcome != DeliveryOutcome.Unavailable) return response;
        using (response) throw new CloudUnavailable(Unavailable, CloudHttp.RetryAfter(response));
    }
    // Revocation stops local sales, so it needs the authority's own mark. A 401 or 403 from a proxy or firewall is an outage.
    private static async Task<bool> FromAuthority(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized) return response.Headers.WwwAuthenticate.Any(h => h.Scheme == "Device");
        try { return (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String && code.GetString() == "access_denied"; }
        catch (Exception ex) when (CloudHttp.Unreadable(ex)) { return false; }
    }
    private const string Unavailable = "La nube de datos no está disponible.";
    private static DeliveryOutcome Outcome(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => DeliveryOutcome.Unauthorized,
        HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests => DeliveryOutcome.Unavailable,
        _ => (int)status >= 500 ? DeliveryOutcome.Unavailable : (int)status is >= 200 and < 300 ? DeliveryOutcome.Accepted : DeliveryOutcome.Rejected
    };
    public async Task<DeliveryOutcome> SendAsync(SyncEnvelope envelope, CancellationToken ct)
    {
        if (!IsConfigured) return DeliveryOutcome.Unavailable;
        try
        {
            using var response = await Send(HttpMethod.Post, "events", envelope, ct);
            var outcome = Outcome(response.StatusCode); if (outcome != DeliveryOutcome.Accepted) return outcome;
            var ack = await response.Content.ReadFromJsonAsync<SyncAcknowledgement>(ct);
            return ack?.EventId == envelope.EventId ? DeliveryOutcome.Accepted : DeliveryOutcome.Rejected;
        }
        catch (CloudIdentityRejected) { return DeliveryOutcome.Unauthorized; }
        catch (Exception ex) when (CloudHttp.Unreadable(ex)) { return DeliveryOutcome.Rejected; }
    }
    public async Task<CloudChangePage> PullAsync(long after, CancellationToken ct)
    {
        try
        {
            using var response = await Send(HttpMethod.Get, $"changes?after={after}&limit=50", null, ct);
            switch (Outcome(response.StatusCode))
            {
                case DeliveryOutcome.Unauthorized: throw new CloudIdentityRejected();
                case DeliveryOutcome.Rejected: throw new ReplicationRejected();
            }
            return await response.Content.ReadFromJsonAsync<CloudChangePage>(ct) ?? throw new ReplicationRejected();
        }
        catch (Exception ex) when (CloudHttp.Unreadable(ex)) { throw new ReplicationRejected(); }
    }
}
