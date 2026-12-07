using System.Collections.Concurrent;
using System.Text.Json;
using BuildingBlocks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace OrderService;

public sealed record AuditLogEntry(
    DateTimeOffset OccurredAt,
    string EventType,
    SagaState? StateAfter,
    string Details);

public sealed class OrderSagaRecord
{
    public required Guid OrderId { get; init; }
    public required Guid SagaId { get; init; }
    public required decimal TotalAmount { get; init; }
    public required IReadOnlyList<OrderItemDto> Items { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset StepTimeoutAt { get; set; }
    public required DateTimeOffset SagaExpiresAt { get; set; }

    public SagaState State { get; set; } = SagaState.OrderCreated;
    public int RetryCount { get; set; }
    public string? PaymentIdempotencyKey { get; set; }
    public string? ExternalTransactionId { get; set; }
    public string? FailureReason { get; set; }
    public string? OperatorNote { get; set; }
    public string? PaymentSimulation { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }

    public List<AuditLogEntry> AuditTrail { get; } = [];

    public bool IsTerminal => State is
        SagaState.Completed or
        SagaState.Cancelled or
        SagaState.Inconsistent;
}

/// <summary>Creates an order, optionally selecting a local payment failure simulation.</summary>
public sealed record CreateOrderRequest(
    decimal TotalAmount,
    IReadOnlyList<OrderItemDto> Items,
    string? PaymentSimulation = null);

public static class PaymentSimulations
{
    public const string TransientFailure = "transient";
    public const string PermanentFailure = "permanent";
    public const string UnknownOutcome = "unknown";

    public static bool IsValid(string? value) =>
        value is null or TransientFailure or PermanentFailure or UnknownOutcome;
}

public sealed record ResolveAttentionRequest(
    SagaState TargetState,
    string OperatorNote,
    bool PaymentNotChargedConfirmed = false,
    bool InventoryReservationConfirmed = false,
    bool NoInventoryReservationConfirmed = false);

public sealed record OperatorIncidentResponse(
    Guid IncidentId,
    Guid OrderId,
    Guid SagaId,
    string IncidentType,
    string Details,
    DateTimeOffset CreatedAt,
    bool IsResolved,
    string? ResolutionNote,
    DateTimeOffset? ResolvedAt,
    string? EmailStatus,
    int? EmailAttempts);

public sealed class OrderSagaStore
{
    private readonly IDbContextFactory<OrderDbContext> _dbContextFactory;
    private readonly EmailAlertOptions _emailOptions;

    public ConcurrentDictionary<Guid, OrderSagaRecord> SagasByOrderId { get; } = new();
    public ConcurrentDictionary<Guid, Guid> OrderIdBySagaId { get; } = new();
    public ConcurrentDictionary<string, DateTimeOffset> ProcessedEventKeys { get; } = new();

    public OrderSagaStore(
        IDbContextFactory<OrderDbContext> dbContextFactory,
        IOptions<EmailAlertOptions>? emailOptions = null)
    {
        _dbContextFactory = dbContextFactory;
        _emailOptions = emailOptions?.Value ?? new EmailAlertOptions();

        using var database = _dbContextFactory.CreateDbContext();
        var storedOrders = database.Orders
            .Include(order => order.Items)
            .Include(order => order.AuditTrail)
            .AsNoTracking()
            .ToList();

        foreach (var storedOrder in storedOrders)
        {
            var saga = FromEntity(storedOrder);
            SagasByOrderId[saga.OrderId] = saga;
            OrderIdBySagaId[saga.SagaId] = saga.OrderId;
        }
    }

    public void Add(OrderSagaRecord saga, params OutboxMessageEntity[] outboxMessages)
    {
        Save(saga, outboxMessages);
        SagasByOrderId[saga.OrderId] = saga;
        OrderIdBySagaId[saga.SagaId] = saga.OrderId;
    }

