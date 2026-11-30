namespace BuildingBlocks;

public enum SagaState
{
    OrderCreated,
    InventoryReserved,
    PaymentCompleted,
    Completed,
    InventoryReleased,
    Cancelled,
    NeedsAttention,
    Inconsistent
}

public enum ErrorKind
{
    Transient,
    PermanentBusinessError
}

public sealed class SagaOptions
{
    public const string SectionName = "Saga";

    public int MaxRetries { get; set; } = 3;
    public int BaseDelayMs { get; set; } = 250;
    public int MaxDelayMs { get; set; } = 5000;
    public int MaxSagaLifetimeSeconds { get; set; } = 300;
    public int DefaultCommandTtlSeconds { get; set; } = 60;
    public int WatchdogIntervalSeconds { get; set; } = 5;
    public int ReconciliationIntervalSeconds { get; set; } = 10;
}

public sealed record OrderItemDto(Guid DonutId, string Name, int Quantity, decimal UnitPrice);