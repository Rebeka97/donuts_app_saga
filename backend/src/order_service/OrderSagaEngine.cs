using BuildingBlocks;
using Microsoft.Extensions.Options;

namespace OrderService;

public sealed class OrderSagaEngine
{
    private readonly OrderSagaStore _store;
    private readonly SagaOptions _options;
    private readonly TimeProvider _timeProvider;

    public OrderSagaEngine(
        OrderSagaStore store,
        IOptions<SagaOptions> options,
        TimeProvider? timeProvider = null)
    {
        _store = store;
        _options = options.Value;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public (OrderSagaRecord Saga, OrderCreatedEvent CreatedEvent, MessageEnvelope<ReserveInventoryPayload> ReserveCommand)
        CreateOrder(CreateOrderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Items is null || request.Items.Count == 0)
            throw new ArgumentException("Order must contain at least one item.", nameof(request));
        if (request.TotalAmount <= 0)
            throw new ArgumentException("TotalAmount must be greater than zero.", nameof(request));

        var now = _timeProvider.GetUtcNow();
        var orderId = Guid.NewGuid();
        var sagaId = Guid.NewGuid();
        var stepTimeout = now.AddSeconds(Math.Max(5, _options.DefaultCommandTtlSeconds));
        var sagaExpires = now.AddSeconds(Math.Max(15, _options.MaxSagaLifetimeSeconds));

        var saga = new OrderSagaRecord
        {
            OrderId = orderId,
            SagaId = sagaId,
            TotalAmount = request.TotalAmount,
            Items = request.Items.ToArray(),
            CreatedAt = now,
            StepTimeoutAt = stepTimeout,
            SagaExpiresAt = sagaExpires,
            UpdatedAt = now,
            State = SagaState.OrderCreated
        };

        saga.AuditTrail.Add(new AuditLogEntry(
            now,
            nameof(OrderCreatedEvent),
            saga.State,
            $"Order created with total {request.TotalAmount:F2} and {saga.Items.Count} item(s)."));

        _store.Add(saga);

        var createdEvent = new OrderCreatedEvent(
            orderId,
            sagaId,
            request.TotalAmount,
            saga.Items,
            stepTimeout,
            sagaExpires);

        var reserveCommand = new MessageEnvelope<ReserveInventoryPayload>(
            MessageId: Guid.NewGuid(),
            SagaId: sagaId,
            CreatedAt: now,
            ExpiresAt: stepTimeout,
            IdempotencyKey: $"reserve-inv:{sagaId}",
            RetryCount: 0,
            Payload: new ReserveInventoryPayload(orderId, saga.Items));

        return (saga, createdEvent, reserveCommand);
    }

    public MessageEnvelope<ProcessPaymentPayload>? HandleInventoryReserved(InventoryReservedEvent evt)
    {
        var now = _timeProvider.GetUtcNow();
        if (!_store.TryGetBySagaId(evt.SagaId, out var saga))
            return null;

        lock (saga)
        {
            if (saga.IsTerminal)
            {
                RecordInconsistent(saga, nameof(InventoryReservedEvent),
                    $"Received InventoryReservedEvent in terminal state {saga.State}.", now);
                return null;
            }

            if (saga.State != SagaState.OrderCreated)
            {
                saga.AuditTrail.Add(new AuditLogEntry(
                    now,
                    nameof(InventoryReservedEvent),
                    saga.State,
                    $"Ignored duplicate or out-of-order InventoryReservedEvent in state {saga.State}."));
                _store.Save(saga);
                return null;
            }

            saga.State = SagaState.InventoryReserved;
            saga.StepTimeoutAt = now.AddSeconds(Math.Max(5, _options.DefaultCommandTtlSeconds));
            saga.UpdatedAt = now;
            saga.AuditTrail.Add(new AuditLogEntry(
                now,
                nameof(InventoryReservedEvent),
                saga.State,
                "Inventory reserved; dispatching payment command."));

            var paymentKey = $"pay:{saga.SagaId}";
            saga.PaymentIdempotencyKey = paymentKey;
            _store.Save(saga);

            return new MessageEnvelope<ProcessPaymentPayload>(
                MessageId: Guid.NewGuid(),
                SagaId: saga.SagaId,
                CreatedAt: now,
                ExpiresAt: saga.StepTimeoutAt,
                IdempotencyKey: paymentKey,
                RetryCount: 0,
                Payload: new ProcessPaymentPayload(saga.OrderId, saga.TotalAmount));
        }
    }

