using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace BuildingBlocks;

public sealed class OutboxMessageEntity
{
    public Guid Id { get; set; }
    public string RoutingKey { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
}

public sealed class InboxMessageEntity
{
    public Guid MessageId { get; set; }
    public DateTimeOffset ProcessedAt { get; set; }
}

public sealed record BusMessage(Guid MessageId, string RoutingKey, string Body);

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";

    public string HostName { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string UserName { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    public string VirtualHost { get; set; } = "/";
    public string Exchange { get; set; } = "donuts.saga";
    public int OutboxPollIntervalMs { get; set; } = 500;
    public int ConsumerRetryDelayMs { get; set; } = 2000;
}

public static class OutboxMessage
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static OutboxMessageEntity Create(
        string routingKey,
        object payload,
        DateTimeOffset now,
        DateTimeOffset? nextAttemptAt = null) =>
        new()
        {
            Id = Guid.NewGuid(),
            RoutingKey = routingKey,
            Body = JsonSerializer.Serialize(payload, payload.GetType(), JsonOptions),
            CreatedAt = now,
            NextAttemptAt = nextAttemptAt ?? now
        };

    public static void Configure(ModelBuilder builder)
    {
        builder.Entity<OutboxMessageEntity>(entity =>
        {
            entity.HasKey(message => message.Id);
            entity.Property(message => message.RoutingKey).HasMaxLength(200).IsRequired();
            entity.Property(message => message.Body).IsRequired();
            entity.HasIndex(message => new { message.PublishedAt, message.NextAttemptAt });
        });

        builder.Entity<InboxMessageEntity>(entity =>
        {
            entity.HasKey(message => message.MessageId);
            entity.Property(message => message.ProcessedAt).IsRequired();
        });
    }

    public static async Task<bool> IsProcessedAsync<TContext>(
        IDbContextFactory<TContext> factory,
        Guid messageId,
        CancellationToken cancellationToken)
        where TContext : DbContext
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        return await database.Set<InboxMessageEntity>()
            .AnyAsync(entry => entry.MessageId == messageId, cancellationToken);
    }

