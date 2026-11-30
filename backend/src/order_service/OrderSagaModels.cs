using System.Collections.Concurrent;
using BuildingBlocks;

namespace OrderService;

public sealed record AuditLogEntry(
    DateTimeOffset OccurredAt,
    string EventType,
    SagaState? StateAfter,
    string Details);

public sealed class OrderSagaRecord
{
    public required Guid OrderId { get; init; }
    public required Guid SagaId { get; init; }
    public required decimal TotalAmount { get; init; }
    public required IReadOnlyList<OrderItemDto> Items { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset StepTimeoutAt { get; set; }
    public required DateTimeOffset SagaExpiresAt { get; init; }

    public SagaState State { get; set; } = SagaState.OrderCreated;
    public int RetryCount { get; set; }
    public string? PaymentIdempotencyKey { get; set; }
    public string? ExternalTransactionId { get; set; }
    public string? FailureReason { get; set; }
    public string? OperatorNote { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public List<AuditLogEntry> AuditTrail { get; } = [];

    public bool IsTerminal => State is
        SagaState.Completed or
        SagaState.Cancelled or
        SagaState.Inconsistent;
}

public sealed record CreateOrderRequest(
    decimal TotalAmount,
    IReadOnlyList<OrderItemDto> Items);

public sealed record ResolveAttentionRequest(
    SagaState TargetState,
    string OperatorNote);

public sealed class OrderSagaStore
{
    public ConcurrentDictionary<Guid, OrderSagaRecord> SagasByOrderId { get; } = new();
    public ConcurrentDictionary<Guid, Guid> OrderIdBySagaId { get; } = new();
    public ConcurrentDictionary<string, DateTimeOffset> ProcessedEventKeys { get; } = new();

    public bool TryGetByOrderId(Guid orderId, out OrderSagaRecord saga) =>
        SagasByOrderId.TryGetValue(orderId, out saga!);

    public bool TryGetBySagaId(Guid sagaId, out OrderSagaRecord saga)
    {
        saga = null!;
        return OrderIdBySagaId.TryGetValue(sagaId, out var orderId) &&
               SagasByOrderId.TryGetValue(orderId, out saga!);
    }
}