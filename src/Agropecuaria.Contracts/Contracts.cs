namespace Agropecuaria.Contracts;

// These DTOs contain no database or domain implementation dependencies.
public sealed record PriceInput(string Unit, long UnitPriceMinor);
public sealed record CreateProductRequest(Guid OperationId, Guid ProductId, string Name,
    string Dimension, string OpeningUnit, decimal OpeningQuantity, List<PriceInput> Prices, ProductDetails? Details = null);
public sealed record ProductView(Guid Id, string Name, string Dimension, string BaseUnit,
    long StockBase, List<PriceInput> Prices, ProductDetails? Details = null);
public sealed record SaleLineInput(Guid ProductId, string Unit, decimal Quantity);
[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateSaleRequest(Guid OperationId, List<SaleLineInput> Lines, Guid ShiftId, PaymentInput Payment, DiscountPlan? Discount = null);
public sealed record SaleResult(Guid SaleId, long TotalMinor, string Currency, DateTimeOffset RecordedAtUtc,
    Guid? ShiftId = null, long? ChangeMinor = null, long DiscountMinor = 0);
public sealed record SyncEnvelope(Guid EventId, Guid TenantId, Guid StoreId, Guid DeviceId,
    long Sequence, int SchemaVersion, string Kind, string Payload, DateTimeOffset CreatedAtUtc);
// Duplicate: the event was already in the books and nothing was applied again. Review: how a held event got there.
public sealed record SyncAcknowledgement(Guid EventId, bool Duplicate = false, string? Review = null);
public sealed record SyncStatus(string State, long PendingCount, DateTimeOffset? LastSuccessUtc,
    string? ErrorCode);
// ReviewCount: pending here and already kept by the center. FailedCycles restarts with every healthy cycle.
public sealed record SyncHealth(SyncStatus Status, long ReviewCount, DateTimeOffset? OldestPendingUtc, int FailedCycles);

// EmailCode is needed once for each authenticator of an administrator: a known password alone never activates one.
public sealed record LoginRequest(string Username, string Password, string? MfaCode = null, string? EmailCode = null);
public sealed record MfaCodeRequest(string Code);
// Shown once so the person can add it to an authenticator app. It is never stored on the terminal.
public sealed record MfaEnrollment(string Secret, string Uri);
public sealed record RecoveryRequest(string Email);
public sealed record RecoverPasswordRequest(string Email, string Code, string NewPassword, string? MfaCode = null);
public sealed record LoginResult(string AccessToken, DateTimeOffset ExpiresAtUtc, UserView User);
public sealed record UserView(Guid Id, string Username, string DisplayName, string Role, bool IsActive, bool MustChangePassword,
    int MaxDiscountBasisPoints = 0, long Version = 0);
public sealed record CreateUserRequest(string Username, string DisplayName, string Role, string TemporaryPassword, Guid? OperationId = null);
public sealed record CloudAuditView(long Sequence, string ActorUid, string Action, Guid? SubjectId, Guid? OperationId, DateTimeOffset AtUtc, string DetailsJson);
[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateUserRequest(string Role, [property: System.Text.Json.Serialization.JsonRequired] bool IsActive,
    int? MaxDiscountBasisPoints = null, long? ExpectedVersion = null);
public sealed record ResetPasswordRequest(string TemporaryPassword);
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);
public sealed record AuditView(long Sequence, Guid? ActorId, string Action, Guid? SubjectId, DateTimeOffset AtUtc);
public sealed record CloudAuthorizationRequest(Guid TenantId, Guid StoreId, Guid DeviceId);
public sealed record StoreAccess(Guid TenantId, Guid StoreId, string Role);
public sealed record CloudGrant(Guid TenantId, Guid StoreId, string PrincipalId, UserView User,
    long MembershipVersion, DateTimeOffset ValidatedAtUtc, DateTimeOffset OfflineUntilUtc);
