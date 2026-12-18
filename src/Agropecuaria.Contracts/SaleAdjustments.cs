using System.Text.Json.Serialization;

namespace Agropecuaria.Contracts;

// Public line numbers start at 1 and refer to the immutable receipt order.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DiscountValue(long AmountMinor = 0, int BasisPoints = 0);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LineDiscount(int LineNumber, DiscountValue Value);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DiscountPlan(string Reason, DiscountValue? Order = null, List<LineDiscount>? Lines = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record QuoteSaleRequest(List<SaleLineInput> Lines, DiscountPlan? Discount = null);
public sealed record PricedLine(int LineNumber, SaleLineSnapshot Item, long DiscountMinor, long NetMinor);
public sealed record SaleQuote(long GrossMinor, long DiscountMinor, long TotalMinor, List<PricedLine> Lines);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReturnItem(int LineNumber, string Unit, decimal Quantity, [property: JsonRequired] bool Restock);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RefundInput(long CashMinor, long CardMinor = 0, long TransferMinor = 0,
    string? CardReference = null, string? TransferReference = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SaleAdjustmentRequest(Guid OperationId, Guid ShiftId, long ExpectedRevision,
    string Reason, RefundInput Refund, List<ReturnItem>? Lines = null);
public sealed record RefundRecord(Guid OriginalSaleId, string Reason, RefundInput Amounts);
public sealed record AdjustmentLine(ReturnItem Item, Guid ProductId, long QuantityBase, long RefundMinor);
public sealed record SaleAdjustment(Guid SaleId, long TotalMinor, List<AdjustmentLine> Lines, CashEntry Cash);
public sealed record RefundBalance(long CashMinor, long CardMinor, long TransferMinor);
public sealed record ReturnQuote(long TotalMinor, List<AdjustmentLine> Lines, RefundBalance Available);
public sealed record SaleDetails(Guid SaleId, Guid ShiftId, Guid CashierId, Guid OperatorId, DateTimeOffset SoldAtUtc,
    SaleQuote Original, DiscountPlan? Discount, RefundBalance Available, bool Voided, List<SaleAdjustment> Adjustments);
