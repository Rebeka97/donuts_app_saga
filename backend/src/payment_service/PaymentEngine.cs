using BuildingBlocks;
using Microsoft.Extensions.Options;

namespace PaymentService;

public sealed class PaymentEngine
{
    private readonly PaymentStore _store;
    private readonly SagaOptions _options;
    private readonly TimeProvider _timeProvider;

    public PaymentEngine(
        PaymentStore store,
        IOptions<SagaOptions> options,
        TimeProvider? timeProvider = null)
    {
        _store = store;
        _options = options.Value;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public object HandleProcessPayment(MessageEnvelope<ProcessPaymentPayload> envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var now = _timeProvider.GetUtcNow();

        // RQ-5: TTL check before charging
        if (envelope.IsExpired(now))
        {
            return new PaymentFailedEvent(
                envelope.Payload.OrderId,
                envelope.SagaId,
                "ProcessPaymentCommand expired before execution (TTL exceeded).",
                ErrorKind.Transient,
                WasUnknownOutcome: false,
                now);
        }

        var key = !string.IsNullOrWhiteSpace(envelope.IdempotencyKey)
            ? envelope.IdempotencyKey!
            : $"pay:{envelope.SagaId}";

        // RQ-6: Idempotent replay if already processed
        if (_store.ByIdempotencyKey.TryGetValue(key, out var existing))
        {
            return existing.Status switch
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
                _ => new PaymentFailedEvent(
                    existing.OrderId,
                    existing.SagaId,
                    existing.FailureReason ?? "Idempotent replay of failed payment.",
                    existing.ErrorKind ?? ErrorKind.Transient,
                    WasUnknownOutcome: false,
                    now)
            };
        }

        lock (_store)
        {
            if (_store.ByIdempotencyKey.TryGetValue(key, out existing))
            {
                return existing.Status == PaymentStatus.Succeeded
                    ? new PaymentCompletedEvent(existing.OrderId, existing.SagaId, existing.ExternalTransactionId, existing.ProcessedAt)
                    : new PaymentFailedEvent(
                        existing.OrderId,
                        existing.SagaId,
                        existing.FailureReason ?? "Idempotent replay of non-succeeded payment.",
                        existing.ErrorKind ?? ErrorKind.Transient,
                        WasUnknownOutcome: existing.Status == PaymentStatus.PendingReconciliation,
                        now);
            }

            var payload = envelope.Payload;
            var txId = $"psp_tx_{Guid.NewGuid():N}"[..18];

            if (payload.SimulateUnknownOutcome)
            {
                var record = new PaymentRecord(
                    payload.OrderId,
                    envelope.SagaId,
                    key,
                    txId,
                    payload.Amount,
                    payload.Currency,
                    PaymentStatus.PendingReconciliation,
                    ErrorKind.Transient,
                    "PSP timeout / unknown outcome during authorization.",
                    now);
                _store.Save(record);

                return new PaymentFailedEvent(
                    payload.OrderId,
                    envelope.SagaId,
                    record.FailureReason!,
                    ErrorKind.Transient,
                    WasUnknownOutcome: true,
                    now);
            }

            if (payload.SimulatePermanentBusinessError)
            {
                var record = new PaymentRecord(
                    payload.OrderId,
                    envelope.SagaId,
                    key,
                    txId,
                    payload.Amount,
                    payload.Currency,
                    PaymentStatus.Failed,
                    ErrorKind.PermanentBusinessError,
                    "Card declined permanently by issuer.",
                    now);
                _store.Save(record);

                return new PaymentFailedEvent(
                    payload.OrderId,
                    envelope.SagaId,
                    record.FailureReason!,
                    ErrorKind.PermanentBusinessError,
                    WasUnknownOutcome: false,
                    now);
            }

            if (payload.SimulateFailure)
            {
                var backoff = ResilienceHelpers.ComputeBackoffWithJitter(
                    envelope.RetryCount,
                    _options.BaseDelayMs,
                    _options.MaxDelayMs);

                var record = new PaymentRecord(
                    payload.OrderId,
                    envelope.SagaId,
                    key,
                    txId,
                    payload.Amount,
                    payload.Currency,
                    PaymentStatus.Failed,
                    ErrorKind.Transient,
                    $"Transient PSP error (suggested backoff: {backoff.TotalMilliseconds:F0}ms).",
                    now);
                _store.Save(record);

                return new PaymentFailedEvent(
                    payload.OrderId,
                    envelope.SagaId,
                    record.FailureReason!,
                    ErrorKind.Transient,
                    WasUnknownOutcome: false,
                    now);
            }

            var completed = new PaymentRecord(
                payload.OrderId,
                envelope.SagaId,
                key,
                txId,
                payload.Amount,
                payload.Currency,
                PaymentStatus.Succeeded,
                null,
                null,
                now);
            _store.Save(completed);

            return new PaymentCompletedEvent(
                payload.OrderId,
                envelope.SagaId,
                txId,
                now);
        }
    }

    public PaymentCancelledEvent HandleCancelPayment(MessageEnvelope<CancelPaymentPayload> envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var now = _timeProvider.GetUtcNow();
        var payload = envelope.Payload;

        if (_store.ByIdempotencyKey.TryGetValue(payload.PaymentIdempotencyKey, out var existing))
        {
            lock (_store)
            {
                existing = existing with { Status = PaymentStatus.Cancelled };
                _store.Save(existing);
            }

            return new PaymentCancelledEvent(
                payload.OrderId,
                envelope.SagaId,
                Succeeded: true,
                BestEffortAccepted: payload.IsBestEffort,
                $"Cancelled payment transaction {existing.ExternalTransactionId}. Reason: {payload.Reason}",
                now);
        }

        return new PaymentCancelledEvent(
            payload.OrderId,
            envelope.SagaId,
            Succeeded: payload.IsBestEffort,
            BestEffortAccepted: payload.IsBestEffort,
            $"No prior payment record for key '{payload.PaymentIdempotencyKey}'; recorded best-effort cancellation.",
            now);
    }

    public bool TryResolveReconciliation(ResolvePaymentReconciliationRequest request, out PaymentRecord? updated)
    {
        updated = null;
        if (!_store.ByIdempotencyKey.TryGetValue(request.IdempotencyKey, out var record))
            return false;

        lock (_store)
        {
            updated = record with { Status = request.FinalStatus };
            _store.Save(updated);
            return true;
        }
    }
}