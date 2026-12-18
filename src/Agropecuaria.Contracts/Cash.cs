using System.Text.Json.Serialization;

namespace Agropecuaria.Contracts;

// All amounts are integer GTQ centavos. References are short external receipt IDs only.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PaymentInput(long CashTenderedMinor, long CardMinor = 0, long TransferMinor = 0,
    string? CardReference = null, string? TransferReference = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OpenShiftRequest(Guid OperationId, [property: JsonRequired] long OpeningMinor);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CashCountRequest(Guid OperationId, Guid ShiftId, long ExpectedRevision,
    [property: JsonRequired] long CountedMinor, string? Reason = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CashMovementRequest(Guid OperationId, Guid ShiftId, long ExpectedRevision,
    string Direction, long AmountMinor, string Reason);

public sealed record CashCount(long CountedMinor, long DifferenceMinor, string? Reason);
public sealed record CashMovement(string Direction, long AmountMinor, string Reason);
public sealed record CashShift(Guid ShiftId, Guid CashierId, DateTimeOffset OpenedAtUtc, long OpeningMinor,
    long Revision, long SalesCount, long SalesMinor, long NetCashMinor, long ChangeMinor,
    long CardMinor, long TransferMinor, long DepositsMinor, long WithdrawalsMinor, long ExpectedMinor,
    DateTimeOffset? ClosedAtUtc = null, CashCount? Closing = null, long DiscountMinor = 0,
    long RefundedCashMinor = 0, long RefundedCardMinor = 0, long RefundedTransferMinor = 0);
public sealed record CashEntry(Guid OperationId, string Kind, Guid OperatorId, string Role, DateTimeOffset RecordedAtUtc,
    CashShift Shift, CashCount? Count = null, CashMovement? Movement = null,
    Guid? SaleId = null, PaymentInput? Payment = null, long? ChangeMinor = null, RefundRecord? Refund = null, int? DiscountLimitBasisPoints = null);
public sealed record CashHistory(bool Occupied, List<CashShift> Shifts);
