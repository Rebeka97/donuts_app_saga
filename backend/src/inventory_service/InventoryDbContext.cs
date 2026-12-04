using BuildingBlocks;
using Microsoft.EntityFrameworkCore;

namespace InventoryService;

public sealed class InventoryDbContext(DbContextOptions<InventoryDbContext> options)
    : DbContext(options)
{
    public DbSet<InventoryStockEntity> StockItems => Set<InventoryStockEntity>();
    public DbSet<ProcessedInventoryCommandEntity> ProcessedCommands => Set<ProcessedInventoryCommandEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        OutboxMessage.Configure(modelBuilder);
        modelBuilder.Entity<InventoryStockEntity>(entity =>
        {
            entity.HasKey(item => item.DonutId);
            entity.Property(item => item.Name).HasMaxLength(200).IsRequired();
            entity.Property(item => item.Description).IsRequired();
            entity.Property(item => item.Picture).HasMaxLength(300).IsRequired();
            entity.Property(item => item.Price).HasPrecision(18, 2);
            entity.Property(item => item.Discount).HasPrecision(18, 2);
        });

        modelBuilder.Entity<ProcessedInventoryCommandEntity>(entity =>
        {
            entity.HasKey(command => command.IdempotencyKey);
            entity.Property(command => command.IdempotencyKey).HasMaxLength(300);
            entity.Property(command => command.Status).HasMaxLength(100).IsRequired();
            entity.Property(command => command.ErrorKind).HasConversion<int?>();
        });
    }
}

public sealed class InventoryStockEntity
{
    public Guid DonutId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Picture { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public decimal Discount { get; set; }
    public bool IsFilled { get; set; }
    public bool IsGlazed { get; set; }
    public int? Calories { get; set; }
    public int? Protein { get; set; }
    public int? Fat { get; set; }
    public int? Carbs { get; set; }
    public int InitialQuantity { get; set; }
    public int AvailableQuantity { get; set; }
    public int ReservedQuantity { get; set; }
    public bool SimulateTransientFailure { get; set; }
    public bool SimulatePermanentFailure { get; set; }
}

public sealed class ProcessedInventoryCommandEntity
{
    public string IdempotencyKey { get; set; } = string.Empty;
    public bool Accepted { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public BuildingBlocks.ErrorKind? ErrorKind { get; set; }
}
