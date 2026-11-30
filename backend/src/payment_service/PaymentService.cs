using System.Collections.Concurrent;
using BuildingBlocks;

namespace PaymentService;

public enum PaymentStatus
{
    Succeeded,
    Failed,
    PendingReconciliation,
    Cancelled
}

public sealed record PaymentRecord(
    Guid OrderId,
    Guid SagaId,
    string IdempotencyKey,
    string ExternalTransactionId,
    decimal Amount,
    string Currency,
    PaymentStatus Status,
    ErrorKind? ErrorKind,
    string? FailureReason,
    DateTimeOffset ProcessedAt)
{
    public PaymentStatus Status { get; set; } = Status;
}

public sealed record ResolvePaymentReconciliationRequest(
    string IdempotencyKey,
    PaymentStatus FinalStatus,
    string? Note = null);

public sealed class PaymentStore
{
    public ConcurrentDictionary<string, PaymentRecord> ByIdempotencyKey { get; } = new();
}