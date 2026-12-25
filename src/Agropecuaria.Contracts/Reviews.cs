using System.Text.Json.Serialization;

namespace Agropecuaria.Contracts;

// Shared vocabulary of the sync protocol. Programs compare these values and never the text of a message.
public static class SyncCodes
{
    // The event is well formed, but the person who made it does not hold that permission today.
    public const string OperatorRevoked = "operator_revoked", PasswordPending = "password_change_pending",
        RoleChanged = "role_changed", DiscountLimit = "discount_limit";
    // No decision of an administrator can make these valid.
    public const string OperatorUnknown = "operator_unknown", ContentMismatch = "content_mismatch",
        SequenceConflict = "sequence_conflict", LedgerMismatch = "ledger_mismatch", UnsupportedEvent = "unsupported_event";
    // Received and kept, but not in the books. Sent only with a 409, so an older terminal cannot take it for an acknowledgement.
    public const string ReviewRequired = "review_required", ReviewWaiting = "review_waiting";
    public const string DeviceRevoked = "device_revoked", WriterReplaced = "writer_replaced",
        RateLimited = "rate_limited", AlreadyResolved = "already_resolved";

    public static bool NeedsDecision(string? code) => code is OperatorRevoked or PasswordPending or RoleChanged or DiscountLimit;
}

public static class ReviewStates
{
    // Open: the event is kept and has no effect on stock, cash or sales of the center.
    public const string Waiting = "Waiting", RequiresReview = "RequiresReview", Decided = "Decided", Blocked = "Blocked";
    // In the books. Contested also needs a follow-up.
    public const string Accepted = "Accepted", Regularized = "Regularized", Contested = "Contested";
    // Finished by a person.
    public const string Compensated = "Compensated", Closed = "Closed";

    public static bool IsOpen(string? state) => state is Waiting or RequiresReview or Decided or Blocked;
}

public static class ReviewActions
{
    public const string Examine = "Examine", Regularize = "Regularize", Contest = "Contest", Close = "Close";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReviewDecision(Guid OperationId, string Action, List<Guid> EventIds, string Reason, Guid? ReferenceEventId = null);
public sealed record ReviewProduct(Guid ProductId, string? Name, string? Unit, decimal Quantity, long DeltaBase, long? TotalMinor);
public sealed record ReviewStep(int Step, string Action, Guid? ActorId, string? ActorName, string? Code, string? Reason,
    Guid? OperationId, Guid? ReferenceEventId, DateTimeOffset AtUtc);
// DeclaredAtUtc comes from the terminal and proves nothing. ReceivedAtUtc and OperatorChangedAtUtc are times of the server.
public sealed record ReviewItem(long Number, Guid EventId, string Kind, string State, string? Code, string? Explanation,
    Guid? OperatorId, string? OperatorName, DateTimeOffset? OperatorChangedAtUtc, Guid SourceDeviceId, bool FromActiveWriter, long Sequence,
    DateTimeOffset DeclaredAtUtc, DateTimeOffset ReceivedAtUtc, long? AmountMinor, string Currency, Guid? ShiftId, Guid? SaleId,
    List<ReviewProduct> Products, PaymentInput? Payment, RefundInput? Refund, Guid? DependsOnEventId, long Blocks, List<ReviewStep> History);
public sealed record ReviewPage(List<ReviewItem> Items, long? Next);
public sealed record ReviewHealth(long Open, long NeedDecision, long Blocked, long Contested, DateTimeOffset? OldestOpenUtc,
    DateTimeOffset? LastAcceptedUtc, long AcceptedEvents, long DecisionsTotal);
// One operation of this terminal and what the center really did with it.
public sealed record SyncOperation(Guid EventId, long Sequence, string Kind, DateTimeOffset RecordedAtUtc, string State, string? Code);
