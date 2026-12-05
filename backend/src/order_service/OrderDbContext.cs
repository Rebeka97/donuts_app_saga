using BuildingBlocks;
using Microsoft.EntityFrameworkCore;

namespace OrderService;

public sealed class OrderDbContext(DbContextOptions<OrderDbContext> options)
    : DbContext(options)
{
    public DbSet<OrderSagaEntity> Orders => Set<OrderSagaEntity>();
    public DbSet<OrderItemEntity> OrderItems => Set<OrderItemEntity>();
    public DbSet<OrderAuditEntryEntity> AuditTrail => Set<OrderAuditEntryEntity>();
    public DbSet<OperatorIncidentEntity> OperatorIncidents => Set<OperatorIncidentEntity>();
    public DbSet<IncidentEmailEntity> IncidentEmails => Set<IncidentEmailEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        OutboxMessage.Configure(modelBuilder);
        modelBuilder.Entity<OrderSagaEntity>(entity =>
        {
            entity.HasKey(order => order.OrderId);
            entity.HasIndex(order => order.SagaId).IsUnique();
            entity.HasIndex(order => order.StepTimeoutAt);
            entity.HasIndex(order => order.State);
            entity.Property(order => order.State).HasConversion<int>();
            entity.Property(order => order.TotalAmount).HasPrecision(18, 2);
            entity.HasMany(order => order.Items)
                .WithOne()
                .HasForeignKey(item => item.OrderId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(order => order.AuditTrail)
                .WithOne()
                .HasForeignKey(entry => entry.OrderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OrderItemEntity>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Name).HasMaxLength(200).IsRequired();
            entity.Property(item => item.UnitPrice).HasPrecision(18, 2);
        });

        modelBuilder.Entity<OrderAuditEntryEntity>(entity =>
        {
            entity.HasKey(entry => entry.Id);
            entity.Property(entry => entry.EventType).HasMaxLength(200).IsRequired();
            entity.Property(entry => entry.StateAfter).HasConversion<int?>();
            entity.Property(entry => entry.Details).IsRequired();
        });

        modelBuilder.Entity<OperatorIncidentEntity>(entity =>
        {
            entity.HasKey(incident => incident.IncidentId);
            entity.HasIndex(incident => new { incident.IsResolved, incident.CreatedAt });
            entity.HasIndex(incident => incident.SagaId);
            entity.Property(incident => incident.IncidentType).HasMaxLength(100).IsRequired();
            entity.Property(incident => incident.Details).IsRequired();
            entity.Property(incident => incident.ResolutionNote);
        });

        modelBuilder.Entity<IncidentEmailEntity>(entity =>
        {
            entity.HasKey(email => email.IncidentId);
        });
    }
}

public sealed class OrderSagaEntity
{
    public Guid OrderId { get; set; }
    public Guid SagaId { get; set; }
    public decimal TotalAmount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset StepTimeoutAt { get; set; }
    public DateTimeOffset SagaExpiresAt { get; set; }
    public SagaState State { get; set; }
    public int RetryCount { get; set; }
    public string? PaymentIdempotencyKey { get; set; }
    public string? ExternalTransactionId { get; set; }
    public string? FailureReason { get; set; }
    public string? OperatorNote { get; set; }
    public string? PaymentSimulation { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<OrderItemEntity> Items { get; set; } = [];
    public List<OrderAuditEntryEntity> AuditTrail { get; set; } = [];
}

public sealed class OrderItemEntity
{
    public int Id { get; set; }
    public Guid OrderId { get; set; }
    public Guid DonutId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
}

public sealed class OrderAuditEntryEntity
{
    public int Id { get; set; }
    public Guid OrderId { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public string EventType { get; set; } = string.Empty;
    public SagaState? StateAfter { get; set; }
    public string Details { get; set; } = string.Empty;
}

public sealed class OperatorIncidentEntity
{
    public Guid IncidentId { get; set; }
    public Guid OrderId { get; set; }
    public Guid SagaId { get; set; }
    public string IncidentType { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public bool IsResolved { get; set; }
    public string? ResolutionNote { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
}

public sealed class IncidentEmailEntity
{
    public Guid IncidentId { get; set; }
    public string Status { get; set; } = "Pending";
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
}
