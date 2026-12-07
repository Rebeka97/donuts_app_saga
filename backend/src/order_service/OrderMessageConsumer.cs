using System.Text.Json;
using BuildingBlocks;
using Microsoft.EntityFrameworkCore;

namespace OrderService;

public sealed class OrderMessageConsumer : InboxConsumer<OrderDbContext>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly OrderSagaEngine _engine;

    public OrderMessageConsumer(
        IDbContextFactory<OrderDbContext> dbContextFactory,
        IEventTransport transport,
        ILogger<OrderMessageConsumer> logger,
        TimeProvider timeProvider,
        OrderSagaEngine engine)
        : base(dbContextFactory, transport, logger, timeProvider)
    {
        _engine = engine;
    }

    protected override string QueueName => "order.events";

    protected override IReadOnlyCollection<string> RoutingKeys =>
    [
        SagaRoutingKeys.InventoryReserved,
        SagaRoutingKeys.InventoryReservationFailed,
        SagaRoutingKeys.PaymentCompleted,
        SagaRoutingKeys.PaymentFailed,
        SagaRoutingKeys.PaymentCancelled,
        SagaRoutingKeys.InventoryReleased,
        SagaRoutingKeys.SagaRetryScheduled
    ];

    protected override Task HandleMessageAsync(
        BusMessage message,
        CancellationToken cancellationToken)
    {
        switch (message.RoutingKey)
        {
            case SagaRoutingKeys.InventoryReserved:
                _engine.HandleInventoryReserved(Deserialize<InventoryReservedEvent>(message.Body));
                break;
            case SagaRoutingKeys.InventoryReservationFailed:
                _engine.HandleInventoryReservationFailed(
                    Deserialize<InventoryReservationFailedEvent>(message.Body));
                break;
            case SagaRoutingKeys.PaymentCompleted:
                _engine.HandlePaymentCompleted(Deserialize<PaymentCompletedEvent>(message.Body));
                break;
            case SagaRoutingKeys.PaymentFailed:
                _engine.HandlePaymentFailed(Deserialize<PaymentFailedEvent>(message.Body));
                break;
            case SagaRoutingKeys.PaymentCancelled:
                _engine.HandlePaymentCancelled(Deserialize<PaymentCancelledEvent>(message.Body));
                break;
            case SagaRoutingKeys.InventoryReleased:
                _engine.HandleInventoryReleased(Deserialize<InventoryReleasedEvent>(message.Body));
                break;
            case SagaRoutingKeys.SagaRetryScheduled:
                _engine.HandleRetryScheduled(Deserialize<SagaRetryScheduledEvent>(message.Body));
                break;
            default:
                throw new InvalidOperationException($"Unsupported order event route '{message.RoutingKey}'.");
        }

        return Task.CompletedTask;
    }

    private static T Deserialize<T>(string body) =>
        JsonSerializer.Deserialize<T>(body, JsonOptions)
        ?? throw new JsonException($"Could not deserialize {typeof(T).Name} from a broker message.");
}
