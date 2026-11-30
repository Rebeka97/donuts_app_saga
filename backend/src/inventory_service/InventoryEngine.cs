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
            return new InventoryReservationFailedEvent(
                envelope.Payload.OrderId,
                envelope.SagaId,
                "ReserveInventoryCommand expired before execution (TTL exceeded).",
                ErrorKind.Transient,
                now);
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
                    RecordIdempotency(envelope.IdempotencyKey, fail);

                    return new InventoryReservationFailedEvent(
                        envelope.Payload.OrderId,
                        envelope.SagaId,
                        fail.Reason!,
                        ErrorKind.PermanentBusinessError,
                        now);
                }

                if (stock.SimulatePermanentFailure)
                {
                    var fail = new StockMutationResult(
                        false,
                        "Rejected",
                        $"Permanent business rule violation on donut '{stock.Name}'.",
                        ErrorKind.PermanentBusinessError);
                    RecordIdempotency(envelope.IdempotencyKey, fail);

                    return new InventoryReservationFailedEvent(
                        envelope.Payload.OrderId,
                        envelope.SagaId,
                        fail.Reason!,
                        ErrorKind.PermanentBusinessError,
                        now);
                }

                if (stock.SimulateTransientFailure)
                {
                    var backoff = ResilienceHelpers.ComputeBackoffWithJitter(
                        envelope.RetryCount,
                        _options.BaseDelayMs,
                        _options.MaxDelayMs);

                    return new InventoryReservationFailedEvent(
                        envelope.Payload.OrderId,
                        envelope.SagaId,
                        $"Transient stock lock/DB error on '{stock.Name}' (suggested backoff: {backoff.TotalMilliseconds:F0}ms).",
                        ErrorKind.Transient,
                        now);
                }

                if (reqItem.Quantity <= 0 || stock.AvailableQuantity < reqItem.Quantity)
                {
                    var fail = new StockMutationResult(
                        false,
                        "Rejected",
                        $"Insufficient stock for '{stock.Name}': requested {reqItem.Quantity}, available {stock.AvailableQuantity}.",
                        ErrorKind.PermanentBusinessError);
                    RecordIdempotency(envelope.IdempotencyKey, fail);

                    return new InventoryReservationFailedEvent(
                        envelope.Payload.OrderId,
                        envelope.SagaId,
                        fail.Reason!,
                        ErrorKind.PermanentBusinessError,
                        now);
                }
            }

            foreach (var reqItem in envelope.Payload.Items)
            {
                var stock = _store.Items[reqItem.DonutId];
                stock.AvailableQuantity -= reqItem.Quantity;
                stock.ReservedQuantity += reqItem.Quantity;
            }

            var success = new StockMutationResult(true, "Reserved");
            RecordIdempotency(envelope.IdempotencyKey, success);

            return new InventoryReservedEvent(
                envelope.Payload.OrderId,
                envelope.SagaId,
                now);
        }
    }

    public InventoryReleasedEvent HandleReleaseCommand(MessageEnvelope<ReleaseInventoryPayload> envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var now = _timeProvider.GetUtcNow();

        // RQ-6: Idempotency check for compensation
        if (!string.IsNullOrWhiteSpace(envelope.IdempotencyKey) &&
            _store.ProcessedCommands.TryGetValue(envelope.IdempotencyKey, out var cached))
        {
            return new InventoryReleasedEvent(
                envelope.Payload.OrderId,
                envelope.SagaId,
                cached.Accepted,
                $"Idempotent replay ({cached.Status}): {cached.Reason ?? "OK"}",
                now);
        }

        lock (_store)
        {
            if (!string.IsNullOrWhiteSpace(envelope.IdempotencyKey) &&
                _store.ProcessedCommands.TryGetValue(envelope.IdempotencyKey, out cached))
            {
                return new InventoryReleasedEvent(
                    envelope.Payload.OrderId,
                    envelope.SagaId,
                    cached.Accepted,
                    $"Idempotent replay ({cached.Status}): {cached.Reason ?? "OK"}",
                    now);
            }

            foreach (var reqItem in envelope.Payload.Items)
            {
                if (_store.Items.TryGetValue(reqItem.DonutId, out var stock))
                {
                    var toRelease = Math.Min(stock.ReservedQuantity, Math.Max(0, reqItem.Quantity));
                    stock.ReservedQuantity -= toRelease;
                    stock.AvailableQuantity += toRelease;
                }
            }

            var ok = new StockMutationResult(true, "Released", envelope.Payload.Reason);
            RecordIdempotency(envelope.IdempotencyKey, ok);

            return new InventoryReleasedEvent(
                envelope.Payload.OrderId,
                envelope.SagaId,
                true,
                $"Released reserved stock. Reason: {envelope.Payload.Reason}",
                now);
        }
    }

    public bool TryConfigureSimulation(StockFaultSimulationRequest request, out DonutStockItem? updated)
    {
        updated = null;
        if (!_store.Items.TryGetValue(request.DonutId, out var stock))
            return false;

        lock (_store)
        {
            stock.SimulateTransientFailure = request.SimulateTransientFailure;
            stock.SimulatePermanentFailure = request.SimulatePermanentFailure;
            if (request.SetAvailableQuantity.HasValue)
            {
                stock.AvailableQuantity = Math.Max(0, request.SetAvailableQuantity.Value);
            }

            updated = stock;
            return true;
        }
    }

    private void RecordIdempotency(string? key, StockMutationResult result)
    {
        if (!string.IsNullOrWhiteSpace(key))
        {
            _store.ProcessedCommands[key] = result;
        }
    }
}