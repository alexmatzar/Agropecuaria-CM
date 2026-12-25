using Agropecuaria.Contracts;

namespace Agropecuaria.Application;

public sealed record ReplicationCredential(string Secret, bool CanWrite);
public interface IReplicationStore
{
    ReplicationCredential? Credential();
    bool HasBusinessData();
    bool EnrollmentPending();
    bool IsReady();
    RegisterDeviceRequest PrepareEnrollment(bool canWrite, bool replaceWriter, Guid? recoveryId = null);
    void EnrollDevice(RegisteredDevice device);
    void SuspendWrites();
    long CloudCursor();
    void ApplyPage(CloudChangePage page);
}
public interface IDeviceAuthority
{
    Task<RegisteredDevice> RegisterDeviceAsync(string idToken, Guid tenant, Guid store, RegisterDeviceRequest request, CancellationToken ct);
}
public interface IChangeTransport : ISyncTransport
{
    // Every cycle ends with a pull, which already detects an outage or a revoked device.
    Task<DeliveryOutcome> ISyncTransport.ProbeAsync(CancellationToken cancellationToken) => Task.FromResult(DeliveryOutcome.Accepted);
    Task<CloudChangePage> PullAsync(long after, CancellationToken ct);
}
public sealed class ReplicationRejected : Exception
{
    public ReplicationRejected() : base("La respuesta de sincronización es incompatible o requiere conciliación.") { }
}
// Received and kept until a person decides. It is the opposite of an acknowledgement: the terminal must keep the event pending.
public sealed class EventHeld(string state, string? reason) : Exception(state == ReviewStates.Blocked
    ? "La operación se conservó, pero no concilia con los libros centrales. Requiere intervención."
    : "La operación se recibió para revisión. Todavía no está aceptada.")
{
    public string State => state;
    public string? Reason => reason;
    public string Code => state is ReviewStates.Waiting or ReviewStates.Decided ? SyncCodes.ReviewWaiting : state == ReviewStates.Blocked && reason != null ? reason : SyncCodes.ReviewRequired;
}
public interface IReviewAuthority
{
    Task<ReviewPage> ReviewsAsync(string accessToken, Guid tenant, Guid store, bool all, long after, CancellationToken ct);
    Task<ReviewPage> DecideAsync(string accessToken, Guid tenant, Guid store, ReviewDecision decision, CancellationToken ct);
    Task<ReviewHealth> HealthAsync(string accessToken, Guid tenant, Guid store, CancellationToken ct);
}
