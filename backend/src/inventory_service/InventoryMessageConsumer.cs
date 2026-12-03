using System.Text.Json;
using BuildingBlocks;
using Microsoft.EntityFrameworkCore;

namespace InventoryService;

public sealed class InventoryMessageConsumer : InboxConsumer<InventoryDbContext>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly InventoryEngine _engine;

    public InventoryMessageConsumer(
        IDbContextFactory<InventoryDbContext> dbContextFactory,
        IEventTransport transport,
        ILogger<InventoryMessageConsumer> logger,
        TimeProvider timeProvider,
        InventoryEngine engine)
        : base(dbContextFactory, transport, logger, timeProvider)
    {
        _engine = engine;
    }

    protected override string QueueName => "inventory.commands";

    protected override IReadOnlyCollection<string> RoutingKeys =>
    [
        SagaRoutingKeys.InventoryReserve,
        SagaRoutingKeys.InventoryRelease
    ];

    protected override Task HandleMessageAsync(
        BusMessage message,
        CancellationToken cancellationToken)
    {
        switch (message.RoutingKey)
        {
            case SagaRoutingKeys.InventoryReserve:
                _engine.HandleReserveCommand(Deserialize<MessageEnvelope<ReserveInventoryPayload>>(message.Body));
                break;
            case SagaRoutingKeys.InventoryRelease:
                _engine.HandleReleaseCommand(Deserialize<MessageEnvelope<ReleaseInventoryPayload>>(message.Body));
                break;
            default:
                throw new InvalidOperationException($"Unsupported inventory command route '{message.RoutingKey}'.");
        }

        return Task.CompletedTask;
    }

    private static T Deserialize<T>(string body) =>
        JsonSerializer.Deserialize<T>(body, JsonOptions)
        ?? throw new JsonException($"Could not deserialize {typeof(T).Name} from a broker message.");
}
