using BuildingBlocks;
using Microsoft.EntityFrameworkCore;

namespace PaymentService;

public sealed class PaymentDbContext(DbContextOptions<PaymentDbContext> options)
    : DbContext(options)
{
    public DbSet<PaymentRecordEntity> Payments => Set<PaymentRecordEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        OutboxMessage.Configure(modelBuilder);
        modelBuilder.Entity<PaymentRecordEntity>(entity =>
        {
            entity.HasKey(payment => payment.IdempotencyKey);
            entity.Property(payment => payment.IdempotencyKey).HasMaxLength(300);
            entity.Property(payment => payment.ExternalTransactionId).HasMaxLength(100).IsRequired();
            entity.Property(payment => payment.Currency).HasMaxLength(10).IsRequired();
            entity.Property(payment => payment.Amount).HasPrecision(18, 2);
            entity.Property(payment => payment.Status).HasConversion<int>();
            entity.Property(payment => payment.ErrorKind).HasConversion<int?>();
            entity.Property(payment => payment.FailureReason);
            entity.Property(payment => payment.RetryCount);
            entity.Property(payment => payment.CancelRequested);
        });
    }
}

public sealed class PaymentRecordEntity
{
    public Guid OrderId { get; set; }
    public Guid SagaId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string ExternalTransactionId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public PaymentStatus Status { get; set; }
    public BuildingBlocks.ErrorKind? ErrorKind { get; set; }
    public string? FailureReason { get; set; }
    public DateTimeOffset ProcessedAt { get; set; }
    public int RetryCount { get; set; }
    public bool CancelRequested { get; set; }
}
