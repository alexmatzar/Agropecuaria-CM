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
        // An outage and a request to slow down both leave everything pending. The code tells a person which one it is.
        using (response) throw new CloudUnavailable(Unavailable, CloudHttp.RetryAfter(response),
            response.StatusCode == HttpStatusCode.TooManyRequests && (await Problem(response, ct))("code") == SyncCodes.RateLimited ? SyncCodes.RateLimited : CloudUnavailable.Authority);
    }
    // Revocation stops local sales, so it needs the authority's own mark. A 401 or 403 from a proxy or firewall is an outage.
    private static async Task<bool> FromAuthority(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized) return response.Headers.WwwAuthenticate.Any(h => h.Scheme == "Device");
        return (await Problem(response, ct))("code") == "access_denied";
    }
    // The body can be read only once. An intermediary may answer with something that is not JSON, and then there is no code.
    private static async Task<Func<string, string?>> Problem(HttpResponseMessage response, CancellationToken ct)
    {
        JsonElement body = default;
        try { body = await response.Content.ReadFromJsonAsync<JsonElement>(ct); }
        catch (Exception ex) when (CloudHttp.Unreadable(ex)) { }
        return name => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
    private const string Unavailable = "La nube de datos no está disponible.";
    private static DeliveryOutcome Outcome(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => DeliveryOutcome.Unauthorized,
        HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests => DeliveryOutcome.Unavailable,
        _ => (int)status >= 500 ? DeliveryOutcome.Unavailable : (int)status is >= 200 and < 300 ? DeliveryOutcome.Accepted : DeliveryOutcome.Rejected
    };
    public async Task<DeliveryOutcome> SendAsync(SyncEnvelope envelope, CancellationToken ct) => (await DeliverAsync(envelope, ct)).Outcome;
    public async Task<Delivery> DeliverAsync(SyncEnvelope envelope, CancellationToken ct)
    {
        if (!IsConfigured) return new(DeliveryOutcome.Unavailable);
        try
        {
            using var response = await Send(HttpMethod.Post, "events", envelope, ct);
            var outcome = Outcome(response.StatusCode);
            if (outcome != DeliveryOutcome.Accepted)
            {
                // An authority of an earlier version sends no code: the event stays pending, as before.
                var problem = await Problem(response, ct);
                var review = outcome == DeliveryOutcome.Rejected ? problem("review") : null;
                return review == null ? new(outcome, problem("code")) : new(DeliveryOutcome.Held, review != ReviewStates.Waiting ? problem("reason") ?? problem("code") : problem("code"), review);
            }
            var ack = await response.Content.ReadFromJsonAsync<SyncAcknowledgement>(ct);
            return ack?.EventId == envelope.EventId ? new(DeliveryOutcome.Accepted, Review: ack.Review) : new(DeliveryOutcome.Rejected);
        }
        catch (CloudIdentityRejected) { return new(DeliveryOutcome.Unauthorized); }
        catch (Exception ex) when (CloudHttp.Unreadable(ex)) { return new(DeliveryOutcome.Rejected); }
    }
    public async Task<CloudChangePage> PullAsync(long after, CancellationToken ct)
    {
        try
        {
            using var response = await Send(HttpMethod.Get, $"changes?after={after}&limit=50", null, ct);
            switch (Outcome(response.StatusCode))
            {
                case DeliveryOutcome.Unauthorized: throw new CloudIdentityRejected((await Problem(response, ct))("code") ?? CloudIdentityRejected.Revoked);
                case DeliveryOutcome.Rejected: throw new ReplicationRejected();
            }
            return await response.Content.ReadFromJsonAsync<CloudChangePage>(ct) ?? throw new ReplicationRejected();
        }
        catch (Exception ex) when (CloudHttp.Unreadable(ex)) { throw new ReplicationRejected(); }
    }
}