    public static async Task MarkProcessedAsync<TContext>(
        IDbContextFactory<TContext> factory,
        Guid messageId,
        DateTimeOffset processedAt,
        CancellationToken cancellationToken)
        where TContext : DbContext
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        database.Set<InboxMessageEntity>().Add(new InboxMessageEntity
        {
            MessageId = messageId,
            ProcessedAt = processedAt
        });
        await database.SaveChangesAsync(cancellationToken);
    }

    public static async Task EnsureStorageAsync<TContext>(
        IDbContextFactory<TContext> factory,
        CancellationToken cancellationToken = default)
        where TContext : DbContext
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        await database.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "OutboxMessageEntity" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_OutboxMessageEntity" PRIMARY KEY,
                "RoutingKey" TEXT NOT NULL,
                "Body" TEXT NOT NULL,
                "CreatedAt" TEXT NOT NULL,
                "NextAttemptAt" TEXT NOT NULL,
                "PublishedAt" TEXT NULL,
                "Attempts" INTEGER NOT NULL,
                "LastError" TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_OutboxMessageEntity_PublishedAt_NextAttemptAt"
                ON "OutboxMessageEntity" ("PublishedAt", "NextAttemptAt");
            CREATE TABLE IF NOT EXISTS "InboxMessageEntity" (
                "MessageId" TEXT NOT NULL CONSTRAINT "PK_InboxMessageEntity" PRIMARY KEY,
                "ProcessedAt" TEXT NOT NULL
            );
            """,
            cancellationToken);
    }

    public static async Task EnsureColumnAsync<TContext>(
        IDbContextFactory<TContext> factory,
        string tableName,
        string columnName,
        string columnDefinition,
        CancellationToken cancellationToken = default)
        where TContext : DbContext
    {
        await using var database = await factory.CreateDbContextAsync(cancellationToken);
        var connection = database.Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA table_info(\"{tableName}\")";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var found = false;
            while (await reader.ReadAsync(cancellationToken))
            {
                if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                await reader.DisposeAsync();
                await using var alter = connection.CreateCommand();
                alter.CommandText = $"ALTER TABLE \"{tableName}\" ADD COLUMN \"{columnName}\" {columnDefinition}";
                await alter.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        finally
        {
            await connection.CloseAsync();
        }
    }
}

public interface IEventTransport
{
    Task PublishAsync(BusMessage message, CancellationToken cancellationToken);

    Task ConsumeAsync(
        string queue,
        IReadOnlyCollection<string> routingKeys,
        Func<BusMessage, CancellationToken, Task> handler,
        CancellationToken cancellationToken);
}

public sealed class RabbitMqEventTransport : IEventTransport
{
    private readonly ConnectionFactory _factory;
    private readonly RabbitMqOptions _options;
    private readonly ILogger<RabbitMqEventTransport> _logger;

    public RabbitMqEventTransport(
        IOptions<RabbitMqOptions> options,
        ILogger<RabbitMqEventTransport> logger)
    {
        _options = options.Value;
        _logger = logger;
        _factory = new ConnectionFactory
        {
            HostName = _options.HostName,
            Port = _options.Port,
            UserName = _options.UserName,
            Password = _options.Password,
            VirtualHost = _options.VirtualHost,
            DispatchConsumersAsync = true,
            AutomaticRecoveryEnabled = true
        };
    }

    public Task PublishAsync(BusMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = _factory.CreateConnection();
        using var channel = connection.CreateModel();
        channel.ExchangeDeclare(_options.Exchange, ExchangeType.Topic, durable: true);
        channel.ConfirmSelect();
        string? returnedMessage = null;
        channel.BasicReturn += (_, returned) =>
            Volatile.Write(
                ref returnedMessage,
                $"RabbitMQ returned {returned.RoutingKey}: {returned.ReplyCode} {returned.ReplyText}");

        var properties = channel.CreateBasicProperties();
        properties.Persistent = true;
        properties.MessageId = message.MessageId.ToString("N");
        properties.Type = message.RoutingKey;
        properties.ContentType = "application/json";

        channel.BasicPublish(
            _options.Exchange,
            message.RoutingKey,
            mandatory: true,
            basicProperties: properties,
            body: Encoding.UTF8.GetBytes(message.Body));
        channel.WaitForConfirmsOrDie(TimeSpan.FromSeconds(5));
        if (Volatile.Read(ref returnedMessage) is { } error)
            throw new InvalidOperationException(error);
        return Task.CompletedTask;
    }

    public async Task ConsumeAsync(
        string queue,
        IReadOnlyCollection<string> routingKeys,
        Func<BusMessage, CancellationToken, Task> handler,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var connection = _factory.CreateConnection();
                using var channel = connection.CreateModel();
                channel.ExchangeDeclare(_options.Exchange, ExchangeType.Topic, durable: true);
                channel.QueueDeclare(queue, durable: true, exclusive: false, autoDelete: false);
                foreach (var routingKey in routingKeys)
                    channel.QueueBind(queue, _options.Exchange, routingKey);

                channel.BasicQos(0, 1, global: false);
                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.Received += async (_, delivery) =>
                {
                    try
                    {
                        var messageId = Guid.ParseExact(delivery.BasicProperties.MessageId, "N");
                        var message = new BusMessage(
                            messageId,
                            delivery.RoutingKey,
                            Encoding.UTF8.GetString(delivery.Body.ToArray()));
                        await handler(message, cancellationToken);
                        channel.BasicAck(delivery.DeliveryTag, multiple: false);
                    }
                    catch (Exception exception)
                    {
                        _logger.LogError(
                            exception,
                            "Failed processing broker message {MessageId} on {Queue}; it will be retried.",
                            delivery.BasicProperties.MessageId,
                            queue);
                        channel.BasicNack(delivery.DeliveryTag, multiple: false, requeue: true);
                    }
                };

                channel.BasicConsume(queue, autoAck: false, consumer);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "RabbitMQ consumer {Queue} is reconnecting.", queue);
                await Task.Delay(
                    TimeSpan.FromMilliseconds(Math.Max(250, _options.ConsumerRetryDelayMs)),
                    cancellationToken);
            }
        }
    }
}

public sealed class InMemoryEventTransport : IEventTransport
{
    private sealed record Subscription(
        IReadOnlyCollection<string> RoutingKeys,
        Channel<BusMessage> Messages);

    private readonly ConcurrentDictionary<string, Subscription> _subscriptions = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<BusMessage>> _pending = new();
    private readonly ConcurrentDictionary<string, int> _publishedCounts = new();
    private readonly ILogger<InMemoryEventTransport> _logger;

    public InMemoryEventTransport(ILogger<InMemoryEventTransport> logger)
    {
        _logger = logger;
    }

    public Func<BusMessage, BusMessage>? TransformBeforePublish { get; set; }

    public int GetPublishedCount(string routingKey) =>
        _publishedCounts.TryGetValue(routingKey, out var count) ? count : 0;

    public Task PublishAsync(BusMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _publishedCounts.AddOrUpdate(message.RoutingKey, 1, (_, count) => count + 1);
        message = TransformBeforePublish?.Invoke(message) ?? message;
        var matching = _subscriptions.Values
            .Where(subscription => subscription.RoutingKeys.Contains(message.RoutingKey))
            .ToArray();

        if (matching.Length == 0)
        {
            _pending.GetOrAdd(message.RoutingKey, _ => new ConcurrentQueue<BusMessage>())
                .Enqueue(message);
        }
        else
        {
            foreach (var subscription in matching)
                subscription.Messages.Writer.TryWrite(message);
        }

        return Task.CompletedTask;
    }

    public async Task ConsumeAsync(
        string queue,
        IReadOnlyCollection<string> routingKeys,
        Func<BusMessage, CancellationToken, Task> handler,
        CancellationToken cancellationToken)
    {
        var channel = Channel.CreateUnbounded<BusMessage>();
        _subscriptions[queue] = new Subscription(routingKeys, channel);

        foreach (var routingKey in routingKeys)
        {
            if (!_pending.TryGetValue(routingKey, out var pending))
                continue;

            while (pending.TryDequeue(out var message))
                channel.Writer.TryWrite(message);
        }

        try
        {
            await foreach (var message in channel.Reader.ReadAllAsync(cancellationToken))
            {
                try
                {
                    await handler(message, cancellationToken);
                }
                catch (Exception exception)
                {
                    _logger.LogError(
                        exception,
                        "In-memory broker message {MessageId} failed on route {RoutingKey}; retrying.",
                        message.MessageId,
                        message.RoutingKey);
                    await channel.Writer.WriteAsync(message, cancellationToken);
                    await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken);
                }
            }
        }
        finally
        {
            _subscriptions.TryRemove(queue, out _);
        }
    }
}

public sealed class OutboxDispatcher<TContext> : BackgroundService
    where TContext : DbContext
{
    private readonly IDbContextFactory<TContext> _dbContextFactory;
    private readonly IEventTransport _transport;
    private readonly RabbitMqOptions _options;
    private readonly ILogger<OutboxDispatcher<TContext>> _logger;
    private readonly TimeProvider _timeProvider;

    public OutboxDispatcher(
        IDbContextFactory<TContext> dbContextFactory,
        IEventTransport transport,
        IOptions<RabbitMqOptions> options,
        ILogger<OutboxDispatcher<TContext>> logger,
        TimeProvider? timeProvider = null)
    {
        _dbContextFactory = dbContextFactory;
        _transport = transport;
        _options = options.Value;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMilliseconds(Math.Max(100, _options.OutboxPollIntervalMs));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DispatchPendingAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Outbox dispatch failed for {Context}.", typeof(TContext).Name);
            }

            await Task.Delay(interval, stoppingToken);
        }
    }

    private async Task DispatchPendingAsync(CancellationToken cancellationToken)
    {
        await using var database = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var now = _timeProvider.GetUtcNow();
        var unpublished = await database.Set<OutboxMessageEntity>()
            .Where(message => message.PublishedAt == null)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var pending = unpublished
            .Where(message => message.NextAttemptAt <= now)
            .OrderBy(message => message.CreatedAt)
            .Take(25);

        foreach (var message in pending)
        {
            try
            {
                if (!await database.Set<OutboxMessageEntity>().AnyAsync(
                        entry => entry.Id == message.Id && entry.PublishedAt == null,
                        cancellationToken))
                    continue;

                await _transport.PublishAsync(
                    new BusMessage(message.Id, message.RoutingKey, message.Body),
                    cancellationToken);

                await using var update = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
                var stored = await update.Set<OutboxMessageEntity>()
                    .SingleOrDefaultAsync(entry => entry.Id == message.Id, cancellationToken);
                if (stored is null)
                {
                    _logger.LogWarning(
                        "Outbox message {MessageId} was cancelled while publishing; it may already be in flight.",
                        message.Id);
                    continue;
                }
                stored.PublishedAt = _timeProvider.GetUtcNow();
                stored.LastError = null;
                await update.SaveChangesAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await using var update = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
                var stored = await update.Set<OutboxMessageEntity>()
                    .SingleOrDefaultAsync(entry => entry.Id == message.Id, cancellationToken);
                if (stored is null)
                {
                    _logger.LogWarning(
                        exception,
                        "Outbox message {MessageId} was cancelled during a failed publish.",
                        message.Id);
                    continue;
                }
                stored.Attempts++;
                stored.LastError = exception.Message;
                stored.NextAttemptAt = _timeProvider.GetUtcNow().Add(
                    ResilienceHelpers.ComputeBackoffWithJitter(
                        stored.Attempts - 1,
                        250,
                        30_000));
                await update.SaveChangesAsync(cancellationToken);
                _logger.LogWarning(
                    exception,
                    "Outbox message {MessageId} to {RoutingKey} will be retried.",
                    message.Id,
                    message.RoutingKey);
            }
        }
    }
}

public abstract class InboxConsumer<TContext> : BackgroundService
    where TContext : DbContext
{
    private readonly IDbContextFactory<TContext> _dbContextFactory;
    private readonly IEventTransport _transport;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;

    protected InboxConsumer(
        IDbContextFactory<TContext> dbContextFactory,
        IEventTransport transport,
        ILogger logger,
        TimeProvider timeProvider)
    {
        _dbContextFactory = dbContextFactory;
        _transport = transport;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    protected abstract string QueueName { get; }
    protected abstract IReadOnlyCollection<string> RoutingKeys { get; }
    protected abstract Task HandleMessageAsync(BusMessage message, CancellationToken cancellationToken);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        _transport.ConsumeAsync(QueueName, RoutingKeys, ProcessMessageAsync, stoppingToken);

    private async Task ProcessMessageAsync(BusMessage message, CancellationToken cancellationToken)
    {
        if (await OutboxMessage.IsProcessedAsync(_dbContextFactory, message.MessageId, cancellationToken))
            return;

        await HandleMessageAsync(message, cancellationToken);
        await OutboxMessage.MarkProcessedAsync(
            _dbContextFactory,
            message.MessageId,
            _timeProvider.GetUtcNow(),
            cancellationToken);
        _logger.LogInformation(
            "Processed broker message {MessageId} ({RoutingKey}) in {Context}.",
            message.MessageId,
            message.RoutingKey,
            typeof(TContext).Name);
    }
}