    public void Save(OrderSagaRecord saga, params OutboxMessageEntity[] outboxMessages)
    {
        Persist(saga, null, outboxMessages);
    }

    public void SaveWithIncident(
        OrderSagaRecord saga,
        OperatorIncidentEntity incident,
        params OutboxMessageEntity[] outboxMessages)
    {
        Persist(saga, incident, outboxMessages);
    }

    private void Persist(
        OrderSagaRecord saga,
        OperatorIncidentEntity? incident,
        OutboxMessageEntity[] outboxMessages)
    {
        using var database = _dbContextFactory.CreateDbContext();
        using var transaction = database.Database.BeginTransaction();
        var storedOrder = database.Orders
            .Include(order => order.Items)
            .Include(order => order.AuditTrail)
            .SingleOrDefault(order => order.OrderId == saga.OrderId);

        if (storedOrder is null)
        {
            storedOrder = new OrderSagaEntity { OrderId = saga.OrderId };
            database.Orders.Add(storedOrder);
        }
        else
        {
            database.OrderItems.RemoveRange(storedOrder.Items);
            database.AuditTrail.RemoveRange(storedOrder.AuditTrail);
            storedOrder.Items.Clear();
            storedOrder.AuditTrail.Clear();
        }

        if (incident is not null && saga.State == SagaState.NeedsAttention)
        {
            var pendingCommands = database.Set<OutboxMessageEntity>()
                .Where(message => message.PublishedAt == null &&
                    (message.RoutingKey == SagaRoutingKeys.InventoryReserve ||
                     message.RoutingKey == SagaRoutingKeys.InventoryRelease ||
                     message.RoutingKey == SagaRoutingKeys.PaymentProcess ||
                     message.RoutingKey == SagaRoutingKeys.PaymentCancel))
                .AsEnumerable()
                .Where(message =>
                {
                    using var body = JsonDocument.Parse(message.Body);
                    return body.RootElement.GetProperty("sagaId").GetGuid() == saga.SagaId;
                })
                .ToArray();
            if (pendingCommands.Length > 0)
            {
                database.Set<OutboxMessageEntity>().RemoveRange(pendingCommands);
                saga.AuditTrail.Add(new AuditLogEntry(
                    incident.CreatedAt,
                    "PendingCommandsCancelled",
                    saga.State,
                    $"Cancelled {pendingCommands.Length} unpublished Saga command(s) on escalation."));
            }
        }

        CopyToEntity(saga, storedOrder);
        if (outboxMessages.Length > 0)
            database.Set<OutboxMessageEntity>().AddRange(outboxMessages);
        if (incident is not null)
        {
            database.OperatorIncidents.Add(incident);
            if (_emailOptions.Enabled)
                database.IncidentEmails.Add(new IncidentEmailEntity
                {
                    IncidentId = incident.IncidentId,
                    NextAttemptAt = incident.CreatedAt
                });
        }
        database.SaveChanges();
        transaction.Commit();
        SagasByOrderId[saga.OrderId] = saga;
        OrderIdBySagaId[saga.SagaId] = saga.OrderId;
    }

    public IReadOnlyList<OperatorIncidentResponse> GetOperatorIncidents(bool includeResolved)
    {
        using var database = _dbContextFactory.CreateDbContext();
        var incidents = database.OperatorIncidents.AsNoTracking();
        if (!includeResolved)
            incidents = incidents.Where(incident => !incident.IsResolved);

        var emails = database.IncidentEmails.AsNoTracking()
            .ToDictionary(email => email.IncidentId);
        return incidents
            .AsEnumerable()
            .OrderByDescending(incident => incident.CreatedAt)
            .Select(incident =>
            {
                emails.TryGetValue(incident.IncidentId, out var email);
                return new OperatorIncidentResponse(
                    incident.IncidentId,
                    incident.OrderId,
                    incident.SagaId,
                    incident.IncidentType,
                    incident.Details,
                    incident.CreatedAt,
                    incident.IsResolved,
                    incident.ResolutionNote,
                    incident.ResolvedAt,
                    email?.Status,
                    email?.Attempts);
            })
            .ToList();
    }

