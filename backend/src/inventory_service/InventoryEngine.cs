using BuildingBlocks;
using Microsoft.Extensions.Options;

namespace InventoryService;

public sealed class InventoryEngine
{
    private readonly InventoryStore _store;
    private readonly SagaOptions _options;
    private readonly TimeProvider _timeProvider;

    public InventoryEngine(
        InventoryStore store,
        IOptions<SagaOptions> options,
        TimeProvider? timeProvider = null)
    {
        _store = store;
        _options = options.Value;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public object HandleReserveCommand(MessageEnvelope<ReserveInventoryPayload> envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var now = _timeProvider.GetUtcNow();

        // RQ-5: Command TTL check
        if (envelope.IsExpired(now))
        {
            var expired = new InventoryReservationFailedEvent(
                envelope.Payload.OrderId,
                envelope.SagaId,
                "ReserveInventoryCommand expired before execution (TTL exceeded).",
                ErrorKind.Transient,
                now);
            PersistChanges(
                routingKey: SagaRoutingKeys.InventoryReservationFailed,
                eventPayload: expired);
            return expired;
        }

        // RQ-6: Idempotency check
        if (!string.IsNullOrWhiteSpace(envelope.IdempotencyKey) &&
            _store.ProcessedCommands.TryGetValue(envelope.IdempotencyKey, out var cachedResult))
        {
            return cachedResult.Accepted
                ? new InventoryReservedEvent(envelope.Payload.OrderId, envelope.SagaId, now)
                : new InventoryReservationFailedEvent(
                    envelope.Payload.OrderId,
                    envelope.SagaId,
                    cachedResult.Reason ?? "Duplicate idempotent failure.",
                    cachedResult.ErrorKind ?? ErrorKind.Transient,
                    now);
        }

        lock (_store)
        {
            // Re-check idempotency under lock
            if (!string.IsNullOrWhiteSpace(envelope.IdempotencyKey) &&
                _store.ProcessedCommands.TryGetValue(envelope.IdempotencyKey, out cachedResult))
            {
                return cachedResult.Accepted
                    ? new InventoryReservedEvent(envelope.Payload.OrderId, envelope.SagaId, now)
                    : new InventoryReservationFailedEvent(
                        envelope.Payload.OrderId,
                        envelope.SagaId,
                        cachedResult.Reason ?? "Duplicate idempotent failure.",
                        cachedResult.ErrorKind ?? ErrorKind.Transient,
                        now);
            }

            foreach (var reqItem in envelope.Payload.Items)
            {
                if (!_store.Items.TryGetValue(reqItem.DonutId, out var stock))
                {
                    var fail = new StockMutationResult(
                        false,
                        "Rejected",
                        $"Unknown donut {reqItem.DonutId}.",
                        ErrorKind.PermanentBusinessError);
                    var failedEvent = new InventoryReservationFailedEvent(
                        envelope.Payload.OrderId,
                        envelope.SagaId,
                        fail.Reason!,
                        ErrorKind.PermanentBusinessError,
                        now);
                    PersistChanges(
                        envelope.IdempotencyKey,
                        fail,
                        routingKey: SagaRoutingKeys.InventoryReservationFailed,
                        eventPayload: failedEvent);
                    return failedEvent;
                }

                if (stock.SimulatePermanentFailure)
                {
                    var fail = new StockMutationResult(
                        false,
                        "Rejected",
                        $"Permanent business rule violation on donut '{stock.Name}'.",
                        ErrorKind.PermanentBusinessError);
                    var failedEvent = new InventoryReservationFailedEvent(
                        envelope.Payload.OrderId,
                        envelope.SagaId,
                        fail.Reason!,
                        ErrorKind.PermanentBusinessError,
                        now);
                    PersistChanges(
                        envelope.IdempotencyKey,
                        fail,
                        routingKey: SagaRoutingKeys.InventoryReservationFailed,
                        eventPayload: failedEvent);
                    return failedEvent;
                }

                if (stock.SimulateTransientFailure)
                {
                    var backoff = ResilienceHelpers.ComputeBackoffWithJitter(
                        envelope.RetryCount,
                        _options.BaseDelayMs,
                        _options.MaxDelayMs);

                    var retryCommand = envelope with
                    {
                        MessageId = Guid.NewGuid(),
                        CreatedAt = now,
                        ExpiresAt = now.AddSeconds(Math.Max(5, _options.DefaultCommandTtlSeconds)),
                        RetryCount = envelope.RetryCount + 1
                    };
                    var failedEvent = new InventoryReservationFailedEvent(
                        envelope.Payload.OrderId,
                        envelope.SagaId,
                        $"Transient stock lock/DB error on '{stock.Name}' (suggested backoff: {backoff.TotalMilliseconds:F0}ms).",
                        ErrorKind.Transient,
                        now);
                    if (envelope.RetryCount < _options.MaxRetries)
                    {
                        _store.PersistState(
                            SagaRoutingKeys.InventoryReserve,
                            retryCommand,
                            now.Add(backoff),
                            OutboxMessage.Create(
                                SagaRoutingKeys.SagaRetryScheduled,
                                new SagaRetryScheduledEvent(
                                    envelope.Payload.OrderId,
                                    envelope.SagaId,
                                    "Inventory",
                                    retryCommand.RetryCount,
                                    _options.MaxRetries,
                                    failedEvent.Reason,
                                    now),
                                now));
                    }
                    else
                    {
                        PersistChanges(
                            envelope.IdempotencyKey,
                            new StockMutationResult(false, "Rejected", failedEvent.Reason, ErrorKind.Transient),
                            routingKey: SagaRoutingKeys.InventoryReservationFailed,
                            eventPayload: failedEvent);
                    }

                    return failedEvent;
                }

                if (reqItem.Quantity <= 0 || stock.AvailableQuantity < reqItem.Quantity)
                {
                    var fail = new StockMutationResult(
                        false,
                        "Rejected",
                        $"Insufficient stock for '{stock.Name}': requested {reqItem.Quantity}, available {stock.AvailableQuantity}.",
                        ErrorKind.PermanentBusinessError);
                    var failedEvent = new InventoryReservationFailedEvent(
                        envelope.Payload.OrderId,
                        envelope.SagaId,
                        fail.Reason!,
                        ErrorKind.PermanentBusinessError,
                        now);
                    PersistChanges(
                        envelope.IdempotencyKey,
                        fail,
                        routingKey: SagaRoutingKeys.InventoryReservationFailed,
                        eventPayload: failedEvent);
                    return failedEvent;
                }
            }

            var previousStock = CaptureStock();
            foreach (var reqItem in envelope.Payload.Items)
            {
                var stock = _store.Items[reqItem.DonutId];
                stock.AvailableQuantity -= reqItem.Quantity;
                stock.ReservedQuantity += reqItem.Quantity;
            }

            var success = new StockMutationResult(true, "Reserved");
            var reservedEvent = new InventoryReservedEvent(
                envelope.Payload.OrderId,
                envelope.SagaId,
                now);
            PersistChanges(
                envelope.IdempotencyKey,
                success,
                () => RestoreStock(previousStock),
                SagaRoutingKeys.InventoryReserved,
                reservedEvent);
            return reservedEvent;
        }
    }

    public InventoryReleasedEvent HandleReleaseCommand(MessageEnvelope<ReleaseInventoryPayload> envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var now = _timeProvider.GetUtcNow();

        if (envelope.IsExpired(now))
        {
            var expired = new InventoryReleasedEvent(
                envelope.Payload.OrderId,
                envelope.SagaId,
                Succeeded: false,
                "ReleaseInventoryCommand expired before execution (TTL exceeded).",
                now);
            PersistChanges(
                routingKey: SagaRoutingKeys.InventoryReleased,
                eventPayload: expired);
            return expired;
        }

        var releaseKey = $"release-inv:{envelope.SagaId}";
        if (envelope.IdempotencyKey != releaseKey)
        {
            var invalid = new InventoryReleasedEvent(
                envelope.Payload.OrderId, envelope.SagaId, false,
                "Inventory release requires the Saga's canonical idempotency key.", now);
            PersistChanges(routingKey: SagaRoutingKeys.InventoryReleased, eventPayload: invalid);
            return invalid;
        }

        lock (_store)
        {
            if (_store.ProcessedCommands.TryGetValue(releaseKey, out var cached))
            {
                var replay = new InventoryReleasedEvent(
                    envelope.Payload.OrderId,
                    envelope.SagaId,
                    cached.Accepted,
                    $"Idempotent replay ({cached.Status}): {cached.Reason ?? "OK"}",
                    now);
                PersistChanges(routingKey: SagaRoutingKeys.InventoryReleased, eventPayload: replay);
                return replay;
            }

            if (!_store.ProcessedCommands.TryGetValue($"reserve-inv:{envelope.SagaId}", out var reservation) ||
                !reservation.Accepted || reservation.Status != "Reserved" ||
                envelope.Payload.Items.Count == 0 ||
                envelope.Payload.Items.Any(item => item.Quantity <= 0) ||
                envelope.Payload.Items.GroupBy(item => item.DonutId).Any(group =>
                    !_store.Items.TryGetValue(group.Key, out var stock) ||
                    stock.ReservedQuantity < group.Sum(item => (long)item.Quantity)))
            {
                var failed = new InventoryReleasedEvent(
                    envelope.Payload.OrderId, envelope.SagaId, false,
                    "The Saga's reservation could not be verified; inventory was not released.", now);
                PersistChanges(routingKey: SagaRoutingKeys.InventoryReleased, eventPayload: failed);
                return failed;
            }

            var previousStock = CaptureStock();
            foreach (var reqItem in envelope.Payload.Items)
            {
                var stock = _store.Items[reqItem.DonutId];
                stock.ReservedQuantity -= reqItem.Quantity;
                stock.AvailableQuantity += reqItem.Quantity;
            }

            var ok = new StockMutationResult(true, "Released", envelope.Payload.Reason);
            var releasedEvent = new InventoryReleasedEvent(
                envelope.Payload.OrderId,
                envelope.SagaId,
                true,
                $"Released reserved stock. Reason: {envelope.Payload.Reason}",
                now);
            PersistChanges(
                envelope.IdempotencyKey,
                ok,
                () => RestoreStock(previousStock),
                SagaRoutingKeys.InventoryReleased,
                releasedEvent);
            return releasedEvent;
        }
    }

    public bool TryConfigureSimulation(StockFaultSimulationRequest request, out DonutStockItem? updated)
    {
        updated = null;
        if (!_store.Items.TryGetValue(request.DonutId, out var stock))
            return false;

        lock (_store)
        {
            var previousState = (
                stock.AvailableQuantity,
                stock.SimulateTransientFailure,
                stock.SimulatePermanentFailure);
            stock.SimulateTransientFailure = request.SimulateTransientFailure;
            stock.SimulatePermanentFailure = request.SimulatePermanentFailure;
            if (request.SetAvailableQuantity.HasValue)
            {
                stock.AvailableQuantity = Math.Max(0, request.SetAvailableQuantity.Value);
            }

            PersistChanges(
                rollback: () =>
                {
                    stock.AvailableQuantity = previousState.AvailableQuantity;
                    stock.SimulateTransientFailure = previousState.SimulateTransientFailure;
                    stock.SimulatePermanentFailure = previousState.SimulatePermanentFailure;
                });
            updated = stock;
            return true;
        }
    }

    private Dictionary<Guid, (int Available, int Reserved)> CaptureStock() =>
        _store.Items.Values.ToDictionary(
            item => item.DonutId,
            item => (item.AvailableQuantity, item.ReservedQuantity));

    private void RestoreStock(Dictionary<Guid, (int Available, int Reserved)> snapshot)
    {
        foreach (var (donutId, quantities) in snapshot)
        {
            if (_store.Items.TryGetValue(donutId, out var item))
            {
                item.AvailableQuantity = quantities.Available;
                item.ReservedQuantity = quantities.Reserved;
            }
        }
    }

    private void PersistChanges(
        string? key = null,
        StockMutationResult? result = null,
        Action? rollback = null,
        string? routingKey = null,
        object? eventPayload = null,
        DateTimeOffset? nextAttemptAt = null)
    {
        StockMutationResult? previousResult = null;
        var hasPreviousResult = false;
        if (!string.IsNullOrWhiteSpace(key) &&
            _store.ProcessedCommands.TryGetValue(key, out var existingResult))
        {
            previousResult = existingResult;
            hasPreviousResult = true;
        }

        if (!string.IsNullOrWhiteSpace(key) && result is not null)
            _store.ProcessedCommands[key] = result;

        try
        {
            _store.PersistState(routingKey, eventPayload, nextAttemptAt);
        }
        catch
        {
            rollback?.Invoke();
            if (!string.IsNullOrWhiteSpace(key))
            {
                if (hasPreviousResult && previousResult is not null)
                    _store.ProcessedCommands[key] = previousResult;
                else
                    _store.ProcessedCommands.TryRemove(key, out _);
            }

            throw;
        }
    }
}