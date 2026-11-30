using System.Net.Http.Json;
using System.Text.Json;
using BuildingBlocks;
using Microsoft.Extensions.Options;

namespace OrderService;

public sealed class SagaOrchestrator
{
    private readonly OrderSagaEngine _engine;
    private readonly HttpClient _httpClient;
    private readonly ServiceEndpointsOptions _endpoints;
    private readonly SagaOptions _sagaOptions;
    private readonly ILogger<SagaOrchestrator> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public SagaOrchestrator(
        OrderSagaEngine engine,
        HttpClient httpClient,
        IOptions<ServiceEndpointsOptions> endpoints,
        IOptions<SagaOptions> sagaOptions,
        ILogger<SagaOrchestrator> logger)
    {
        _engine = engine;
        _httpClient = httpClient;
        _endpoints = endpoints.Value;
        _sagaOptions = sagaOptions.Value;
        _logger = logger;
    }

    public async Task<OrderSagaRecord> ExecuteOrderSagaAsync(
        CreateOrderRequest request,
        CancellationToken cancellationToken = default)
    {
        var (saga, _, reserveCommand) = _engine.CreateOrder(request);

        var reserveOutcome = await SendReserveCommandWithRetryAsync(reserveCommand, cancellationToken);

        switch (reserveOutcome)
        {
            case InventoryReservedEvent reservedEvt:
            {
                var paymentCommand = _engine.HandleInventoryReserved(reservedEvt);
                if (paymentCommand is null)
                    return saga;

                var paymentOutcome = await SendPaymentCommandWithRetryAsync(paymentCommand, cancellationToken);

                switch (paymentOutcome)
                {
                    case PaymentCompletedEvent completedEvt:
                        _engine.HandlePaymentCompleted(completedEvt);
                        break;

                    case PaymentFailedEvent failedEvt:
                        var releaseCommand = _engine.HandlePaymentFailed(failedEvt);
                        if (releaseCommand is not null)
                        {
                            var releasedEvt = await SendReleaseCommandAsync(releaseCommand, cancellationToken);
                            _engine.HandleInventoryReleased(releasedEvt);
                        }
                        break;
                }

                break;
            }

            case InventoryReservationFailedEvent failedReserveEvt:
            {
                var releaseCommand = _engine.HandleInventoryReservationFailed(failedReserveEvt);
                if (releaseCommand is not null)
                {
                    var releasedEvt = await SendReleaseCommandAsync(releaseCommand, cancellationToken);
                    _engine.HandleInventoryReleased(releasedEvt);
                }
                break;
            }
        }

        return saga;
    }

    private async Task<object> SendReserveCommandWithRetryAsync(
        MessageEnvelope<ReserveInventoryPayload> initialCommand,
        CancellationToken cancellationToken)
    {
        var currentCommand = initialCommand;

        for (var attempt = 0; ; attempt++)
        {
            var url = $"{_endpoints.InventoryServiceUrl.TrimEnd('/')}/inventory/commands/reserve";
            using var response = await _httpClient.PostAsJsonAsync(url, currentCommand, JsonOptions, cancellationToken);
            response.EnsureSuccessStatusCode();

            var doc = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, cancellationToken);

            if (!doc.TryGetProperty("reason", out _))
            {
                return doc.Deserialize<InventoryReservedEvent>(JsonOptions)!;
            }

            var failed = doc.Deserialize<InventoryReservationFailedEvent>(JsonOptions)!;
            if (failed.ErrorKind == ErrorKind.Transient && attempt < _sagaOptions.MaxRetries)
            {
                var delay = ResilienceHelpers.ComputeBackoffWithJitter(
                    attempt,
                    _sagaOptions.BaseDelayMs,
                    _sagaOptions.MaxDelayMs);

                _logger.LogWarning(
                    "Transient inventory reservation failure for Saga {SagaId} (attempt {Attempt}/{Max}). Retrying in {DelayMs}ms...",
                    currentCommand.SagaId, attempt + 1, _sagaOptions.MaxRetries, delay.TotalMilliseconds);

                await Task.Delay(delay, cancellationToken);
                currentCommand = currentCommand with
                {
                    MessageId = Guid.NewGuid(),
                    RetryCount = attempt + 1
                };
                continue;
            }

            return failed;
        }
    }

    private async Task<object> SendPaymentCommandWithRetryAsync(
        MessageEnvelope<ProcessPaymentPayload> initialCommand,
        CancellationToken cancellationToken)
    {
        var currentCommand = initialCommand;

        for (var attempt = 0; ; attempt++)
        {
            var url = $"{_endpoints.PaymentServiceUrl.TrimEnd('/')}/payments/commands/process";
            using var response = await _httpClient.PostAsJsonAsync(url, currentCommand, JsonOptions, cancellationToken);
            response.EnsureSuccessStatusCode();

            var doc = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, cancellationToken);

            if (doc.TryGetProperty("externalTransactionId", out _))
            {
                return doc.Deserialize<PaymentCompletedEvent>(JsonOptions)!;
            }

            var failed = doc.Deserialize<PaymentFailedEvent>(JsonOptions)!;
            if (!failed.WasUnknownOutcome &&
                failed.ErrorKind == ErrorKind.Transient &&
                attempt < _sagaOptions.MaxRetries)
            {
                var delay = ResilienceHelpers.ComputeBackoffWithJitter(
                    attempt,
                    _sagaOptions.BaseDelayMs,
                    _sagaOptions.MaxDelayMs);

                _logger.LogWarning(
                    "Transient payment failure for Saga {SagaId} (attempt {Attempt}/{Max}). Retrying in {DelayMs}ms...",
                    currentCommand.SagaId, attempt + 1, _sagaOptions.MaxRetries, delay.TotalMilliseconds);

                await Task.Delay(delay, cancellationToken);
                currentCommand = currentCommand with
                {
                    MessageId = Guid.NewGuid(),
                    RetryCount = attempt + 1
                };
                continue;
            }

            return failed;
        }
    }

    private async Task<InventoryReleasedEvent> SendReleaseCommandAsync(
        MessageEnvelope<ReleaseInventoryPayload> command,
        CancellationToken cancellationToken)
    {
        var url = $"{_endpoints.InventoryServiceUrl.TrimEnd('/')}/inventory/commands/release";
        using var response = await _httpClient.PostAsJsonAsync(url, command, JsonOptions, cancellationToken);
        response.EnsureSuccessStatusCode();

        var released = await response.Content.ReadFromJsonAsync<InventoryReleasedEvent>(JsonOptions, cancellationToken);
        return released ?? new InventoryReleasedEvent(
            command.Payload.OrderId,
            command.SagaId,
            false,
            "Empty response from InventoryService during release.",
            DateTimeOffset.UtcNow);
    }
}