    public MessageEnvelope<ReleaseInventoryPayload>? HandleInventoryReservationFailed(InventoryReservationFailedEvent evt)
    {
        var now = _timeProvider.GetUtcNow();
        if (!_store.TryGetBySagaId(evt.SagaId, out var saga))
            return null;

        lock (saga)
        {
            if (saga.IsTerminal)
            {
                RecordInconsistent(saga, nameof(InventoryReservationFailedEvent),
                    $"Received InventoryReservationFailedEvent in terminal state {saga.State}: {evt.Reason}", now);
                return null;
            }

            saga.FailureReason = evt.Reason;
            saga.UpdatedAt = now;

            if (evt.ErrorKind == ErrorKind.PermanentBusinessError)
            {
                saga.State = SagaState.Cancelled;
                saga.AuditTrail.Add(new AuditLogEntry(
                    now,
                    nameof(InventoryReservationFailedEvent),
                    saga.State,
                    $"Permanent business failure during inventory reservation: {evt.Reason}"));
                _store.Save(saga);
                return null;
            }

            saga.State = SagaState.Cancelled;
            saga.AuditTrail.Add(new AuditLogEntry(
                now,
                nameof(InventoryReservationFailedEvent),
                saga.State,
                $"Inventory reservation failed ({evt.ErrorKind}): {evt.Reason}. Order cancelled."));
            _store.Save(saga);

            return new MessageEnvelope<ReleaseInventoryPayload>(
                MessageId: Guid.NewGuid(),
                SagaId: saga.SagaId,
                CreatedAt: now,
                ExpiresAt: now.AddSeconds(Math.Max(10, _options.DefaultCommandTtlSeconds)),
                IdempotencyKey: $"release-inv:{saga.SagaId}",
                RetryCount: 0,
                Payload: new ReleaseInventoryPayload(saga.OrderId, saga.Items, evt.Reason, IsBestEffort: true));
        }
    }

    public void HandlePaymentCompleted(PaymentCompletedEvent evt)
    {
        var now = _timeProvider.GetUtcNow();
        if (!_store.TryGetBySagaId(evt.SagaId, out var saga))
            return;

        lock (saga)
        {
            if (saga.IsTerminal)
            {
                RecordInconsistent(saga, nameof(PaymentCompletedEvent),
                    $"Received PaymentCompletedEvent (tx={evt.ExternalTransactionId}) in terminal state {saga.State}.", now);
                return;
            }

            saga.ExternalTransactionId = evt.ExternalTransactionId;
            saga.State = SagaState.Completed;
            saga.UpdatedAt = now;
            saga.AuditTrail.Add(new AuditLogEntry(
                now,
                nameof(PaymentCompletedEvent),
                saga.State,
                $"Payment succeeded (tx={evt.ExternalTransactionId}); saga completed."));
            _store.Save(saga);
        }
    }

    public MessageEnvelope<ReleaseInventoryPayload>? HandlePaymentFailed(PaymentFailedEvent evt)
    {
        var now = _timeProvider.GetUtcNow();
        if (!_store.TryGetBySagaId(evt.SagaId, out var saga))
            return null;

        lock (saga)
        {
            if (saga.IsTerminal)
            {
                RecordInconsistent(saga, nameof(PaymentFailedEvent),
                    $"Received PaymentFailedEvent in terminal state {saga.State}: {evt.Reason}", now);
                return null;
            }

            saga.FailureReason = evt.Reason;
            saga.UpdatedAt = now;

            if (evt.WasUnknownOutcome || evt.ErrorKind == ErrorKind.PermanentBusinessError)
            {
                saga.State = SagaState.NeedsAttention;
                saga.AuditTrail.Add(new AuditLogEntry(
                    now,
                    nameof(PaymentFailedEvent),
                    saga.State,
                    $"Escalated to NeedsAttention (unknownOutcome={evt.WasUnknownOutcome}, kind={evt.ErrorKind}): {evt.Reason}"));
                _store.Save(saga);
                return null;
            }

            saga.State = SagaState.InventoryReleased;
            saga.AuditTrail.Add(new AuditLogEntry(
                now,
                nameof(PaymentFailedEvent),
                saga.State,
                $"Payment failed: {evt.Reason}. Compensating inventory reservation."));
            _store.Save(saga);

            return new MessageEnvelope<ReleaseInventoryPayload>(
                MessageId: Guid.NewGuid(),
                SagaId: saga.SagaId,
                CreatedAt: now,
                ExpiresAt: now.AddSeconds(Math.Max(15, _options.DefaultCommandTtlSeconds)),
                IdempotencyKey: $"release-inv:{saga.SagaId}",
                RetryCount: 0,
                Payload: new ReleaseInventoryPayload(saga.OrderId, saga.Items, evt.Reason, IsBestEffort: false));
        }
    }

