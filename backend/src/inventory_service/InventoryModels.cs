using System.Collections.Concurrent;
using BuildingBlocks;

namespace InventoryService;

public sealed class DonutStockItem
{
    public required Guid DonutId { get; init; }
    public required string Name { get; init; }
    public int AvailableQuantity { get; set; }
    public int ReservedQuantity { get; set; }
    public bool SimulateTransientFailure { get; set; }
    public bool SimulatePermanentFailure { get; set; }
}

public sealed record StockMutationResult(
    bool Accepted,
    string Status,
    string? Reason = null,
    ErrorKind? ErrorKind = null);

public sealed record StockFaultSimulationRequest(
    Guid DonutId,
    bool SimulateTransientFailure = false,
    bool SimulatePermanentFailure = false,
    int? SetAvailableQuantity = null);

public sealed class InventoryStore
{
    public ConcurrentDictionary<Guid, DonutStockItem> Items { get; } = new();
    public ConcurrentDictionary<string, StockMutationResult> ProcessedCommands { get; } = new();

    public InventoryStore()
    {
        SeedDefaultDonuts();
    }

    private void SeedDefaultDonuts()
    {
        var defaults = new[]
        {
            new DonutStockItem
            {
                DonutId = Guid.Parse("11111111-1111-1111-1111-111111111101"),
                Name = "Classic Glazed",
                AvailableQuantity = 50,
                ReservedQuantity = 0
            },
            new DonutStockItem
            {
                DonutId = Guid.Parse("11111111-1111-1111-1111-111111111102"),
                Name = "Boston Cream",
                AvailableQuantity = 30,
                ReservedQuantity = 0
            },
            new DonutStockItem
            {
                DonutId = Guid.Parse("11111111-1111-1111-1111-111111111103"),
                Name = "Strawberry Sprinkle",
                AvailableQuantity = 25,
                ReservedQuantity = 0
            }
        };

        foreach (var item in defaults)
        {
            Items[item.DonutId] = item;
        }
    }
}