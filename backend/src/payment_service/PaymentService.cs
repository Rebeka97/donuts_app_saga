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
    DateTimeOffset ProcessedAt,
    int RetryCount = 0,
    bool CancelRequested = false)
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
                entity.ProcessedAt,
                entity.RetryCount,
                entity.CancelRequested);
        }
    }

    public void Save(
        PaymentRecord record,
        string? routingKey = null,
        object? message = null,
        DateTimeOffset? nextAttemptAt = null,
        OutboxMessageEntity? additionalMessage = null)
    {
        using var database = _dbContextFactory.CreateDbContext();
        using var transaction = database.Database.BeginTransaction();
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
        entity.RetryCount = record.RetryCount;
        entity.CancelRequested = record.CancelRequested;
        if (routingKey is not null && message is not null)
        {
            database.Set<OutboxMessageEntity>().Add(
                OutboxMessage.Create(routingKey, message, record.ProcessedAt, nextAttemptAt));
        }
        if (additionalMessage is not null)
            database.Set<OutboxMessageEntity>().Add(additionalMessage);

        database.SaveChanges();
        transaction.Commit();
        ByIdempotencyKey[record.IdempotencyKey] = record;
    }

    public void Enqueue(
        string routingKey,
        object message,
        DateTimeOffset now,
        DateTimeOffset? nextAttemptAt = null)
    {
        using var database = _dbContextFactory.CreateDbContext();
        using var transaction = database.Database.BeginTransaction();
        database.Set<OutboxMessageEntity>().Add(
            OutboxMessage.Create(routingKey, message, now, nextAttemptAt));
        database.SaveChanges();
        transaction.Commit();
    }
}