    public void HandleInventoryReleased(InventoryReleasedEvent evt)
    {
        var now = _timeProvider.GetUtcNow();
        if (!_store.TryGetBySagaId(evt.SagaId, out var saga))
            return;

        lock (saga)
        {
            if (saga.IsTerminal)
            {
                RecordInconsistent(saga, nameof(InventoryReleasedEvent),
                    $"Received InventoryReleasedEvent in terminal state {saga.State}.", now);
                return;
            }

            saga.UpdatedAt = now;

            if (evt.Succeeded)
            {
                saga.State = SagaState.Cancelled;
                saga.AuditTrail.Add(new AuditLogEntry(
                    now,
                    nameof(InventoryReleasedEvent),
                    saga.State,
                    $"Inventory released; saga cancelled. Note: {evt.Note}"));
            }
            else
            {
                saga.State = SagaState.NeedsAttention;
                saga.AuditTrail.Add(new AuditLogEntry(
                    now,
                    nameof(InventoryReleasedEvent),
                    saga.State,
                    $"Inventory release failed; requires operator attention. Note: {evt.Note}"));
            }

            _store.Save(saga);
        }
    }

    public int RunWatchdogSweep()
    {
        var now = _timeProvider.GetUtcNow();
        var affectedCount = 0;

        foreach (var saga in _store.SagasByOrderId.Values)
        {
            lock (saga)
            {
                if (saga.IsTerminal || saga.State == SagaState.NeedsAttention)
                    continue;

                var expiredLifetime = now >= saga.SagaExpiresAt;
                var expiredStep = now >= saga.StepTimeoutAt;

                if (!expiredLifetime && !expiredStep)
                    continue;

                affectedCount++;
                saga.UpdatedAt = now;

                if (expiredLifetime)
                {
                    saga.FailureReason = "Saga exceeded maximum lifetime.";
                    saga.State = SagaState.NeedsAttention;
                    saga.AuditTrail.Add(new AuditLogEntry(
                        now,
                        "WatchdogLifetimeExpired",
                        saga.State,
                        "Saga exceeded MaxSagaLifetime; escalated to NeedsAttention."));
                    _store.Save(saga);
                    continue;
                }

                saga.FailureReason = $"Step timed out in state {saga.State}.";
                saga.State = saga.State == SagaState.InventoryReserved
                    ? SagaState.InventoryReleased
                    : SagaState.Cancelled;

                saga.AuditTrail.Add(new AuditLogEntry(
                    now,
                    "WatchdogStepTimeout",
                    saga.State,
                    $"Watchdog triggered timeout handling; transitioned to {saga.State}."));
                _store.Save(saga);
            }
        }

        return affectedCount;
    }

    public bool TryResolveAttention(Guid orderId, ResolveAttentionRequest request, out OrderSagaRecord? updated)
    {
        updated = null;
        if (!_store.TryGetByOrderId(orderId, out var saga))
            return false;

        if (request.TargetState is not (SagaState.Completed or SagaState.Cancelled or SagaState.Inconsistent))
            throw new ArgumentException("TargetState must be Completed, Cancelled, or Inconsistent.", nameof(request));

        var now = _timeProvider.GetUtcNow();
        lock (saga)
        {
            saga.State = request.TargetState;
            saga.OperatorNote = request.OperatorNote;
            saga.UpdatedAt = now;
            saga.AuditTrail.Add(new AuditLogEntry(
                now,
                "OperatorResolved",
                saga.State,
                $"Operator set state to {request.TargetState}: {request.OperatorNote}"));
            _store.Save(saga);
            updated = saga;
            return true;
        }
    }

    private void RecordInconsistent(OrderSagaRecord saga, string eventType, string details, DateTimeOffset now)
    {
        saga.State = SagaState.Inconsistent;
        saga.UpdatedAt = now;
        saga.AuditTrail.Add(new AuditLogEntry(
            now,
            eventType,
            saga.State,
            $"INCONSISTENT: {details}"));
        _store.Save(saga);
    }
}