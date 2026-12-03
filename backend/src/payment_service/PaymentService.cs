using System.Collections.Concurrent;
using BuildingBlocks;
using Microsoft.EntityFrameworkCore;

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
    private readonly IDbContextFactory<PaymentDbContext> _dbContextFactory;

    public ConcurrentDictionary<string, PaymentRecord> ByIdempotencyKey { get; } = new();

    public PaymentStore(IDbContextFactory<PaymentDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;

        using var database = _dbContextFactory.CreateDbContext();
        foreach (var entity in database.Payments.AsNoTracking())
        {
            ByIdempotencyKey[entity.IdempotencyKey] = new PaymentRecord(
                entity.OrderId,
                entity.SagaId,
                entity.IdempotencyKey,
                entity.ExternalTransactionId,
                entity.Amount,
                entity.Currency,
                entity.Status,
                entity.ErrorKind,
                entity.FailureReason,
                entity.ProcessedAt);
        }
    }

    public void Save(PaymentRecord record)
    {
        using var database = _dbContextFactory.CreateDbContext();
        var entity = database.Payments.SingleOrDefault(
            payment => payment.IdempotencyKey == record.IdempotencyKey);

        if (entity is null)
        {
            entity = new PaymentRecordEntity
            {
                IdempotencyKey = record.IdempotencyKey
            };
            database.Payments.Add(entity);
        }

        entity.OrderId = record.OrderId;
        entity.SagaId = record.SagaId;
        entity.ExternalTransactionId = record.ExternalTransactionId;
        entity.Amount = record.Amount;
        entity.Currency = record.Currency;
        entity.Status = record.Status;
        entity.ErrorKind = record.ErrorKind;
        entity.FailureReason = record.FailureReason;
        entity.ProcessedAt = record.ProcessedAt;

        database.SaveChanges();
        ByIdempotencyKey[record.IdempotencyKey] = record;
    }
}