using System.Collections.Concurrent;
using BuildingBlocks;
using Microsoft.Extensions.Options;

namespace PaymentService;

public sealed class PaymentEngine
{
    private readonly PaymentStore _store;
    private readonly SagaOptions _options;
    private readonly IPaymentProvider _provider;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _processingLocks = new();

    public PaymentEngine(
        PaymentStore store,
        IOptions<SagaOptions> options,
        IPaymentProvider provider,
        TimeProvider? timeProvider = null)
    {
        _store = store;
        _options = options.Value;
        _provider = provider;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<object> HandleProcessPaymentAsync(
        MessageEnvelope<ProcessPaymentPayload> envelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var now = _timeProvider.GetUtcNow();
        var key = !string.IsNullOrWhiteSpace(envelope.IdempotencyKey)
            ? envelope.IdempotencyKey!
            : $"pay:{envelope.SagaId}";

        if (_store.ByIdempotencyKey.TryGetValue(key, out var existing) &&
            !CanRetry(existing, envelope))
            return ToReplayOutcome(existing, now);

        var gate = _processingLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (_store.ByIdempotencyKey.TryGetValue(key, out existing) &&
                !CanRetry(existing, envelope))
                return ToReplayOutcome(existing, now);

            if (envelope.IsExpired(now))
            {
                var expired = new PaymentFailedEvent(
                    envelope.Payload.OrderId,
                    envelope.SagaId,
                    "ProcessPaymentCommand expired before execution (TTL exceeded).",
                    ErrorKind.Transient,
                    WasUnknownOutcome: false,
                    now);
                _store.Enqueue(SagaRoutingKeys.PaymentFailed, expired, now);
                return expired;
            }

            var result = await ProcessWithProviderAsync(envelope, key, cancellationToken);
            var transactionId = result.ExternalTransactionId ?? $"pending:{key}";
            var record = new PaymentRecord(
                envelope.Payload.OrderId,
                envelope.SagaId,
                key,
                transactionId,
                envelope.Payload.Amount,
                envelope.Payload.Currency,
                result.Status,
                result.ErrorKind,
                result.FailureReason,
                now,
                envelope.RetryCount);

            if (result.Status == PaymentStatus.Failed &&
                result.ErrorKind == ErrorKind.Transient &&
                !result.IsUnknownOutcome &&
                envelope.RetryCount < _options.MaxRetries)
            {
                var delay = ResilienceHelpers.ComputeBackoffWithJitter(
                    envelope.RetryCount,
                    _options.BaseDelayMs,
                    _options.MaxDelayMs);
                var retry = envelope with
                {
                    MessageId = Guid.NewGuid(),
                    CreatedAt = now,
                    ExpiresAt = now.AddSeconds(Math.Max(5, _options.DefaultCommandTtlSeconds)),
                    RetryCount = envelope.RetryCount + 1
                };
                _store.Save(
                    record,
                    SagaRoutingKeys.PaymentProcess,
                    retry,
                    now.Add(delay),
                    OutboxMessage.Create(
                        SagaRoutingKeys.SagaRetryScheduled,
                        new SagaRetryScheduledEvent(
                            envelope.Payload.OrderId,
                            envelope.SagaId,
                            "Payment",
                            retry.RetryCount,
                            _options.MaxRetries,
                            result.FailureReason ?? "Transient payment error.",
                            now),
                        now));
                return new PaymentFailedEvent(
                    envelope.Payload.OrderId,
                    envelope.SagaId,
                    result.FailureReason ?? "Transient payment error; retry scheduled.",
                    ErrorKind.Transient,
                    WasUnknownOutcome: false,
                    now);
            }

            switch (result.Status)
            {
                case PaymentStatus.Succeeded:
                {
                    var completed = new PaymentCompletedEvent(
                        envelope.Payload.OrderId,
                        envelope.SagaId,
                        transactionId,
                        now);
                    _store.Save(record, SagaRoutingKeys.PaymentCompleted, completed);
                    return completed;
                }
                case PaymentStatus.PendingReconciliation:
                {
                    var failed = new PaymentFailedEvent(
                        envelope.Payload.OrderId,
                        envelope.SagaId,
                        result.FailureReason ?? "Payment outcome is unknown; reconciliation required.",
                        result.ErrorKind ?? ErrorKind.Transient,
                        WasUnknownOutcome: true,
                        now);
                    _store.Save(record, SagaRoutingKeys.PaymentFailed, failed);
                    return failed;
                }
                case PaymentStatus.Cancelled:
                case PaymentStatus.Failed:
                {
                    var failed = new PaymentFailedEvent(
                        envelope.Payload.OrderId,
                        envelope.SagaId,
                        result.FailureReason ?? "Payment was declined.",
                        result.ErrorKind ?? ErrorKind.PermanentBusinessError,
                        WasUnknownOutcome: false,
                        now);
                    _store.Save(record, SagaRoutingKeys.PaymentFailed, failed);
                    return failed;
                }
                default:
                    throw new InvalidOperationException($"Unexpected provider status {result.Status}.");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<PaymentCancelledEvent> HandleCancelPaymentAsync(
        MessageEnvelope<CancelPaymentPayload> envelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var payload = envelope.Payload;
        var key = payload.PaymentIdempotencyKey;
        var gate = _processingLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var now = _timeProvider.GetUtcNow();
            if (envelope.IsExpired(now))
            {
                var expired = new PaymentCancelledEvent(
                    payload.OrderId,
                    envelope.SagaId,
                    Succeeded: false,
                    BestEffortAccepted: false,
                    "CancelPaymentCommand expired before execution.",
                    now);
                _store.Enqueue(SagaRoutingKeys.PaymentCancelled, expired, now);
                return expired;
            }

            if (!_store.ByIdempotencyKey.TryGetValue(key, out var existing))
            {
                var missing = new PaymentCancelledEvent(
                    payload.OrderId,
                    envelope.SagaId,
                    Succeeded: false,
                    BestEffortAccepted: payload.IsBestEffort,
                    $"No payment record for key '{key}'; cancellation outcome cannot be confirmed.",
                    now);
                _store.Enqueue(SagaRoutingKeys.PaymentCancelled, missing, now);
                return missing;
            }

            var cancelRequested = existing with
            {
                CancelRequested = true,
                ProcessedAt = now
            };
            _store.Save(cancelRequested);

            var providerResult = await GetCancellationResultAsync(
                cancelRequested,
                key,
                cancellationToken);
            var succeeded = providerResult.Status == PaymentStatus.Cancelled;
            var updated = cancelRequested with
            {
                ExternalTransactionId = providerResult.ExternalTransactionId ??
                                        cancelRequested.ExternalTransactionId,
                Status = succeeded ? PaymentStatus.Cancelled : cancelRequested.Status,
                ErrorKind = succeeded ? null : providerResult.ErrorKind,
                FailureReason = succeeded ? null : providerResult.FailureReason,
                ProcessedAt = _timeProvider.GetUtcNow()
            };
            var result = new PaymentCancelledEvent(
                payload.OrderId,
                envelope.SagaId,
                succeeded,
                payload.IsBestEffort,
                providerResult.FailureReason ??
                    $"Provider cancellation status: {providerResult.Status}.",
                updated.ProcessedAt);
            _store.Save(updated, SagaRoutingKeys.PaymentCancelled, result);
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task ReconcilePendingAsync(CancellationToken cancellationToken)
    {
        var pendingRecords = _store.ByIdempotencyKey.Values
            .Where(record => record.Status == PaymentStatus.PendingReconciliation)
            .ToArray();

        foreach (var candidate in pendingRecords)
        {
            var gate = _processingLocks.GetOrAdd(
                candidate.IdempotencyKey,
                _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken);
            try
            {
                if (!_store.ByIdempotencyKey.TryGetValue(candidate.IdempotencyKey, out var record) ||
                    record.Status != PaymentStatus.PendingReconciliation)
                    continue;

                var providerResult = await _provider.GetStatusAsync(
                    record.ExternalTransactionId,
                    record.IdempotencyKey,
                    record.Amount,
                    record.Currency,
                    cancellationToken);
                if (providerResult is null)
                    continue;

                if (record.CancelRequested)
                {
                    PaymentProviderResult cancellationResult;
                    if (providerResult.Status == PaymentStatus.Succeeded ||
                        (providerResult.Status == PaymentStatus.PendingReconciliation &&
                         !string.IsNullOrWhiteSpace(providerResult.ExternalTransactionId) &&
                         !providerResult.ExternalTransactionId.StartsWith(
                             "pending:",
                             StringComparison.Ordinal)))
                    {
                        cancellationResult = await _provider.CancelAsync(
                            providerResult.ExternalTransactionId ?? record.ExternalTransactionId,
                            $"cancel:{record.IdempotencyKey}",
                            cancellationToken);
                    }
                    else if (providerResult.Status is PaymentStatus.Failed or PaymentStatus.Cancelled)
                    {
                        cancellationResult = new PaymentProviderResult(
                            providerResult.ExternalTransactionId ?? record.ExternalTransactionId,
                            PaymentStatus.Cancelled,
                            null,
                            "Provider confirmed that no payment remains captured.");
                    }
                    else
                    {
                        continue;
                    }

                    if (providerResult.Status == PaymentStatus.PendingReconciliation)
                        continue;

                    if (cancellationResult.Status != PaymentStatus.Cancelled)
                        continue;

                    var cancelled = record with
                    {
                        ExternalTransactionId = cancellationResult.ExternalTransactionId ??
                                                providerResult.ExternalTransactionId ??
                                                record.ExternalTransactionId,
                        Status = PaymentStatus.Cancelled,
                        ErrorKind = null,
                        FailureReason = null,
                        ProcessedAt = _timeProvider.GetUtcNow()
                    };
                    _store.Save(
                        cancelled,
                        SagaRoutingKeys.PaymentCancelled,
                        new PaymentCancelledEvent(
                            record.OrderId,
                            record.SagaId,
                            Succeeded: true,
                            BestEffortAccepted: true,
                            cancellationResult.FailureReason ?? "Payment cancellation was confirmed during reconciliation.",
                            cancelled.ProcessedAt));
                    continue;
                }

                var updated = record with
                {
                    ExternalTransactionId = providerResult.ExternalTransactionId ?? record.ExternalTransactionId,
                    Status = providerResult.Status,
                    ErrorKind = providerResult.ErrorKind,
                    FailureReason = providerResult.FailureReason,
                    ProcessedAt = _timeProvider.GetUtcNow()
                };

                if (providerResult.Status == PaymentStatus.PendingReconciliation)
                {
                    _store.Save(updated);
                }
                else if (providerResult.Status == PaymentStatus.Succeeded)
                {
                    _store.Save(
                        updated,
                        SagaRoutingKeys.PaymentCompleted,
                        new PaymentCompletedEvent(
                            record.OrderId,
                            record.SagaId,
                            updated.ExternalTransactionId,
                            updated.ProcessedAt));
                }
                else
                {
                    _store.Save(
                        updated,
                        SagaRoutingKeys.PaymentFailed,
                        new PaymentFailedEvent(
                            record.OrderId,
                            record.SagaId,
                            providerResult.FailureReason ?? "Payment reconciliation confirmed failure.",
                            providerResult.ErrorKind ?? ErrorKind.PermanentBusinessError,
                            WasUnknownOutcome: false,
                            updated.ProcessedAt));
                }
            }
            finally
            {
                gate.Release();
            }
        }
    }

    public async Task<PaymentRecord?> ResolveReconciliationAsync(
        ResolvePaymentReconciliationRequest request,
        CancellationToken cancellationToken)
    {
        if (request.FinalStatus is not (
                PaymentStatus.Succeeded or
                PaymentStatus.Failed or
                PaymentStatus.Cancelled))
            throw new ArgumentException(
                "FinalStatus must be Succeeded, Failed, or Cancelled.",
                nameof(request));

        var gate = _processingLocks.GetOrAdd(
            request.IdempotencyKey,
            _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!_store.ByIdempotencyKey.TryGetValue(request.IdempotencyKey, out var record))
                return null;
            if (record.Status != PaymentStatus.PendingReconciliation)
                throw new InvalidOperationException(
                    "Only payments with PendingReconciliation status can be manually resolved.");
            if (record.CancelRequested && request.FinalStatus == PaymentStatus.Succeeded)
                throw new InvalidOperationException(
                    "Payment cancellation is pending; a successful payment must not be resolved as completed.");

            var now = _timeProvider.GetUtcNow();
            ErrorKind? resolvedError = request.FinalStatus == PaymentStatus.Failed
                ? ErrorKind.PermanentBusinessError
                : null;
            var updated = record with
            {
                Status = request.FinalStatus,
                ErrorKind = resolvedError,
                FailureReason = request.FinalStatus == PaymentStatus.Failed ? request.Note : null,
                ProcessedAt = now
            };

            switch (request.FinalStatus)
            {
                case PaymentStatus.Succeeded:
                    _store.Save(
                        updated,
                        SagaRoutingKeys.PaymentCompleted,
                        new PaymentCompletedEvent(
                            updated.OrderId,
                            updated.SagaId,
                            updated.ExternalTransactionId,
                            now));
                    break;
                case PaymentStatus.Failed:
                    _store.Save(
                        updated,
                        SagaRoutingKeys.PaymentFailed,
                        new PaymentFailedEvent(
                            updated.OrderId,
                            updated.SagaId,
                            request.Note ?? "Payment was marked failed during manual reconciliation.",
                            ErrorKind.PermanentBusinessError,
                            WasUnknownOutcome: false,
                            now));
                    break;
                case PaymentStatus.Cancelled:
                    _store.Save(
                        updated,
                        SagaRoutingKeys.PaymentCancelled,
                        new PaymentCancelledEvent(
                            updated.OrderId,
                            updated.SagaId,
                            Succeeded: true,
                            BestEffortAccepted: true,
                            request.Note ?? "Payment cancellation confirmed during manual reconciliation.",
                            now));
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Unsupported reconciliation status {request.FinalStatus}.");
            }

            return updated;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<PaymentProviderResult> ProcessWithProviderAsync(
        MessageEnvelope<ProcessPaymentPayload> envelope,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var payload = envelope.Payload;
        if (payload.SimulateUnknownOutcome)
        {
            return new PaymentProviderResult(
                $"pending:{idempotencyKey}",
                PaymentStatus.PendingReconciliation,
                ErrorKind.Transient,
                "PSP timeout / unknown outcome during authorization.",
                IsUnknownOutcome: true);
        }

        if (payload.SimulatePermanentBusinessError)
        {
            return new PaymentProviderResult(
                null,
                PaymentStatus.Failed,
                ErrorKind.PermanentBusinessError,
                "Card declined permanently by issuer.");
        }

        if (payload.SimulateFailure)
        {
            var backoff = ResilienceHelpers.ComputeBackoffWithJitter(
                envelope.RetryCount,
                _options.BaseDelayMs,
                _options.MaxDelayMs);
            return new PaymentProviderResult(
                null,
                PaymentStatus.Failed,
                ErrorKind.Transient,
                $"Transient PSP error (suggested backoff: {backoff.TotalMilliseconds:F0}ms).");
        }

        try
        {
            return await _provider.ProcessAsync(
                payload.Amount,
                payload.Currency,
                idempotencyKey,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException exception)
        {
            return new PaymentProviderResult(
                $"pending:{idempotencyKey}",
                PaymentStatus.PendingReconciliation,
                ErrorKind.Transient,
                $"Payment provider transport failed; result is unknown: {exception.Message}",
                IsUnknownOutcome: true);
        }
    }

    private async Task<PaymentProviderResult> GetCancellationResultAsync(
        PaymentRecord payment,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var cancellationKey = $"cancel:{idempotencyKey}";
        if (payment.ExternalTransactionId.StartsWith("pending:", StringComparison.Ordinal))
        {
            var inquiry = await _provider.GetStatusAsync(
                payment.ExternalTransactionId,
                payment.IdempotencyKey,
                payment.Amount,
                payment.Currency,
                cancellationToken);
            if (inquiry is null)
            {
                return new PaymentProviderResult(
                    payment.ExternalTransactionId,
                    PaymentStatus.PendingReconciliation,
                    ErrorKind.Transient,
                    "Payment status is still unknown; best-effort cancellation could not be confirmed.",
                    IsUnknownOutcome: true);
            }

            if (inquiry.Status is PaymentStatus.Failed or PaymentStatus.Cancelled)
            {
                return new PaymentProviderResult(
                    inquiry.ExternalTransactionId ?? payment.ExternalTransactionId,
                    PaymentStatus.Cancelled,
                    null,
                    "Provider confirmed that no payment remains captured.");
            }

            if (string.IsNullOrWhiteSpace(inquiry.ExternalTransactionId))
            {
                return inquiry;
            }

            return await _provider.CancelAsync(
                inquiry.ExternalTransactionId,
                cancellationKey,
                cancellationToken);
        }

        return await _provider.CancelAsync(
            payment.ExternalTransactionId,
            cancellationKey,
            cancellationToken);
    }

    private static bool CanRetry(
        PaymentRecord existing,
        MessageEnvelope<ProcessPaymentPayload> envelope) =>
        !existing.CancelRequested &&
        existing.Status == PaymentStatus.Failed &&
        existing.ErrorKind == ErrorKind.Transient &&
        envelope.RetryCount > existing.RetryCount;

    private static object ToReplayOutcome(PaymentRecord existing, DateTimeOffset now) =>
        existing.CancelRequested && existing.Status != PaymentStatus.Cancelled
            ? new PaymentFailedEvent(
                existing.OrderId,
                existing.SagaId,
                "Payment cancellation is in progress or requires reconciliation.",
                ErrorKind.Transient,
                WasUnknownOutcome: true,
                now)
            : existing.Status switch
        {
            PaymentStatus.Succeeded => new PaymentCompletedEvent(
                existing.OrderId,
                existing.SagaId,
                existing.ExternalTransactionId,
                existing.ProcessedAt),
            PaymentStatus.PendingReconciliation => new PaymentFailedEvent(
                existing.OrderId,
                existing.SagaId,
                existing.FailureReason ?? "PSP outcome still unknown; reconciliation required.",
                ErrorKind.Transient,
                WasUnknownOutcome: true,
                now),
            PaymentStatus.Cancelled => new PaymentCancelledEvent(
                existing.OrderId,
                existing.SagaId,
                Succeeded: true,
                BestEffortAccepted: true,
                "Payment cancellation was previously confirmed.",
                existing.ProcessedAt),
            _ => new PaymentFailedEvent(
                existing.OrderId,
                existing.SagaId,
                existing.FailureReason ?? "Idempotent replay of failed payment.",
                existing.ErrorKind ?? ErrorKind.Transient,
                WasUnknownOutcome: false,
                now)
        };
}