    public void ResolveIncidents(Guid sagaId, string note, DateTimeOffset resolvedAt)
    {
        using var database = _dbContextFactory.CreateDbContext();
        var incidents = database.OperatorIncidents
            .Where(incident => incident.SagaId == sagaId && !incident.IsResolved)
            .ToList();
        foreach (var incident in incidents)
        {
            incident.IsResolved = true;
            incident.ResolutionNote = note;
            incident.ResolvedAt = resolvedAt;
        }

        database.SaveChanges();
    }

    public bool TryGetByOrderId(Guid orderId, out OrderSagaRecord saga) =>
        SagasByOrderId.TryGetValue(orderId, out saga!);

    public bool TryGetBySagaId(Guid sagaId, out OrderSagaRecord saga)
    {
        saga = null!;
        return OrderIdBySagaId.TryGetValue(sagaId, out var orderId) &&
               SagasByOrderId.TryGetValue(orderId, out saga!);
    }

    private static OrderSagaRecord FromEntity(OrderSagaEntity entity)
    {
        var saga = new OrderSagaRecord
        {
            OrderId = entity.OrderId,
            SagaId = entity.SagaId,
            TotalAmount = entity.TotalAmount,
            Items = entity.Items
                .OrderBy(item => item.Id)
                .Select(item => new OrderItemDto(
                    item.DonutId,
                    item.Name,
                    item.Quantity,
                    item.UnitPrice))
                .ToArray(),
            CreatedAt = entity.CreatedAt,
            StepTimeoutAt = entity.StepTimeoutAt,
            SagaExpiresAt = entity.SagaExpiresAt,
            State = entity.State,
            RetryCount = entity.RetryCount,
            PaymentIdempotencyKey = entity.PaymentIdempotencyKey,
            ExternalTransactionId = entity.ExternalTransactionId,
            FailureReason = entity.FailureReason,
            OperatorNote = entity.OperatorNote,
            PaymentSimulation = entity.PaymentSimulation,
            UpdatedAt = entity.UpdatedAt
        };
        saga.AuditTrail.AddRange(entity.AuditTrail.OrderBy(entry => entry.Id).Select(entry => new AuditLogEntry(
            entry.OccurredAt,
            entry.EventType,
            entry.StateAfter,
            entry.Details)));
        return saga;
    }

    private static void CopyToEntity(OrderSagaRecord saga, OrderSagaEntity entity)
    {
        entity.SagaId = saga.SagaId;
        entity.TotalAmount = saga.TotalAmount;
        entity.CreatedAt = saga.CreatedAt;
        entity.StepTimeoutAt = saga.StepTimeoutAt;
        entity.SagaExpiresAt = saga.SagaExpiresAt;
        entity.State = saga.State;
        entity.RetryCount = saga.RetryCount;
        entity.PaymentIdempotencyKey = saga.PaymentIdempotencyKey;
        entity.ExternalTransactionId = saga.ExternalTransactionId;
        entity.FailureReason = saga.FailureReason;
        entity.OperatorNote = saga.OperatorNote;
        entity.PaymentSimulation = saga.PaymentSimulation;
        entity.UpdatedAt = saga.UpdatedAt;
        entity.Items = saga.Items.Select(item => new OrderItemEntity
        {
            OrderId = saga.OrderId,
            DonutId = item.DonutId,
            Name = item.Name,
            Quantity = item.Quantity,
            UnitPrice = item.UnitPrice
        }).ToList();
        entity.AuditTrail = saga.AuditTrail.Select(entry => new OrderAuditEntryEntity
        {
            OrderId = saga.OrderId,
            OccurredAt = entry.OccurredAt,
            EventType = entry.EventType,
            StateAfter = entry.StateAfter,
            Details = entry.Details
        }).ToList();
    }
}