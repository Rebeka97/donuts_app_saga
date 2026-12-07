using BuildingBlocks;
using Microsoft.Extensions.Options;

namespace OrderService;

public sealed class OrderSagaEngine
{
    private readonly OrderSagaStore _store;
    private readonly SagaOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OrderSagaEngine> _logger;

    public OrderSagaEngine(
        OrderSagaStore store,
        IOptions<SagaOptions> options,
        ILogger<OrderSagaEngine> logger,
        TimeProvider? timeProvider = null)
    {
        _store = store;
        _options = options.Value;
        _logger = logger;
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
        if (!PaymentSimulations.IsValid(request.PaymentSimulation))
            throw new ArgumentException("Unknown payment simulation.", nameof(request));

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
            PaymentSimulation = request.PaymentSimulation,
            UpdatedAt = now,
            State = SagaState.OrderCreated
        };

        saga.AuditTrail.Add(new AuditLogEntry(
            now,
            nameof(OrderCreatedEvent),
            saga.State,
            $"Order created with total {request.TotalAmount:F2} and {saga.Items.Count} item(s)." +
            (saga.PaymentSimulation is null ? "" : $" Payment simulation: {saga.PaymentSimulation}.")));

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

        _store.Add(
            saga,
            OutboxMessage.Create(SagaRoutingKeys.InventoryReserve, reserveCommand, now));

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
            var command = new MessageEnvelope<ProcessPaymentPayload>(
                MessageId: Guid.NewGuid(),
                SagaId: saga.SagaId,
                CreatedAt: now,
                ExpiresAt: saga.StepTimeoutAt,
                IdempotencyKey: paymentKey,
                RetryCount: 0,
                Payload: CreatePaymentPayload(saga));
            _store.Save(
                saga,
                OutboxMessage.Create(SagaRoutingKeys.PaymentProcess, command, now));
            return command;
        }
    }

    public MessageEnvelope<ReleaseInventoryPayload>? HandleInventoryReservationFailed(InventoryReservationFailedEvent evt)
    {
        var now = _timeProvider.GetUtcNow();
        if (!_store.TryGetBySagaId(evt.SagaId, out var saga))
            return null;

        lock (saga)
        {
            if (saga.State == SagaState.Cancelled)
            {
                saga.AuditTrail.Add(new AuditLogEntry(
                    now,
                    nameof(InventoryReservationFailedEvent),
                    saga.State,
                    $"Ignored reservation failure after cancellation: {evt.Reason}"));
                _store.Save(saga);
                return null;
            }

            if (saga.IsTerminal)
            {
                RecordInconsistent(saga, nameof(InventoryReservationFailedEvent),
                    $"Received InventoryReservationFailedEvent in terminal state {saga.State}: {evt.Reason}", now);
                return null;
            }

            if (saga.State != SagaState.OrderCreated)
            {
                saga.AuditTrail.Add(new AuditLogEntry(
                    now,
                    nameof(InventoryReservationFailedEvent),
                    saga.State,
                    $"Ignored out-of-order inventory reservation failure in state {saga.State}: {evt.Reason}"));
                _store.Save(saga);
                return null;
            }

            saga.FailureReason = evt.Reason;
            saga.UpdatedAt = now;

            saga.State = SagaState.Cancelled;
            saga.AuditTrail.Add(new AuditLogEntry(
                now,
                nameof(InventoryReservationFailedEvent),
                saga.State,
                $"Inventory reservation failed ({evt.ErrorKind}): {evt.Reason}. Order cancelled."));
            _store.Save(saga);
            return null;
        }
    }

    public void HandlePaymentCompleted(PaymentCompletedEvent evt)
    {
        var now = _timeProvider.GetUtcNow();
        if (!_store.TryGetBySagaId(evt.SagaId, out var saga))
            return;

        lock (saga)
        {
            if (saga.State == SagaState.NeedsAttention)
            {
                RecordAttentionObservation(saga, nameof(PaymentCompletedEvent),
                    $"Payment reported successful (tx={evt.ExternalTransactionId}); operator review required.", now);
                return;
            }

            if (saga.IsTerminal)
            {
                RecordInconsistent(saga, nameof(PaymentCompletedEvent),
                    $"Received PaymentCompletedEvent (tx={evt.ExternalTransactionId}) in terminal state {saga.State}.", now);
                return;
            }

            if (saga.State != SagaState.InventoryReserved)
            {
                var previousState = saga.State;
                saga.State = SagaState.NeedsAttention;
                saga.ExternalTransactionId = evt.ExternalTransactionId;
                saga.FailureReason = $"Payment succeeded unexpectedly while Saga was in {previousState}.";
                saga.UpdatedAt = now;
                saga.AuditTrail.Add(new AuditLogEntry(
                    now, nameof(PaymentCompletedEvent), saga.State, saga.FailureReason));
                SaveNeedsAttention(
                    saga, previousState, nameof(PaymentCompletedEvent), saga.FailureReason, now);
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
            _store.ResolveIncidents(saga.SagaId, "Payment status was resolved successfully.", now);
        }
    }

    public MessageEnvelope<ReleaseInventoryPayload>? HandlePaymentFailed(PaymentFailedEvent evt)
    {
        var now = _timeProvider.GetUtcNow();
        if (!_store.TryGetBySagaId(evt.SagaId, out var saga))
            return null;

        lock (saga)
        {
            if (saga.State == SagaState.NeedsAttention)
            {
                RecordAttentionObservation(saga, nameof(PaymentFailedEvent),
                    $"Payment failure reported (unknownOutcome={evt.WasUnknownOutcome}): {evt.Reason}", now);
                return null;
            }

            if (saga.IsTerminal)
            {
                RecordInconsistent(saga, nameof(PaymentFailedEvent),
                    $"Received PaymentFailedEvent in terminal state {saga.State}: {evt.Reason}", now);
                return null;
            }

            if (saga.State != SagaState.InventoryReserved)
            {
                saga.AuditTrail.Add(new AuditLogEntry(
                    now, nameof(PaymentFailedEvent), saga.State,
                    $"Ignored out-of-order payment failure in state {saga.State}: {evt.Reason}"));
                _store.Save(saga);
                return null;
            }

            saga.FailureReason = evt.Reason;
            saga.UpdatedAt = now;

            if (evt.WasUnknownOutcome)
            {
                saga.State = SagaState.NeedsAttention;
                saga.AuditTrail.Add(new AuditLogEntry(
                    now,
                    nameof(PaymentFailedEvent),
                    saga.State,
                    $"Escalated to NeedsAttention (unknownOutcome={evt.WasUnknownOutcome}, kind={evt.ErrorKind}): {evt.Reason}"));
                SaveNeedsAttention(
                    saga,
                    SagaState.InventoryReserved,
                    nameof(PaymentFailedEvent),
                    evt.Reason,
                    now);
                return null;
            }

            saga.State = SagaState.InventoryReleased;
            saga.AuditTrail.Add(new AuditLogEntry(
                now,
                nameof(PaymentFailedEvent),
                saga.State,
                $"Payment failed: {evt.Reason}. Compensating inventory reservation."));
            var command = new MessageEnvelope<ReleaseInventoryPayload>(
                MessageId: Guid.NewGuid(),
                SagaId: saga.SagaId,
                CreatedAt: now,
                ExpiresAt: now.AddSeconds(Math.Max(15, _options.DefaultCommandTtlSeconds)),
                IdempotencyKey: $"release-inv:{saga.SagaId}",
                RetryCount: 0,
                Payload: new ReleaseInventoryPayload(saga.OrderId, saga.Items, evt.Reason, IsBestEffort: false));
            _store.Save(
                saga,
                OutboxMessage.Create(SagaRoutingKeys.InventoryRelease, command, now));
            return command;
        }
    }

    public MessageEnvelope<ReleaseInventoryPayload>? HandlePaymentCancelled(PaymentCancelledEvent evt)
    {
        var now = _timeProvider.GetUtcNow();
        if (!_store.TryGetBySagaId(evt.SagaId, out var saga))
            return null;

        lock (saga)
        {
            if (saga.State == SagaState.NeedsAttention)
            {
                RecordAttentionObservation(saga, nameof(PaymentCancelledEvent),
                    $"Payment cancellation result (succeeded={evt.Succeeded}): {evt.Note}", now);
                return null;
            }

            if (saga.IsTerminal)
            {
                RecordInconsistent(
                    saga,
                    nameof(PaymentCancelledEvent),
                    $"Received payment cancellation result in terminal state {saga.State}.",
                    now);
                return null;
            }

            if (!evt.Succeeded)
            {
                var previousState = saga.State;
                saga.State = SagaState.NeedsAttention;
                saga.FailureReason = evt.Note ?? "Best-effort payment cancellation did not succeed.";
                saga.UpdatedAt = now;
                saga.AuditTrail.Add(new AuditLogEntry(
                    now,
                    nameof(PaymentCancelledEvent),
                    saga.State,
                    $"Payment cancellation requires operator attention: {saga.FailureReason}"));
                SaveNeedsAttention(
                    saga,
                    previousState,
                    nameof(PaymentCancelledEvent),
                    saga.FailureReason,
                    now);
                return null;
            }

            if (saga.State != SagaState.InventoryReserved)
            {
                saga.AuditTrail.Add(new AuditLogEntry(
                    now,
                    nameof(PaymentCancelledEvent),
                    saga.State,
                    $"Payment cancellation confirmed while saga was in {saga.State}; no inventory release was started."));
                _store.Save(saga);
                return null;
            }

            saga.State = SagaState.InventoryReleased;
            saga.FailureReason = evt.Note ?? "Payment was cancelled.";
            saga.StepTimeoutAt = now.AddSeconds(Math.Max(5, _options.DefaultCommandTtlSeconds));
            saga.UpdatedAt = now;
            saga.AuditTrail.Add(new AuditLogEntry(
                now,
                nameof(PaymentCancelledEvent),
                saga.State,
                "Payment cancellation confirmed; releasing the inventory reservation."));
            var command = new MessageEnvelope<ReleaseInventoryPayload>(
                MessageId: Guid.NewGuid(),
                SagaId: saga.SagaId,
                CreatedAt: now,
                ExpiresAt: saga.StepTimeoutAt,
                IdempotencyKey: $"release-inv:{saga.SagaId}",
                RetryCount: 0,
                Payload: new ReleaseInventoryPayload(
                    saga.OrderId,
                    saga.Items,
                    saga.FailureReason,
                    IsBestEffort: true));
            _store.Save(
                saga,
                OutboxMessage.Create(SagaRoutingKeys.InventoryRelease, command, now));
            return command;
        }
    }

    public void HandleInventoryReleased(InventoryReleasedEvent evt)
    {
        var now = _timeProvider.GetUtcNow();
        if (!_store.TryGetBySagaId(evt.SagaId, out var saga))
            return;

        lock (saga)
        {
            if (saga.State == SagaState.NeedsAttention)
            {
                RecordAttentionObservation(saga, nameof(InventoryReleasedEvent),
                    $"Inventory release result (succeeded={evt.Succeeded}): {evt.Note}", now);
                return;
            }

            if (saga.State == SagaState.Cancelled && evt.Succeeded)
            {
                saga.AuditTrail.Add(new AuditLogEntry(
                    now,
                    nameof(InventoryReleasedEvent),
                    saga.State,
                    $"Ignored repeated successful inventory release: {evt.Note}"));
                _store.Save(saga);
                return;
            }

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

            if (!evt.Succeeded)
            {
                SaveNeedsAttention(
                    saga,
                    SagaState.InventoryReleased,
                    nameof(InventoryReleasedEvent),
                    evt.Note ?? "Inventory compensation failed.",
                    now);
            }
            else
            {
                _store.Save(saga);
                _store.ResolveIncidents(
                    saga.SagaId,
                    evt.Note ?? "Inventory compensation completed successfully.",
                    now);
            }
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

                if (expiredLifetime)
                {
                    var timedOutState = saga.State;
                    affectedCount++;
                    saga.UpdatedAt = now;
                    saga.FailureReason = "Saga exceeded maximum lifetime.";
                    saga.State = SagaState.NeedsAttention;
                    saga.AuditTrail.Add(new AuditLogEntry(
                        now,
                        "WatchdogLifetimeExpired",
                        saga.State,
                        "Saga exceeded MaxSagaLifetime; escalated to NeedsAttention."));
                    SaveNeedsAttention(
                        saga,
                        timedOutState,
                        "WatchdogLifetimeExpired",
                        saga.FailureReason,
                        now);
                    continue;
                }

                affectedCount++;
                var previousState = saga.State;
                var attempt = saga.RetryCount + 1;
                if (attempt > _options.MaxRetries)
                {
                    saga.FailureReason = $"Step timed out after {saga.RetryCount} retry attempt(s) in state {saga.State}.";
                    saga.State = SagaState.NeedsAttention;
                    saga.UpdatedAt = now;
                    saga.AuditTrail.Add(new AuditLogEntry(
                        now,
                        "WatchdogRetriesExhausted",
                        saga.State,
                        saga.FailureReason));
                    SaveNeedsAttention(
                        saga,
                        previousState,
                        "WatchdogRetriesExhausted",
                        saga.FailureReason,
                        now);
                    continue;
                }

                var delay = ResilienceHelpers.ComputeBackoffWithJitter(
                    saga.RetryCount,
                    _options.BaseDelayMs,
                    _options.MaxDelayMs);
                var nextAttemptAt = now.Add(delay);
                if (nextAttemptAt >= saga.SagaExpiresAt)
                    nextAttemptAt = saga.SagaExpiresAt;
                var nextTimeout = nextAttemptAt.AddSeconds(
                    Math.Max(5, _options.DefaultCommandTtlSeconds));
                if (nextTimeout >= saga.SagaExpiresAt)
                    nextTimeout = saga.SagaExpiresAt;
                saga.RetryCount = attempt;
                saga.StepTimeoutAt = nextTimeout;
                saga.UpdatedAt = now;
                saga.AuditTrail.Add(new AuditLogEntry(
                    now,
                    "WatchdogRetryScheduled",
                    saga.State,
                    $"Step timed out in {saga.State}; retry {attempt}/{_options.MaxRetries} scheduled."));

                var outboxMessage = CreateRecoveryCommand(saga, now, nextAttemptAt);
                if (outboxMessage is null)
                {
                    saga.State = SagaState.NeedsAttention;
                    saga.FailureReason = $"No automatic recovery is defined for timed-out state {previousState}.";
                    saga.UpdatedAt = now;
                    saga.AuditTrail.Add(new AuditLogEntry(
                        now,
                        "WatchdogRecoveryUnavailable",
                        saga.State,
                        saga.FailureReason));
                    SaveNeedsAttention(
                        saga,
                        previousState,
                        "WatchdogRecoveryUnavailable",
                        saga.FailureReason,
                        now);
                    continue;
                }

                _store.Save(saga, outboxMessage);
            }
        }

        return affectedCount;
    }

    public void HandleRetryScheduled(SagaRetryScheduledEvent evt)
    {
        if (!_store.TryGetBySagaId(evt.SagaId, out var saga))
            return;

        lock (saga)
        {
            saga.AuditTrail.Add(new AuditLogEntry(
                evt.OccurredAt,
                nameof(SagaRetryScheduledEvent),
                saga.State,
                $"{evt.Step} retry {evt.Attempt}/{evt.MaxRetries} scheduled: {evt.Reason}"));
            saga.UpdatedAt = _timeProvider.GetUtcNow();
            _store.Save(saga);
        }
    }

    public bool TryResolveAttention(Guid orderId, ResolveAttentionRequest request, out OrderSagaRecord? updated)
    {
        updated = null;
        if (!_store.TryGetByOrderId(orderId, out var saga))
            return false;

        if (request.TargetState is not (SagaState.Completed or SagaState.Cancelled or SagaState.Inconsistent or SagaState.InventoryReleased))
            throw new ArgumentException("TargetState must be Completed, Cancelled, Inconsistent, or InventoryReleased.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.OperatorNote))
            throw new ArgumentException("An operator note is required.", nameof(request));

        var now = _timeProvider.GetUtcNow();
        lock (saga)
        {
            if (saga.State is not (SagaState.NeedsAttention or SagaState.Inconsistent))
                throw new InvalidOperationException("Only a Saga requiring operator review can be resolved.");
            if (request.TargetState == SagaState.Cancelled &&
                (!request.PaymentNotChargedConfirmed || !request.NoInventoryReservationConfirmed))
                throw new ArgumentException("Confirm that payment was not charged and no inventory is reserved, or resume inventory compensation.", nameof(request));
            if (request.TargetState == SagaState.InventoryReleased &&
                (!request.PaymentNotChargedConfirmed || !request.InventoryReservationConfirmed))
                throw new ArgumentException("Confirm that payment was not charged and inventory was reserved before resuming compensation.", nameof(request));

            if (request.TargetState == SagaState.InventoryReleased)
            {
                saga.State = SagaState.InventoryReleased;
                saga.OperatorNote = request.OperatorNote;
                saga.FailureReason = request.OperatorNote;
                saga.RetryCount = 0;
                saga.StepTimeoutAt = now.AddSeconds(Math.Max(5, _options.DefaultCommandTtlSeconds));
                saga.SagaExpiresAt = now.AddSeconds(Math.Max(15, _options.MaxSagaLifetimeSeconds));
                saga.UpdatedAt = now;
                saga.AuditTrail.Add(new AuditLogEntry(
                    now,
                    "OperatorResumedCompensation",
                    saga.State,
                    $"Operator confirmed payment is not charged and resumed inventory release: {request.OperatorNote}"));
                var command = new MessageEnvelope<ReleaseInventoryPayload>(
                    Guid.NewGuid(),
                    saga.SagaId,
                    now,
                    saga.StepTimeoutAt,
                    $"release-inv:{saga.SagaId}",
                    0,
                    new ReleaseInventoryPayload(saga.OrderId, saga.Items, request.OperatorNote));
                _store.Save(saga, OutboxMessage.Create(SagaRoutingKeys.InventoryRelease, command, now));
                updated = saga;
                return true;
            }

            saga.State = request.TargetState;
            saga.OperatorNote = request.OperatorNote;
            saga.UpdatedAt = now;
            saga.AuditTrail.Add(new AuditLogEntry(
                now,
                "OperatorResolved",
                saga.State,
                $"Operator set state to {request.TargetState}: {request.OperatorNote}"));
            _store.Save(saga);
            _store.ResolveIncidents(saga.SagaId, request.OperatorNote, now);
            updated = saga;
            return true;
        }
    }

    private void RecordAttentionObservation(OrderSagaRecord saga, string eventType, string details, DateTimeOffset now)
    {
        saga.AuditTrail.Add(new AuditLogEntry(now, eventType, saga.State, details));
        saga.UpdatedAt = now;
        _store.Save(saga);
    }

    private void RecordInconsistent(OrderSagaRecord saga, string eventType, string details, DateTimeOffset now)
    {
        var terminalState = saga.State;
        saga.State = SagaState.Inconsistent;
        saga.UpdatedAt = now;
        saga.AuditTrail.Add(new AuditLogEntry(
            now,
            eventType,
            saga.State,
            $"INCONSISTENT: {details}"));
        _store.SaveWithIncident(
            saga,
            new OperatorIncidentEntity
            {
                IncidentId = Guid.NewGuid(),
                OrderId = saga.OrderId,
                SagaId = saga.SagaId,
                IncidentType = "InconsistentState",
                Details = details,
                CreatedAt = now
            },
            OutboxMessage.Create(
                SagaRoutingKeys.SagaInconsistent,
                new SagaInconsistentEvent(
                    saga.OrderId,
                    saga.SagaId,
                    terminalState,
                    eventType,
                    details,
                    now),
                now));
        _logger.LogCritical(
            "Saga {SagaId} for order {OrderId} is inconsistent after {EventType}: {Details}",
            saga.SagaId,
            saga.OrderId,
            eventType,
            details);
    }

    private void SaveNeedsAttention(
        OrderSagaRecord saga,
        SagaState previousState,
        string incidentType,
        string details,
        DateTimeOffset now)
    {
        var attentionEvent = OutboxMessage.Create(
            SagaRoutingKeys.SagaNeedsAttention,
            new SagaNeedsAttentionEvent(
                saga.OrderId,
                saga.SagaId,
                previousState,
                details,
                now),
            now);
        _store.SaveWithIncident(
            saga,
            new OperatorIncidentEntity
            {
                IncidentId = Guid.NewGuid(),
                OrderId = saga.OrderId,
                SagaId = saga.SagaId,
                IncidentType = incidentType,
                Details = details,
                CreatedAt = now
            },
            attentionEvent);
        _logger.LogWarning(
            "Saga {SagaId} for order {OrderId} needs operator attention ({IncidentType}): {Details}",
            saga.SagaId,
            saga.OrderId,
            incidentType,
            details);
    }

    private static OutboxMessageEntity? CreateRecoveryCommand(
        OrderSagaRecord saga,
        DateTimeOffset now,
        DateTimeOffset nextAttemptAt)
    {
        return saga.State switch
        {
            SagaState.OrderCreated => OutboxMessage.Create(
                SagaRoutingKeys.InventoryReserve,
                new MessageEnvelope<ReserveInventoryPayload>(
                    Guid.NewGuid(),
                    saga.SagaId,
                    now,
                    saga.StepTimeoutAt,
                    $"reserve-inv:{saga.SagaId}",
                    saga.RetryCount,
                    new ReserveInventoryPayload(saga.OrderId, saga.Items)),
                now,
                nextAttemptAt),
            SagaState.InventoryReserved => OutboxMessage.Create(
                SagaRoutingKeys.PaymentProcess,
                new MessageEnvelope<ProcessPaymentPayload>(
                    Guid.NewGuid(),
                    saga.SagaId,
                    now,
                    saga.StepTimeoutAt,
                    saga.PaymentIdempotencyKey ?? $"pay:{saga.SagaId}",
                    saga.RetryCount,
                    CreatePaymentPayload(saga)),
                now,
                nextAttemptAt),
            SagaState.InventoryReleased => OutboxMessage.Create(
                SagaRoutingKeys.InventoryRelease,
                new MessageEnvelope<ReleaseInventoryPayload>(
                    Guid.NewGuid(),
                    saga.SagaId,
                    now,
                    saga.StepTimeoutAt,
                    $"release-inv:{saga.SagaId}",
                    saga.RetryCount,
                    new ReleaseInventoryPayload(
                        saga.OrderId,
                        saga.Items,
                        saga.FailureReason ?? "Watchdog retry",
                        IsBestEffort: false)),
                now,
                nextAttemptAt),
            _ => null
        };
    }

    private static ProcessPaymentPayload CreatePaymentPayload(OrderSagaRecord saga) =>
        new(
            saga.OrderId,
            saga.TotalAmount,
            SimulateFailure: saga.PaymentSimulation == PaymentSimulations.TransientFailure,
            SimulateUnknownOutcome: saga.PaymentSimulation == PaymentSimulations.UnknownOutcome,
            SimulatePermanentBusinessError: saga.PaymentSimulation == PaymentSimulations.PermanentFailure);
}