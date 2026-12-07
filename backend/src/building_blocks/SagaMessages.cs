namespace BuildingBlocks;

public static class SagaRoutingKeys
{
    public const string InventoryReserve = "inventory.reserve";
    public const string InventoryReserved = "inventory.reserved";
    public const string InventoryReservationFailed = "inventory.reserve.failed";
    public const string InventoryRelease = "inventory.release";
    public const string InventoryReleased = "inventory.released";
    public const string PaymentProcess = "payment.process";
    public const string PaymentCompleted = "payment.completed";
    public const string PaymentFailed = "payment.failed";
    public const string PaymentCancel = "payment.cancel";
    public const string PaymentCancelled = "payment.cancelled";
    public const string SagaRetryScheduled = "saga.retry-scheduled";
    public const string SagaNeedsAttention = "saga.needs-attention";
    public const string SagaInconsistent = "saga.inconsistent";
}

public sealed record MessageEnvelope<TPayload>(
    Guid MessageId,
    Guid SagaId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    string? IdempotencyKey,
    int RetryCount,
    TPayload Payload)
{
    public bool IsExpired(DateTimeOffset utcNow) =>
        ExpiresAt.HasValue && ExpiresAt.Value <= utcNow;
}

public sealed record ReserveInventoryPayload(
    Guid OrderId,
    IReadOnlyList<OrderItemDto> Items);

public sealed record ReleaseInventoryPayload(
    Guid OrderId,
    IReadOnlyList<OrderItemDto> Items,
    string Reason,
    bool IsBestEffort = false);

public sealed record ProcessPaymentPayload(
    Guid OrderId,
    decimal Amount,
    string Currency = "HUF",
    bool SimulateFailure = false,
    bool SimulateUnknownOutcome = false,
    bool SimulatePermanentBusinessError = false);

public sealed record CancelPaymentPayload(
    Guid OrderId,
    string PaymentIdempotencyKey,
    string Reason,
    bool IsBestEffort = true);

public sealed record OrderCreatedEvent(
    Guid OrderId,
    Guid SagaId,
    decimal TotalAmount,
    IReadOnlyList<OrderItemDto> Items,
    DateTimeOffset TimeoutAt,
    DateTimeOffset SagaExpiresAt);

public sealed record InventoryReservedEvent(
    Guid OrderId,
    Guid SagaId,
    DateTimeOffset OccurredAt);

public sealed record InventoryReservationFailedEvent(
    Guid OrderId,
    Guid SagaId,
    string Reason,
    ErrorKind ErrorKind,
    DateTimeOffset OccurredAt);

public sealed record InventoryReleasedEvent(
    Guid OrderId,
    Guid SagaId,
    bool Succeeded,
    string? Note,
    DateTimeOffset OccurredAt);

public sealed record PaymentCompletedEvent(
    Guid OrderId,
    Guid SagaId,
    string ExternalTransactionId,
    DateTimeOffset OccurredAt);

public sealed record PaymentFailedEvent(
    Guid OrderId,
    Guid SagaId,
    string Reason,
    ErrorKind ErrorKind,
    bool WasUnknownOutcome,
    DateTimeOffset OccurredAt);

public sealed record PaymentCancelledEvent(
    Guid OrderId,
    Guid SagaId,
    bool Succeeded,
    bool BestEffortAccepted,
    string? Note,
    DateTimeOffset OccurredAt);

public sealed record SagaRetryScheduledEvent(
    Guid OrderId,
    Guid SagaId,
    string Step,
    int Attempt,
    int MaxRetries,
    string Reason,
    DateTimeOffset OccurredAt);

public sealed record SagaNeedsAttentionEvent(
    Guid OrderId,
    Guid SagaId,
    SagaState PreviousState,
    string Reason,
    DateTimeOffset OccurredAt);

public sealed record SagaInconsistentEvent(
    Guid OrderId,
    Guid SagaId,
    SagaState CurrentTerminalState,
    string ConflictingEventType,
    string Details,
    DateTimeOffset OccurredAt);