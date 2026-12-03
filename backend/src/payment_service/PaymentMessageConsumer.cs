using System.Text.Json;
using BuildingBlocks;
using Microsoft.EntityFrameworkCore;

namespace PaymentService;

public sealed class PaymentMessageConsumer : InboxConsumer<PaymentDbContext>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly PaymentEngine _engine;

    public PaymentMessageConsumer(
        IDbContextFactory<PaymentDbContext> dbContextFactory,
        IEventTransport transport,
        ILogger<PaymentMessageConsumer> logger,
        TimeProvider timeProvider,
        PaymentEngine engine)
        : base(dbContextFactory, transport, logger, timeProvider)
    {
        _engine = engine;
    }

    protected override string QueueName => "payment.commands";

    protected override IReadOnlyCollection<string> RoutingKeys =>
    [
        SagaRoutingKeys.PaymentProcess,
        SagaRoutingKeys.PaymentCancel
    ];

    protected override async Task HandleMessageAsync(
        BusMessage message,
        CancellationToken cancellationToken)
    {
        switch (message.RoutingKey)
        {
            case SagaRoutingKeys.PaymentProcess:
                await _engine.HandleProcessPaymentAsync(
                    Deserialize<MessageEnvelope<ProcessPaymentPayload>>(message.Body),
                    cancellationToken);
                break;
            case SagaRoutingKeys.PaymentCancel:
                await _engine.HandleCancelPaymentAsync(
                    Deserialize<MessageEnvelope<CancelPaymentPayload>>(message.Body),
                    cancellationToken);
                break;
            default:
                throw new InvalidOperationException($"Unsupported payment command route '{message.RoutingKey}'.");
        }

    }

    private static T Deserialize<T>(string body) =>
        JsonSerializer.Deserialize<T>(body, JsonOptions)
        ?? throw new JsonException($"Could not deserialize {typeof(T).Name} from a broker message.");
}
