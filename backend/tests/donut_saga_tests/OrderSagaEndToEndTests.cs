using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using BuildingBlocks;
using InventoryService;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using OrderService;
using PaymentService;

namespace DonutSaga.Tests;

public sealed class OrderSagaEndToEndTests
{
    [Fact]
    public async Task Operator_endpoints_require_bearer_token_while_order_reads_remain_public()
    {
        using var rig = new SagaTestRig(PaymentSimulation.None);
        rig.OrderClient.DefaultRequestHeaders.Authorization = null;
        rig.PaymentClient.DefaultRequestHeaders.Authorization = null;
        rig.InventoryClient.DefaultRequestHeaders.Authorization = null;

        using var operatorResponse = await rig.OrderClient.GetAsync("/orders/operations/attention");
        using var publicResponse = await rig.OrderClient.GetAsync("/orders");
        using var paymentResponse = await rig.PaymentClient.GetAsync("/payments");
        using var inventoryResponse = await rig.InventoryClient.PostAsJsonAsync(
            "/inventory/simulate-fault",
            new StockFaultSimulationRequest(Guid.NewGuid(), SetAvailableQuantity: 0));

        Assert.Equal(HttpStatusCode.Unauthorized, operatorResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, publicResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, paymentResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, inventoryResponse.StatusCode);
    }

    [Fact]
    public async Task Inventory_defaults_to_100_and_allows_per_donut_overrides()
    {
        using var rig = new SagaTestRig(
            PaymentSimulation.None,
            initialQuantities: new Dictionary<string, int>
            {
                ["Blood Orange Blaze"] = 80
            });

        var stock = await rig.InventoryClient.GetFromJsonAsync<DonutStockItem[]>("/inventory");

        Assert.Equal(80, Assert.Single(stock!, item => item.Name == "Blood Orange Blaze").InitialQuantity);
        Assert.Equal(80, Assert.Single(stock!, item => item.Name == "Blood Orange Blaze").AvailableQuantity);
        Assert.Equal(100, Assert.Single(stock!, item => item.Name == "Blueberry Cloud").AvailableQuantity);
        Assert.All(stock!, item =>
        {
            Assert.NotNull(item.Macros.Calories);
            Assert.NotNull(item.Macros.Protein);
            Assert.NotNull(item.Macros.Carbs);
            Assert.NotNull(item.Macros.Fat);
        });
        Assert.Equal(
            new DonutMacros(375, 16, 144, 216),
            Assert.Single(stock!, item => item.Name == "Blood Orange Blaze").Macros);
    }

    [Fact]
    public async Task Catalog_images_are_proxied_from_firebase_with_cors()
    {
        var imageResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 2, 3])
        };
        imageResponse.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        var handler = new SequenceHttpMessageHandler(
            imageResponse,
            new HttpResponseMessage(HttpStatusCode.Forbidden));
        using var rig = new SagaTestRig(PaymentSimulation.None, imageHandler: handler);
        var catalog = await rig.InventoryClient.GetFromJsonAsync<JsonElement[]>("/donuts");
        var gingerbread = catalog!.Single(item => item.GetProperty("name").GetString() == "Gingerbread Spice");
        Assert.EndsWith("/images/gingerbread_spice.png", gingerbread.GetProperty("picture").GetString());
        using var request = new HttpRequestMessage(HttpMethod.Get, "/images/gingerbread_spice.png");
        request.Headers.Add("Origin", "http://localhost:5000");
        using var response = await rig.InventoryClient.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("gingerbread_spice.png", handler.Requests.Single().Path);

        using var missing = await rig.InventoryClient.GetAsync("/images/not-in-catalog.png");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var upstreamFailure = await rig.InventoryClient.GetAsync("/images/gingerbread_spice.png");
        Assert.Equal(HttpStatusCode.BadGateway, upstreamFailure.StatusCode);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Increasing_initial_stock_preserves_existing_order_reservations()
    {
        var databaseDirectory = Path.Combine(
            Path.GetTempPath(),
            "donut-inventory-upgrade",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(databaseDirectory);
        var databasePath = Path.Combine(databaseDirectory, "inventory.db");
        var databaseOptions = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseSqlite($"Data Source={databasePath}")
            .Options;

        try
        {
            await using (var database = new InventoryDbContext(databaseOptions))
            {
                await database.Database.EnsureCreatedAsync();
                database.StockItems.Add(new InventoryStockEntity
                {
                    DonutId = Guid.Parse("11111111-1111-1111-1111-111111111101"),
                    Name = "Blood Orange Blaze",
                    Description = "Existing test stock",
                    Picture = "blood_orange_blaze.png",
                    Price = 5.99m,
                    InitialQuantity = 50,
                    AvailableQuantity = 47,
                    ReservedQuantity = 3
                });
                database.StockItems.Add(new InventoryStockEntity
                {
                    DonutId = Guid.Parse("11111111-1111-1111-1111-111111111126"),
                    Name = "Gingerbread Spice",
                    Description = "Existing test stock",
                    Picture = "cinnamon_roll_twist.png",
                    Price = 5.99m,
                    InitialQuantity = 100,
                    AvailableQuantity = 98,
                    ReservedQuantity = 2
                });
                await database.SaveChangesAsync();
            }

            using var loggerFactory = LoggerFactory.Create(_ => { });
            var transport = new InMemoryEventTransport(
                loggerFactory.CreateLogger<InMemoryEventTransport>());
            using var factory = new InventoryApplicationFactory(databasePath, transport);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", SagaTestRig.OperatorToken);
            var items = await client.GetFromJsonAsync<DonutStockItem[]>("/inventory");
            var stock = Assert.Single(items!, item => item.Name == "Blood Orange Blaze");
            var gingerbread = Assert.Single(items!, item => item.Name == "Gingerbread Spice");
            Assert.Equal("gingerbread_spice.png", gingerbread.Picture);
            Assert.Equal(98, gingerbread.AvailableQuantity);
            Assert.Equal(2, gingerbread.ReservedQuantity);

            Assert.Equal(100, stock.InitialQuantity);
            Assert.Equal(97, stock.AvailableQuantity);
            Assert.Equal(3, stock.ReservedQuantity);
            Assert.Equal(new DonutMacros(375, 16, 144, 216), stock.Macros);

            await using var upgradedDatabase = new InventoryDbContext(databaseOptions);
            var upgradedStock = await upgradedDatabase.StockItems.SingleAsync(item => item.Name == "Blood Orange Blaze");
            Assert.Equal(375, upgradedStock.Calories);
            Assert.Equal(16, upgradedStock.Protein);
            Assert.Equal(144, upgradedStock.Fat);
            Assert.Equal(216, upgradedStock.Carbs);
            Assert.Equal(97, upgradedStock.AvailableQuantity);
            Assert.Equal(3, upgradedStock.ReservedQuantity);
            Assert.Equal("gingerbread_spice.png", (await upgradedDatabase.StockItems.SingleAsync(
                item => item.Name == "Gingerbread Spice")).Picture);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(databaseDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task Out_of_stock_order_is_cancelled_without_charging_or_reserving()
    {
        using var rig = new SagaTestRig(PaymentSimulation.None);
        rig.AssertDatabaseIsolation();
        var donut = await rig.GetDonutAsync();

        var stockOverride = await rig.InventoryClient.PostAsJsonAsync(
            "/inventory/simulate-fault",
            new StockFaultSimulationRequest(donut.DonutId, SetAvailableQuantity: 0));
        Assert.Equal(HttpStatusCode.OK, stockOverride.StatusCode);

        var saga = await rig.PlaceOrderAsync(donut);

        Assert.Equal(SagaState.Cancelled, saga.State);
        Assert.Contains("Insufficient stock", saga.FailureReason);
        Assert.Contains(saga.AuditTrail, entry =>
            entry.EventType == nameof(InventoryReservationFailedEvent));
        Assert.Empty(await rig.GetPaymentsAsync());

        var currentStock = await rig.GetDonutAsync();
        Assert.Equal(0, currentStock.AvailableQuantity);
        Assert.Equal(0, currentStock.ReservedQuantity);
    }

    [Fact]
    public async Task Transient_payment_failure_retries_idempotently_and_compensates_inventory()
    {
        using var rig = new SagaTestRig(PaymentSimulation.TransientFailure, maxRetries: 1);
        rig.AssertDatabaseIsolation();
        var donut = await rig.GetDonutAsync();

        var saga = await rig.PlaceOrderAsync(donut);

        Assert.Equal(SagaState.Cancelled, saga.State);
        Assert.Contains(saga.AuditTrail, entry =>
            entry.EventType == nameof(PaymentFailedEvent));
        Assert.Contains(saga.AuditTrail, entry =>
            entry.EventType == nameof(InventoryReleasedEvent) &&
            entry.StateAfter == SagaState.Cancelled);
        Assert.Equal(2, rig.PaymentProcessAttempts);

        var payment = Assert.Single(await rig.GetPaymentsAsync());
        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.Equal(1, payment.RetryCount);

        var retries = await rig.OrderClient.GetFromJsonAsync<AuditEntrySnapshot[]>(
            $"/orders/{saga.OrderId}/retries");
        Assert.Contains(retries!, entry =>
            entry.EventType == nameof(SagaRetryScheduledEvent) &&
            entry.Details.Contains("Payment retry 1/1", StringComparison.Ordinal));

        var currentStock = await rig.GetDonutAsync();
        Assert.Equal(100, currentStock.AvailableQuantity);
        Assert.Equal(0, currentStock.ReservedQuantity);
    }

    [Fact]
    public async Task Inventory_retry_is_recorded_in_order_history()
    {
        using var rig = new SagaTestRig(PaymentSimulation.None);
        var donut = await rig.GetDonutAsync();
        using var fault = await rig.InventoryClient.PostAsJsonAsync(
            "/inventory/simulate-fault",
            new StockFaultSimulationRequest(donut.DonutId, SimulateTransientFailure: true));
        Assert.Equal(HttpStatusCode.OK, fault.StatusCode);

        var saga = await rig.PlaceOrderAsync(donut);
        Assert.Equal(SagaState.Cancelled, saga.State);
        var retries = await rig.OrderClient.GetFromJsonAsync<AuditEntrySnapshot[]>(
            $"/orders/{saga.OrderId}/retries");
        Assert.Contains(retries!, entry =>
            entry.EventType == nameof(SagaRetryScheduledEvent) &&
            entry.Details.Contains("Inventory retry", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("transient", SagaState.Cancelled, 100, 0)]
    [InlineData("permanent", SagaState.Cancelled, 100, 0)]
    [InlineData("unknown", SagaState.NeedsAttention, 99, 1)]
    public async Task Order_payment_simulation_runs_through_the_saga(
        string simulation, SagaState expectedState, int available, int reserved)
    {
        using var rig = new SagaTestRig(PaymentSimulation.None, maxRetries: 1, enablePaymentSimulation: true);
        var donut = await rig.GetDonutAsync();
        var accepted = await rig.SubmitOrderAsync(donut, simulation);
        var saga = await rig.WaitForOrderAsync(accepted.OrderId, expectedState);

        Assert.Contains(saga.AuditTrail, entry =>
            entry.EventType == nameof(OrderCreatedEvent) &&
            entry.Details.Contains($"Payment simulation: {simulation}."));
        Assert.Contains(saga.AuditTrail, entry => entry.EventType == nameof(PaymentFailedEvent));
        if (simulation == "transient")
        {
            Assert.Equal(2, rig.PaymentProcessAttempts);
            Assert.Contains(saga.AuditTrail, entry => entry.EventType == nameof(InventoryReleasedEvent));
        }

        var stock = await rig.GetDonutAsync();
        Assert.Equal(available, stock.AvailableQuantity);
        Assert.Equal(reserved, stock.ReservedQuantity);
    }

    [Fact]
    public async Task Payment_simulation_requires_opt_in_and_rejects_unknown_scenarios()
    {
        using var rig = new SagaTestRig(PaymentSimulation.None);
        var donut = await rig.GetDonutAsync();
        var items = new[] { new OrderItemDto(donut.DonutId, donut.Name, 1, donut.Price) };
        using var disabled = await rig.OrderClient.PostAsJsonAsync(
            "/orders/simulate-payment", new CreateOrderRequest(donut.Price, items, "transient"));
        using var invalid = await rig.OrderClient.PostAsJsonAsync(
            "/orders/simulate-payment", new CreateOrderRequest(donut.Price, items, "other"));
        using var normalRoute = await rig.OrderClient.PostAsJsonAsync(
            "/orders", new CreateOrderRequest(donut.Price, items, "transient"));

        Assert.Equal(HttpStatusCode.BadRequest, disabled.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, normalRoute.StatusCode);
        Assert.Empty((await rig.OrderClient.GetFromJsonAsync<OrderSagaSnapshot[]>("/orders"))!);
    }

    [Fact]
    public async Task Watchdog_recovery_preserves_payment_simulation_after_reload()
    {
        using var rig = new SagaTestRig(
            PaymentSimulation.None,
            maxRetries: 1,
            enablePaymentSimulation: true,
            dropInitialPayment: true);
        var accepted = await rig.SubmitOrderAsync(await rig.GetDonutAsync(), "transient");
        await rig.WaitForOrderAsync(accepted.OrderId, SagaState.InventoryReserved);

        var factory = rig.OrderServices.GetRequiredService<IDbContextFactory<OrderDbContext>>();
        var reloadedStore = new OrderSagaStore(factory);
        Assert.True(reloadedStore.TryGetByOrderId(accepted.OrderId, out var reloadedSaga));
        Assert.Equal("transient", reloadedSaga.PaymentSimulation);
        reloadedSaga.StepTimeoutAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        reloadedStore.Save(reloadedSaga);

        var engine = new OrderSagaEngine(
            reloadedStore,
            Options.Create(new SagaOptions { MaxRetries = 1, BaseDelayMs = 1, MaxDelayMs = 1 }),
            rig.OrderServices.GetRequiredService<ILogger<OrderSagaEngine>>());
        Assert.Equal(1, engine.RunWatchdogSweep());
        await using var database = await factory.CreateDbContextAsync();
        var commands = await database.Set<OutboxMessageEntity>()
            .Where(message => message.RoutingKey == SagaRoutingKeys.PaymentProcess)
            .ToListAsync();
        var recovered = commands.Select(message =>
            JsonSerializer.Deserialize<MessageEnvelope<ProcessPaymentPayload>>(
                message.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
            .Single(command => command.RetryCount == 1);
        Assert.True(recovered.Payload.SimulateFailure);
        Assert.False(recovered.Payload.SimulatePermanentBusinessError);
        Assert.False(recovered.Payload.SimulateUnknownOutcome);
    }

    [Fact]
    public async Task Existing_order_database_gains_simulation_column_without_losing_orders()
    {
        var directory = Path.Combine(Path.GetTempPath(), "donut-order-upgrade", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "orders.db");
        var databaseOptions = new DbContextOptionsBuilder<OrderDbContext>()
            .UseSqlite($"Data Source={databasePath}")
            .Options;
        var orderId = Guid.NewGuid();
        try
        {
            await using (var database = new OrderDbContext(databaseOptions))
            {
                await database.Database.EnsureCreatedAsync();
                var now = DateTimeOffset.UtcNow;
                database.Orders.Add(new OrderSagaEntity
                {
                    OrderId = orderId,
                    SagaId = Guid.NewGuid(),
                    TotalAmount = 5,
                    CreatedAt = now,
                    UpdatedAt = now,
                    StepTimeoutAt = now.AddMinutes(1),
                    SagaExpiresAt = now.AddMinutes(5),
                    State = SagaState.Completed
                });
                await database.SaveChangesAsync();
                await database.Database.ExecuteSqlRawAsync(
                    "ALTER TABLE \"Orders\" DROP COLUMN \"PaymentSimulation\"");
                await database.Database.ExecuteSqlRawAsync(
                    "DROP TABLE \"IncidentEmails\"");
            }

            using var loggerFactory = LoggerFactory.Create(_ => { });
            var transport = new InMemoryEventTransport(loggerFactory.CreateLogger<InMemoryEventTransport>());
            using var factory = new OrderApplicationFactory(databasePath, transport, 0);
            using var client = factory.CreateClient();
            var orders = await client.GetFromJsonAsync<OrderSagaSnapshot[]>("/orders");
            Assert.Equal(orderId, Assert.Single(orders!).OrderId);
            await using var upgradedDatabase = new OrderDbContext(databaseOptions);
            Assert.Null((await upgradedDatabase.Orders.SingleAsync()).PaymentSimulation);
            Assert.Empty(await upgradedDatabase.IncidentEmails.ToListAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Unknown_payment_outcome_escalates_to_needs_attention_without_release()
    {
        using var rig = new SagaTestRig(PaymentSimulation.UnknownOutcome);
        rig.AssertDatabaseIsolation();
        var donut = await rig.GetDonutAsync();

        var saga = await rig.PlaceOrderAsync(donut);

        Assert.Equal(SagaState.NeedsAttention, saga.State);
        Assert.Contains(saga.AuditTrail, entry =>
            entry.EventType == nameof(PaymentFailedEvent) &&
            entry.StateAfter == SagaState.NeedsAttention);
        Assert.Equal(1, rig.PaymentProcessAttempts);
        Assert.Equal(0, rig.InventoryReleaseAttempts);

        var payment = Assert.Single(await rig.GetPaymentsAsync());
        Assert.Equal(PaymentStatus.PendingReconciliation, payment.Status);
        Assert.False(payment.CancelRequested);

        var currentStock = await rig.GetDonutAsync();
        Assert.Equal(99, currentStock.AvailableQuantity);
        Assert.Equal(1, currentStock.ReservedQuantity);
    }

    [Fact]
    public async Task Permanent_payment_decline_releases_inventory_without_retry()
    {
        using var rig = new SagaTestRig(PaymentSimulation.PermanentFailure);
        rig.AssertDatabaseIsolation();
        var donut = await rig.GetDonutAsync();

        var saga = await rig.PlaceOrderAsync(donut);

        Assert.Equal(SagaState.Cancelled, saga.State);
        Assert.Contains(saga.AuditTrail, entry =>
            entry.EventType == nameof(PaymentFailedEvent) &&
            entry.StateAfter == SagaState.InventoryReleased);
        Assert.Equal(1, rig.PaymentProcessAttempts);
        Assert.Equal(1, rig.InventoryReleaseAttempts);

        var payment = Assert.Single(await rig.GetPaymentsAsync());
        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.Equal(ErrorKind.PermanentBusinessError, payment.ErrorKind);
        var stock = await rig.GetDonutAsync();
        Assert.Equal(100, stock.AvailableQuantity);
        Assert.Equal(0, stock.ReservedQuantity);
    }

    [Fact]
    public async Task Release_requires_the_sagas_reservation_and_replay_does_not_release_another_order()
    {
        using var rig = new SagaTestRig(PaymentSimulation.None, enablePaymentSimulation: true);
        var donut = await rig.GetDonutAsync();
        var successful = await rig.PlaceOrderAsync(donut);
        Assert.Equal(SagaState.Completed, successful.State);
        var declined = await rig.SubmitOrderAsync(donut, "permanent");
        await rig.WaitForOrderAsync(declined.OrderId, SagaState.Cancelled);

        var now = DateTimeOffset.UtcNow;
        var items = new[] { new OrderItemDto(donut.DonutId, donut.Name, 1, donut.Price) };
        var otherSaga = Guid.NewGuid();
        var invalid = new MessageEnvelope<ReleaseInventoryPayload>(
            Guid.NewGuid(), otherSaga, now, now.AddMinutes(1), $"release-inv:{otherSaga}", 0,
            new ReleaseInventoryPayload(Guid.NewGuid(), items, "No reservation"));
        using var invalidResponse = await rig.InventoryClient.PostAsJsonAsync("/inventory/commands/release", invalid);
        var invalidResult = await invalidResponse.Content.ReadFromJsonAsync<InventoryReleasedEvent>();
        Assert.False(invalidResult!.Succeeded);

        var replay = new MessageEnvelope<ReleaseInventoryPayload>(
            Guid.NewGuid(), declined.SagaId, now, now.AddMinutes(1), $"release-inv:{declined.SagaId}", 0,
            new ReleaseInventoryPayload(declined.OrderId, items, "Replay"));
        using var replayResponse = await rig.InventoryClient.PostAsJsonAsync("/inventory/commands/release", replay);
        var replayResult = await replayResponse.Content.ReadFromJsonAsync<InventoryReleasedEvent>();
        Assert.True(replayResult!.Succeeded);
        var stock = await rig.GetDonutAsync();
        Assert.Equal(99, stock.AvailableQuantity);
        Assert.Equal(1, stock.ReservedQuantity);
    }

    [Fact]
    public async Task Attention_records_late_results_without_resuming_saga()
    {
        using var rig = new SagaTestRig(PaymentSimulation.UnknownOutcome);
        var saga = await rig.PlaceOrderAsync(await rig.GetDonutAsync());
        var engine = rig.OrderServices.GetRequiredService<OrderSagaEngine>();
        var now = DateTimeOffset.UtcNow;

        engine.HandlePaymentCompleted(new PaymentCompletedEvent(saga.OrderId, saga.SagaId, "late", now));
        engine.HandlePaymentFailed(new PaymentFailedEvent(saga.OrderId, saga.SagaId, "late",
            ErrorKind.Transient, false, now));
        engine.HandlePaymentCancelled(new PaymentCancelledEvent(saga.OrderId, saga.SagaId, true, true, "late", now));
        engine.HandleInventoryReleased(new InventoryReleasedEvent(saga.OrderId, saga.SagaId, true, "late", now));
        Assert.Equal(0, engine.RunWatchdogSweep());
        var current = await rig.OrderClient.GetFromJsonAsync<OrderSagaSnapshot>($"/orders/{saga.OrderId}");
        Assert.Equal(SagaState.NeedsAttention, current!.State);
        Assert.Contains(current.AuditTrail, entry => entry.EventType == nameof(PaymentCompletedEvent));
        Assert.Contains(current.AuditTrail, entry => entry.EventType == nameof(PaymentCancelledEvent));
        Assert.Contains(current.AuditTrail, entry => entry.EventType == nameof(InventoryReleasedEvent));
        Assert.Equal(0, rig.InventoryReleaseAttempts);
    }

    [Fact]
    public async Task Late_payment_success_during_compensation_requires_review()
    {
        using var rig = new SagaTestRig(PaymentSimulation.None, dropInitialInventoryReserve: true);
        var accepted = await rig.SubmitOrderAsync(await rig.GetDonutAsync());
        var store = rig.OrderServices.GetRequiredService<OrderSagaStore>();
        Assert.True(store.TryGetByOrderId(accepted.OrderId, out var saga));
        saga!.State = SagaState.InventoryReleased;
        store.Save(saga);

        rig.OrderServices.GetRequiredService<OrderSagaEngine>().HandlePaymentCompleted(
            new PaymentCompletedEvent(saga.OrderId, saga.SagaId, "late-success", DateTimeOffset.UtcNow));

        Assert.Equal(SagaState.NeedsAttention, saga.State);
        var incidents = await rig.OrderClient.GetFromJsonAsync<OperatorIncidentResponse[]>(
            "/orders/operations/incidents");
        Assert.Contains(incidents!, incident =>
            incident.OrderId == saga.OrderId && incident.IncidentType == nameof(PaymentCompletedEvent));
    }

    [Theory]
    [InlineData(0, "Sent", 1)]
    [InlineData(1, "Sent", 2)]
    [InlineData(3, "Failed", 2)]
    public async Task Incident_email_is_sent_or_retried_with_a_bounded_failure(
        int failures, string expectedStatus, int expectedAttempts)
    {
        var sender = new TestIncidentEmailSender(failures);
        using var rig = new SagaTestRig(PaymentSimulation.UnknownOutcome, emailSender: sender);
        var saga = await rig.PlaceOrderAsync(await rig.GetDonutAsync());
        Assert.Equal(SagaState.NeedsAttention, saga.State);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        OperatorIncidentResponse? incident = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var incidents = await rig.OrderClient.GetFromJsonAsync<OperatorIncidentResponse[]>(
                "/orders/operations/incidents");
            incident = incidents!.SingleOrDefault(item => item.OrderId == saga.OrderId);
            if (incident?.EmailStatus == expectedStatus) break;
            await Task.Delay(50);
        }

        Assert.NotNull(incident);
        Assert.Equal(expectedStatus, incident!.EmailStatus);
        Assert.Equal(expectedAttempts, incident.EmailAttempts);
        Assert.Equal(expectedAttempts, sender.Attempts);
        Assert.Equal(saga.OrderId, sender.LastOrderId);
        Assert.Equal("PaymentFailedEvent", sender.LastIncidentType);
    }

    [Fact]
    public void Enabled_email_alerts_require_valid_configuration()
    {
        new EmailAlertOptions().Validate();
        Assert.Throws<InvalidOperationException>(() => new EmailAlertOptions { Enabled = true }.Validate());
        Assert.Throws<InvalidOperationException>(() => new EmailAlertOptions
        {
            Enabled = true,
            Host = "localhost",
            From = "sender@example.test",
            To = "operator@example.test",
            Username = "user"
        }.Validate());
    }

    [Fact]
    public async Task Inconsistent_order_also_queues_an_email_alert()
    {
        var sender = new TestIncidentEmailSender(0);
        using var rig = new SagaTestRig(PaymentSimulation.None, emailSender: sender);
        var saga = await rig.PlaceOrderAsync(await rig.GetDonutAsync());
        Assert.Equal(SagaState.Completed, saga.State);
        rig.OrderServices.GetRequiredService<OrderSagaEngine>().HandlePaymentFailed(
            new PaymentFailedEvent(saga.OrderId, saga.SagaId, "Conflicting event",
                ErrorKind.Transient, false, DateTimeOffset.UtcNow));

        await using (var database = await rig.OrderServices
            .GetRequiredService<IDbContextFactory<OrderDbContext>>().CreateDbContextAsync())
        {
            Assert.Equal(SagaState.Inconsistent,
                (await database.Orders.SingleAsync(order => order.OrderId == saga.OrderId)).State);
            Assert.Contains(await database.OperatorIncidents.ToListAsync(),
                incident => incident.OrderId == saga.OrderId && incident.IncidentType == "InconsistentState");
            var message = await database.Set<OutboxMessageEntity>()
                .SingleAsync(entry => entry.RoutingKey == SagaRoutingKeys.SagaInconsistent);
            var inconsistent = JsonSerializer.Deserialize<SagaInconsistentEvent>(
                message.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Equal(SagaState.Completed, inconsistent!.CurrentTerminalState);
            Assert.Equal(nameof(PaymentFailedEvent), inconsistent.ConflictingEventType);
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (sender.Attempts == 0 && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(50);
        Assert.Equal(1, sender.Attempts);
        Assert.Equal(saga.OrderId, sender.LastOrderId);
        Assert.Equal("InconsistentState", sender.LastIncidentType);
    }

    [Fact]
    public async Task Queued_incident_email_is_sent_after_service_restart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "donut-email-restart", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "orders.db");
        var databaseOptions = new DbContextOptionsBuilder<OrderDbContext>()
            .UseSqlite($"Data Source={databasePath}").Options;
        var incidentId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        try
        {
            await using (var database = new OrderDbContext(databaseOptions))
            {
                await database.Database.EnsureCreatedAsync();
                database.OperatorIncidents.Add(new OperatorIncidentEntity
                {
                    IncidentId = incidentId,
                    OrderId = orderId,
                    SagaId = Guid.NewGuid(),
                    IncidentType = "NeedsAttention",
                    Details = "Previously queued",
                    CreatedAt = DateTimeOffset.UtcNow
                });
                database.IncidentEmails.Add(new IncidentEmailEntity
                {
                    IncidentId = incidentId,
                    NextAttemptAt = DateTimeOffset.UtcNow
                });
                await database.SaveChangesAsync();
            }

            var sender = new TestIncidentEmailSender(0);
            using var loggerFactory = LoggerFactory.Create(_ => { });
            var transport = new InMemoryEventTransport(loggerFactory.CreateLogger<InMemoryEventTransport>());
            using var factory = new OrderApplicationFactory(databasePath, transport, 0, emailSender: sender);
            using var client = factory.CreateClient();
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            string? status = null;
            while (DateTimeOffset.UtcNow < deadline)
            {
                await using var database = new OrderDbContext(databaseOptions);
                status = (await database.IncidentEmails.AsNoTracking().SingleAsync()).Status;
                if (status == "Sent") break;
                await Task.Delay(50);
            }

            Assert.Equal("Sent", status);
            Assert.Equal(1, sender.Attempts);
            Assert.Equal(orderId, sender.LastOrderId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Unknown_payment_outcome_with_pending_cancel_cannot_be_resolved_as_success()
    {
        using var rig = new SagaTestRig(PaymentSimulation.UnknownOutcome);
        var donut = await rig.GetDonutAsync();
        var saga = await rig.PlaceOrderAsync(donut);
        var payment = Assert.Single(await rig.GetPaymentsAsync());
        var now = DateTimeOffset.UtcNow;
        using var cancelResponse = await rig.PaymentClient.PostAsJsonAsync(
            "/payments/commands/cancel",
            new MessageEnvelope<CancelPaymentPayload>(
                Guid.NewGuid(), saga.SagaId, now, now.AddMinutes(1),
                $"cancel-pay:{saga.SagaId}", 0,
                new CancelPaymentPayload(saga.OrderId, payment.IdempotencyKey, "Operator requested cancellation")));
        Assert.Equal(HttpStatusCode.OK, cancelResponse.StatusCode);
        payment = await rig.WaitForPaymentAsync(record => record.CancelRequested);

        Assert.Equal(SagaState.NeedsAttention, saga.State);
        var incidents = await rig.OrderClient.GetFromJsonAsync<OperatorIncidentResponse[]>(
            "/orders/operations/incidents");
        Assert.Contains(incidents!, incident =>
            incident.SagaId == saga.SagaId &&
            incident.IncidentType == nameof(PaymentFailedEvent));
        var status = await rig.PaymentClient.GetFromJsonAsync<PaymentRecord>(
            $"/payments/{Uri.EscapeDataString(payment.IdempotencyKey)}");
        Assert.Equal(PaymentStatus.PendingReconciliation, status!.Status);

        using var response = await rig.PaymentClient.PostAsJsonAsync(
            "/payments/reconcile",
            new ResolvePaymentReconciliationRequest(
                payment.IdempotencyKey,
                PaymentStatus.Succeeded,
                "Provider inquiry confirmed success."));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var stillNeedsAttention = await rig.OrderClient.GetFromJsonAsync<OrderSagaSnapshot>(
            $"/orders/{saga.OrderId}");
        Assert.Equal(SagaState.NeedsAttention, stillNeedsAttention!.State);
        var reconciledPayment = await rig.PaymentClient.GetFromJsonAsync<PaymentRecord>(
            $"/payments/{Uri.EscapeDataString(payment.IdempotencyKey)}");
        Assert.Equal(PaymentStatus.PendingReconciliation, reconciledPayment!.Status);
    }

    [Fact]
    public async Task Confirmed_payment_cancellation_requires_operator_to_resume_compensation()
    {
        using var rig = new SagaTestRig(PaymentSimulation.UnknownOutcome);
        var donut = await rig.GetDonutAsync();
        var saga = await rig.PlaceOrderAsync(donut);
        var payment = Assert.Single(await rig.GetPaymentsAsync());

        using var response = await rig.PaymentClient.PostAsJsonAsync(
            "/payments/reconcile",
            new ResolvePaymentReconciliationRequest(
                payment.IdempotencyKey,
                PaymentStatus.Cancelled,
                "Provider inquiry confirmed cancellation."));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        OrderSagaSnapshot? observed = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            observed = await rig.OrderClient.GetFromJsonAsync<OrderSagaSnapshot>($"/orders/{saga.OrderId}");
            if (observed!.AuditTrail.Any(entry => entry.EventType == nameof(PaymentCancelledEvent)))
                break;
            await Task.Delay(25);
        }
        Assert.Equal(SagaState.NeedsAttention, observed!.State);
        Assert.Contains(observed.AuditTrail, entry => entry.EventType == nameof(PaymentCancelledEvent));
        Assert.Equal(0, rig.InventoryReleaseAttempts);

        using var unsafeResolution = await rig.OrderClient.PostAsJsonAsync(
            $"/orders/{saga.OrderId}/resolve-attention",
            new ResolveAttentionRequest(SagaState.Cancelled, "Not yet verified"));
        Assert.Equal(HttpStatusCode.BadRequest, unsafeResolution.StatusCode);

        using var resume = await rig.OrderClient.PostAsJsonAsync(
            $"/orders/{saga.OrderId}/resolve-attention",
            new ResolveAttentionRequest(
                SagaState.InventoryReleased, "PSP cancellation and stock reservation verified",
                PaymentNotChargedConfirmed: true, InventoryReservationConfirmed: true));
        Assert.Equal(HttpStatusCode.OK, resume.StatusCode);
        var cancelled = await rig.WaitForOrderAsync(saga.OrderId, SagaState.Cancelled);
        Assert.Contains(cancelled.AuditTrail, entry =>
            entry.EventType == nameof(PaymentCancelledEvent));
        var currentStock = await rig.GetDonutAsync();
        Assert.Equal(100, currentStock.AvailableQuantity);
        Assert.Equal(0, currentStock.ReservedQuantity);
    }

    [Fact]
    public async Task Provider_reconciliation_does_not_resume_a_saga_needing_attention()
    {
        var provider = new SuccessfulInquiryPaymentProvider();
        using var rig = new SagaTestRig(
            PaymentSimulation.UnknownOutcome,
            paymentProvider: provider);
        var donut = await rig.GetDonutAsync();

        var acceptedSaga = await rig.PlaceOrderAsync(donut);
        await rig.PaymentServices.GetRequiredService<PaymentEngine>()
            .ReconcilePendingAsync(CancellationToken.None);
        var payment = await rig.WaitForPaymentAsync(record => record.Status == PaymentStatus.Succeeded);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        OrderSagaSnapshot? saga = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            saga = await rig.OrderClient.GetFromJsonAsync<OrderSagaSnapshot>($"/orders/{acceptedSaga.OrderId}");
            if (saga!.AuditTrail.Any(entry => entry.EventType == nameof(PaymentCompletedEvent))) break;
            await Task.Delay(25);
        }

        Assert.Equal(SagaState.NeedsAttention, saga!.State);
        Assert.Equal(1, provider.InquiryAttempts);
        Assert.Equal(0, provider.CancellationAttempts);
        Assert.Contains(saga.AuditTrail, entry =>
            entry.EventType == nameof(PaymentCompletedEvent));
        Assert.False(payment.CancelRequested);

        var currentStock = await rig.GetDonutAsync();
        Assert.Equal(99, currentStock.AvailableQuantity);
        Assert.Equal(1, currentStock.ReservedQuantity);
    }

    [Fact]
    public async Task Pending_provider_inquiry_does_not_emit_a_confirmed_payment_failure()
    {
        using var rig = new SagaTestRig(
            PaymentSimulation.UnknownOutcome, paymentProvider: new PendingInquiryPaymentProvider());
        var saga = await rig.PlaceOrderAsync(await rig.GetDonutAsync());
        await using var database = await rig.PaymentServices
            .GetRequiredService<IDbContextFactory<PaymentDbContext>>().CreateDbContextAsync();
        var initialFailures = await database.Set<OutboxMessageEntity>()
            .CountAsync(entry => entry.RoutingKey == SagaRoutingKeys.PaymentFailed);

        await rig.PaymentServices.GetRequiredService<PaymentEngine>()
            .ReconcilePendingAsync(CancellationToken.None);

        Assert.Equal(PaymentStatus.PendingReconciliation, Assert.Single(await rig.GetPaymentsAsync()).Status);
        Assert.Equal(initialFailures, await database.Set<OutboxMessageEntity>()
            .CountAsync(entry => entry.RoutingKey == SagaRoutingKeys.PaymentFailed));
        var order = await rig.OrderClient.GetFromJsonAsync<OrderSagaSnapshot>($"/orders/{saga.OrderId}");
        Assert.Equal(SagaState.NeedsAttention, order!.State);
    }

    [Fact]
    public async Task Missing_payment_record_does_not_confirm_best_effort_cancellation()
    {
        using var rig = new SagaTestRig(PaymentSimulation.None);
        var now = DateTimeOffset.UtcNow;
        var orderId = Guid.NewGuid();
        var sagaId = Guid.NewGuid();
        var cancel = new MessageEnvelope<CancelPaymentPayload>(
            Guid.NewGuid(),
            sagaId,
            now,
            now.AddMinutes(1),
            $"cancel:pay:{sagaId}",
            0,
            new CancelPaymentPayload(
                orderId,
                $"pay:{sagaId}",
                "Best-effort compensation",
                IsBestEffort: true));

        using var response = await rig.PaymentClient.PostAsJsonAsync(
            "/payments/commands/cancel",
            cancel);
        var result = await response.Content.ReadFromJsonAsync<PaymentCancelledEvent>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(result!.Succeeded);
        Assert.Contains("cannot be confirmed", result.Note);
        Assert.Empty(await rig.GetPaymentsAsync());
    }

    [Fact]
    public async Task Stripe_cancellation_refunds_a_confirmed_payment_with_its_own_idempotency_key()
    {
        var handler = new SequenceHttpMessageHandler(
            JsonResponse(HttpStatusCode.OK, new { id = "pi_confirmed", status = "succeeded" }),
            JsonResponse(HttpStatusCode.OK, new { id = "re_confirmed", status = "succeeded" }));
        var provider = CreateStripeProvider(handler);

        var result = await provider.CancelAsync(
            "pi_confirmed",
            "cancel:pay:test",
            CancellationToken.None);

        Assert.Equal(PaymentStatus.Cancelled, result.Status);
        Assert.Collection(
            handler.Requests,
            inquiry =>
            {
                Assert.Equal(HttpMethod.Get, inquiry.Method);
                Assert.Equal("/v1/payment_intents/pi_confirmed", inquiry.Path);
            },
            refund =>
            {
                Assert.Equal(HttpMethod.Post, refund.Method);
                Assert.Equal("/v1/refunds", refund.Path);
                Assert.Equal("cancel:pay:test", refund.IdempotencyKey);
                Assert.Contains("payment_intent=pi_confirmed", refund.Body);
            });
    }

    [Fact]
    public async Task Stripe_cancellation_cancels_an_uncaptured_payment_intent()
    {
        var handler = new SequenceHttpMessageHandler(
            JsonResponse(HttpStatusCode.OK, new { id = "pi_uncaptured", status = "requires_capture" }),
            JsonResponse(HttpStatusCode.OK, new { id = "pi_uncaptured", status = "canceled" }));
        var provider = CreateStripeProvider(handler);

        var result = await provider.CancelAsync(
            "pi_uncaptured",
            "cancel:pay:test",
            CancellationToken.None);

        Assert.Equal(PaymentStatus.Cancelled, result.Status);
        Assert.Collection(
            handler.Requests,
            inquiry =>
            {
                Assert.Equal(HttpMethod.Get, inquiry.Method);
                Assert.Equal("/v1/payment_intents/pi_uncaptured", inquiry.Path);
            },
            cancel =>
            {
                Assert.Equal(HttpMethod.Post, cancel.Method);
                Assert.Equal("/v1/payment_intents/pi_uncaptured/cancel", cancel.Path);
                Assert.Equal("cancel:pay:test", cancel.IdempotencyKey);
            });
    }

    private static StripeTestPaymentProvider CreateStripeProvider(HttpMessageHandler handler)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new PaymentProviderOptions
        {
            Type = "Stripe",
            Stripe = new StripePaymentProviderOptions { SecretKey = "sk_test_example" }
        });
        return new StripeTestPaymentProvider(new HttpClient(handler), options);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, object body) =>
        new(status) { Content = JsonContent.Create(body) };

    [Fact]
    public async Task Expired_payment_command_is_not_processed()
    {
        using var rig = new SagaTestRig(PaymentSimulation.None);
        var now = DateTimeOffset.UtcNow;
        var command = new MessageEnvelope<ProcessPaymentPayload>(
            Guid.NewGuid(),
            Guid.NewGuid(),
            now.AddMinutes(-2),
            now.AddMinutes(-1),
            "pay:expired-test",
            0,
            new ProcessPaymentPayload(Guid.NewGuid(), 12.50m, "USD"));

        using var response = await rig.PaymentClient.PostAsJsonAsync(
            "/payments/commands/process",
            command);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payments = await rig.GetPaymentsAsync();
        Assert.Empty(payments);
        var outcome = await response.Content.ReadFromJsonAsync<PaymentFailedEvent>();
        Assert.Contains("expired", outcome!.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Repeated_payment_command_with_same_idempotency_key_is_processed_once()
    {
        using var rig = new SagaTestRig(PaymentSimulation.None);
        var now = DateTimeOffset.UtcNow;
        var command = new MessageEnvelope<ProcessPaymentPayload>(
            Guid.NewGuid(),
            Guid.NewGuid(),
            now,
            now.AddMinutes(1),
            "pay:duplicate-test",
            0,
            new ProcessPaymentPayload(Guid.NewGuid(), 12.50m, "USD"));

        using var firstResponse = await rig.PaymentClient.PostAsJsonAsync(
            "/payments/commands/process",
            command);
        using var secondResponse = await rig.PaymentClient.PostAsJsonAsync(
            "/payments/commands/process",
            command);

        var first = await firstResponse.Content.ReadFromJsonAsync<PaymentCompletedEvent>();
        var second = await secondResponse.Content.ReadFromJsonAsync<PaymentCompletedEvent>();
        Assert.Equal(first!.ExternalTransactionId, second!.ExternalTransactionId);
        Assert.Single(await rig.GetPaymentsAsync());

        using var duplicateResolution = await rig.PaymentClient.PostAsJsonAsync(
            "/payments/reconcile",
            new ResolvePaymentReconciliationRequest(
                "pay:duplicate-test",
                PaymentStatus.Succeeded));
        using var invalidResolution = await rig.PaymentClient.PostAsJsonAsync(
            "/payments/reconcile",
            new ResolvePaymentReconciliationRequest(
                "pay:duplicate-test",
                PaymentStatus.PendingReconciliation));
        Assert.Equal(HttpStatusCode.Conflict, duplicateResolution.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalidResolution.StatusCode);
    }

    [Fact]
    public async Task Best_effort_cancel_confirms_payment_provider_cancellation()
    {
        using var rig = new SagaTestRig(PaymentSimulation.None);
        var now = DateTimeOffset.UtcNow;
        var orderId = Guid.NewGuid();
        var sagaId = Guid.NewGuid();
        var paymentKey = $"pay:{sagaId}";
        var payment = new MessageEnvelope<ProcessPaymentPayload>(
            Guid.NewGuid(),
            sagaId,
            now,
            now.AddMinutes(1),
            paymentKey,
            0,
            new ProcessPaymentPayload(orderId, 12.50m, "USD"));
        using var processResponse = await rig.PaymentClient.PostAsJsonAsync(
            "/payments/commands/process",
            payment);
        Assert.Equal(HttpStatusCode.OK, processResponse.StatusCode);

        var cancel = new MessageEnvelope<CancelPaymentPayload>(
            Guid.NewGuid(),
            sagaId,
            now,
            now.AddMinutes(1),
            $"cancel:{paymentKey}",
            0,
            new CancelPaymentPayload(
                orderId,
                paymentKey,
                "Best-effort compensation",
                IsBestEffort: true));
        using var cancelResponse = await rig.PaymentClient.PostAsJsonAsync(
            "/payments/commands/cancel",
            cancel);
        var result = await cancelResponse.Content.ReadFromJsonAsync<PaymentCancelledEvent>();

        Assert.Equal(HttpStatusCode.OK, cancelResponse.StatusCode);
        Assert.True(result!.Succeeded);
        Assert.Equal(PaymentStatus.Cancelled, Assert.Single(await rig.GetPaymentsAsync()).Status);
    }

    [Fact]
    public async Task Watchdog_recovers_saga_after_initial_reserve_command_is_lost()
    {
        using var rig = new SagaTestRig(
            PaymentSimulation.None,
            maxRetries: 1,
            dropInitialInventoryReserve: true);
        var donut = await rig.GetDonutAsync();
        var accepted = await rig.SubmitOrderAsync(donut);

        await Task.Delay(TimeSpan.FromSeconds(5.2));
        using var watchdogResponse = await rig.OrderClient.PostAsync(
            "/orders/watchdog/run",
            content: null);
        Assert.Equal(HttpStatusCode.OK, watchdogResponse.StatusCode);
        var watchdogResult = await watchdogResponse.Content
            .ReadFromJsonAsync<WatchdogSweepResponse>();
        Assert.Equal(1, watchdogResult!.AffectedSagas);

        var recovered = await rig.WaitForOrderAsync(accepted.OrderId, SagaState.Completed);
        Assert.Contains(recovered.AuditTrail, entry =>
            entry.EventType == "WatchdogRetryScheduled");
    }

    [Fact]
    public async Task Late_inventory_failure_does_not_clear_attention_or_create_false_inconsistency()
    {
        using var rig = new SagaTestRig(PaymentSimulation.None, dropInitialInventoryReserve: true);
        var accepted = await rig.SubmitOrderAsync(await rig.GetDonutAsync());
        var store = rig.OrderServices.GetRequiredService<OrderSagaStore>();
        Assert.True(store.TryGetByOrderId(accepted.OrderId, out var saga));
        var now = DateTimeOffset.UtcNow;
        var otherSaga = Guid.NewGuid();
        Guid ownMessageId;
        Guid otherMessageId;
        await using (var pendingDb = await rig.OrderServices
            .GetRequiredService<IDbContextFactory<OrderDbContext>>().CreateDbContextAsync())
        {
            var own = OutboxMessage.Create(SagaRoutingKeys.InventoryReserve,
                new MessageEnvelope<ReserveInventoryPayload>(
                    Guid.NewGuid(), saga!.SagaId, now, now.AddHours(1), $"reserve-inv:{saga.SagaId}", 0,
                    new ReserveInventoryPayload(saga.OrderId, saga.Items)), now, now.AddHours(1));
            var other = OutboxMessage.Create(SagaRoutingKeys.InventoryReserve,
                new MessageEnvelope<ReserveInventoryPayload>(
                    Guid.NewGuid(), otherSaga, now, now.AddHours(1), $"reserve-inv:{otherSaga}", 0,
                    new ReserveInventoryPayload(Guid.NewGuid(), saga.Items)), now, now.AddHours(1));
            ownMessageId = own.Id;
            otherMessageId = other.Id;
            pendingDb.Set<OutboxMessageEntity>().AddRange(own, other);
            await pendingDb.SaveChangesAsync();
        }
        saga!.StepTimeoutAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        var engine = rig.OrderServices.GetRequiredService<OrderSagaEngine>();
        Assert.Equal(1, engine.RunWatchdogSweep());
        Assert.Equal(SagaState.NeedsAttention, saga.State);
        await using (var checkDb = await rig.OrderServices
            .GetRequiredService<IDbContextFactory<OrderDbContext>>().CreateDbContextAsync())
        {
            Assert.False(await checkDb.Set<OutboxMessageEntity>().AnyAsync(message => message.Id == ownMessageId));
            Assert.True(await checkDb.Set<OutboxMessageEntity>().AnyAsync(message => message.Id == otherMessageId));
        }
        var retries = await rig.OrderClient.GetFromJsonAsync<AuditEntrySnapshot[]>(
            $"/orders/{saga.OrderId}/retries");
        Assert.Contains(retries!, entry => entry.EventType == "WatchdogRetriesExhausted");

        var lateFailure = new InventoryReservationFailedEvent(
            saga.OrderId, saga.SagaId, "Command expired", ErrorKind.Transient, DateTimeOffset.UtcNow);
        engine.HandleInventoryReservationFailed(lateFailure);
        Assert.Equal(SagaState.NeedsAttention, saga.State);

        Assert.True(engine.TryResolveAttention(
            saga.OrderId, new ResolveAttentionRequest(SagaState.Cancelled, "Reviewed",
                PaymentNotChargedConfirmed: true, NoInventoryReservationConfirmed: true), out _));
        engine.HandleInventoryReservationFailed(lateFailure);
        Assert.Equal(SagaState.Cancelled, saga.State);

        await using var database = await rig.OrderServices
            .GetRequiredService<IDbContextFactory<OrderDbContext>>().CreateDbContextAsync();
        Assert.Equal(SagaState.Cancelled,
            (await database.Orders.SingleAsync(order => order.OrderId == saga.OrderId)).State);
        Assert.DoesNotContain(await database.OperatorIncidents.ToListAsync(),
            incident => incident.IncidentType == "InconsistentState");
    }

    [Fact]
    public async Task Failed_inventory_compensation_escalates_and_keeps_stock_reserved()
    {
        using var rig = new SagaTestRig(
            PaymentSimulation.TransientFailure,
            failInventoryRelease: true);
        rig.AssertDatabaseIsolation();
        var donut = await rig.GetDonutAsync();

        var saga = await rig.PlaceOrderAsync(donut);

        Assert.Equal(SagaState.NeedsAttention, saga.State);
        Assert.Contains(saga.AuditTrail, entry =>
            entry.EventType == nameof(InventoryReleasedEvent) &&
            entry.StateAfter == SagaState.NeedsAttention &&
            entry.Details.Contains("requires operator attention", StringComparison.Ordinal));
        Assert.Equal(1, rig.InventoryReleaseAttempts);

        var currentStock = await rig.GetDonutAsync();
        Assert.Equal(99, currentStock.AvailableQuantity);
        Assert.Equal(1, currentStock.ReservedQuantity);
    }

    [Fact]
    public async Task Successful_order_completes_and_leaves_inventory_reserved()
    {
        using var rig = new SagaTestRig(PaymentSimulation.None);
        rig.AssertDatabaseIsolation();
        var donut = await rig.GetDonutAsync();

        var saga = await rig.PlaceOrderAsync(donut);

        Assert.Equal(SagaState.Completed, saga.State);
        Assert.Contains(saga.AuditTrail, entry =>
            entry.EventType == nameof(PaymentCompletedEvent));
        Assert.Single(await rig.GetPaymentsAsync());

        var currentStock = await rig.GetDonutAsync();
        Assert.Equal(99, currentStock.AvailableQuantity);
        Assert.Equal(1, currentStock.ReservedQuantity);
    }
}

internal enum PaymentSimulation
{
    None,
    TransientFailure,
    UnknownOutcome,
    PermanentFailure
}

internal sealed class SagaTestRig : IDisposable
{
    internal const string OperatorToken = "test-operator-token";

    private readonly string _databaseDirectory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly InMemoryEventTransport _transport;
    private readonly InventoryApplicationFactory _inventoryFactory;
    private readonly PaymentApplicationFactory _paymentFactory;
    private readonly OrderApplicationFactory _orderFactory;
    private readonly HttpClient _inventoryClient;
    private readonly HttpClient _paymentClient;
    private readonly HttpClient _orderClient;

    public int PaymentProcessAttempts =>
        _transport.GetPublishedCount(SagaRoutingKeys.PaymentProcess);

    public int InventoryReleaseAttempts =>
        _transport.GetPublishedCount(SagaRoutingKeys.InventoryRelease);

    public HttpClient InventoryClient => _inventoryClient;
    public HttpClient PaymentClient => _paymentClient;
    public HttpClient OrderClient => _orderClient;
    public IServiceProvider OrderServices => _orderFactory.Services;
    public IServiceProvider PaymentServices => _paymentFactory.Services;

    public SagaTestRig(
        PaymentSimulation paymentSimulation,
        int maxRetries = 0,
        bool failInventoryRelease = false,
        bool dropInitialInventoryReserve = false,
        IPaymentProvider? paymentProvider = null,
        IReadOnlyDictionary<string, int>? initialQuantities = null,
        bool enablePaymentSimulation = false,
        bool dropInitialPayment = false,
        IIncidentEmailSender? emailSender = null,
        HttpMessageHandler? imageHandler = null)
    {
        _databaseDirectory = Path.Combine(
            Path.GetTempPath(),
            "donut-saga-e2e",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_databaseDirectory);

        _loggerFactory = LoggerFactory.Create(_ => { });
        var dropReserve = dropInitialInventoryReserve;
        var dropPayment = dropInitialPayment;
        _transport = new InMemoryEventTransport(
            _loggerFactory.CreateLogger<InMemoryEventTransport>())
        {
            TransformBeforePublish = message =>
            {
                if (dropReserve && message.RoutingKey == SagaRoutingKeys.InventoryReserve)
                {
                    dropReserve = false;
                    return message with { RoutingKey = "inventory.reserve.dropped" };
                }

                if (dropPayment && message.RoutingKey == SagaRoutingKeys.PaymentProcess)
                {
                    dropPayment = false;
                    return message with { RoutingKey = "payment.process.dropped" };
                }

                return TransformMessage(message, paymentSimulation, failInventoryRelease);
            }
        };

        _inventoryFactory = new InventoryApplicationFactory(
            Path.Combine(_databaseDirectory, "inventory.db"),
            _transport,
            initialQuantities,
            imageHandler);
        _paymentFactory = new PaymentApplicationFactory(
            Path.Combine(_databaseDirectory, "payments.db"),
            _transport,
            maxRetries,
            paymentProvider);
        _inventoryClient = _inventoryFactory.CreateClient();
        _inventoryClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", OperatorToken);
        _paymentClient = _paymentFactory.CreateClient();
        _paymentClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", OperatorToken);

        _orderFactory = new OrderApplicationFactory(
            Path.Combine(_databaseDirectory, "orders.db"),
            _transport,
            maxRetries,
            enablePaymentSimulation,
            emailSender);
        _orderClient = _orderFactory.CreateClient();
        _orderClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", OperatorToken);
    }

    public async Task<DonutStockItem> GetDonutAsync()
    {
        var stock = await _inventoryClient.GetFromJsonAsync<DonutStockItem[]>("/inventory");
        return Assert.Single(stock!, item => item.Name == "Blood Orange Blaze");
    }

    public void AssertDatabaseIsolation()
    {
        AssertDatabasePath<InventoryDbContext>(
            _inventoryFactory.Services,
            Path.Combine(_databaseDirectory, "inventory.db"));
        AssertDatabasePath<PaymentDbContext>(
            _paymentFactory.Services,
            Path.Combine(_databaseDirectory, "payments.db"));
        AssertDatabasePath<OrderDbContext>(
            _orderFactory.Services,
            Path.Combine(_databaseDirectory, "orders.db"));
    }

    private static void AssertDatabasePath<TContext>(
        IServiceProvider services,
        string expectedPath)
        where TContext : DbContext
    {
        using var context = services
            .GetRequiredService<IDbContextFactory<TContext>>()
            .CreateDbContext();
        Assert.Equal(
            Path.GetFullPath(expectedPath),
            Path.GetFullPath(context.Database.GetDbConnection().DataSource),
            StringComparer.OrdinalIgnoreCase);
    }

    private static string ReadOutbox<TContext>(IServiceProvider services)
        where TContext : DbContext
    {
        using var scope = services.CreateScope();
        using var database = scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<TContext>>()
            .CreateDbContext();
        return string.Join(",", database.Set<OutboxMessageEntity>()
            .AsNoTracking()
            .Select(message => new
            {
                message.RoutingKey,
                message.NextAttemptAt,
                message.PublishedAt,
                message.Attempts,
                message.LastError
            })
            .AsEnumerable()
            .Select(message =>
                $"{message.RoutingKey}:{message.NextAttemptAt}:{message.PublishedAt}:{message.Attempts}:{message.LastError}"));
    }

    public async Task<OrderSagaSnapshot> PlaceOrderAsync(DonutStockItem donut)
    {
        var accepted = await SubmitOrderAsync(donut);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var saga = await _orderClient.GetFromJsonAsync<OrderSagaSnapshot>(
                $"/orders/{accepted.OrderId}");
            Assert.NotNull(saga);
            if (saga!.State is SagaState.Completed or SagaState.Cancelled or
                SagaState.NeedsAttention or SagaState.Inconsistent)
                return saga;

            await Task.Delay(25);
        }

        throw new TimeoutException(
            $"Saga {accepted.SagaId} did not reach a terminal or attention state. " +
            $"Published reserve={_transport.GetPublishedCount(SagaRoutingKeys.InventoryReserve)}, " +
            $"inventoryEvents={_transport.GetPublishedCount(SagaRoutingKeys.InventoryReserved) + _transport.GetPublishedCount(SagaRoutingKeys.InventoryReservationFailed)}, " +
            $"payment={_transport.GetPublishedCount(SagaRoutingKeys.PaymentProcess)}. " +
            $"OrderHosted={string.Join(",", _orderFactory.Services.GetServices<IHostedService>().Select(service => service.GetType().Name))}. " +
            $"OrderOutbox={ReadOutbox<OrderDbContext>(_orderFactory.Services)}; " +
            $"InventoryOutbox={ReadOutbox<InventoryDbContext>(_inventoryFactory.Services)}; " +
            $"PaymentOutbox={ReadOutbox<PaymentDbContext>(_paymentFactory.Services)}");
    }

    public async Task<AcceptedOrder> SubmitOrderAsync(DonutStockItem donut, string? paymentSimulation = null)
    {
        var request = new CreateOrderRequest(
            donut.Price,
            [new OrderItemDto(donut.DonutId, donut.Name, 1, donut.Price)],
            paymentSimulation);
        var path = paymentSimulation is null ? "/orders" : "/orders/simulate-payment";
        using var response = await _orderClient.PostAsJsonAsync(path, request);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var accepted = await response.Content.ReadFromJsonAsync<AcceptedOrder>();
        Assert.NotNull(accepted);
        return accepted!;
    }

    public async Task<PaymentRecord[]> GetPaymentsAsync()
    {
        var payments = await _paymentClient.GetFromJsonAsync<PaymentRecord[]>("/payments");
        return payments ?? [];
    }

    public async Task<PaymentRecord> WaitForPaymentAsync(Func<PaymentRecord, bool> predicate)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var payments = await GetPaymentsAsync();
            var matching = payments.FirstOrDefault(predicate);
            if (matching is not null)
                return matching;

            await Task.Delay(25);
        }

        throw new TimeoutException("Payment did not reach the expected state.");
    }

    public async Task<OrderSagaSnapshot> WaitForOrderAsync(Guid orderId, SagaState expectedState)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var saga = await _orderClient.GetFromJsonAsync<OrderSagaSnapshot>($"/orders/{orderId}");
            Assert.NotNull(saga);
            if (saga!.State == expectedState)
                return saga;

            await Task.Delay(25);
        }

        throw new TimeoutException($"Order {orderId} did not reach expected state {expectedState}.");
    }

    public void Dispose()
    {
        _orderClient.Dispose();
        _orderFactory.Dispose();
        _paymentClient.Dispose();
        _paymentFactory.Dispose();
        _inventoryClient.Dispose();
        _inventoryFactory.Dispose();
        _loggerFactory.Dispose();
        SqliteConnection.ClearAllPools();

        if (Directory.Exists(_databaseDirectory))
            Directory.Delete(_databaseDirectory, recursive: true);
    }

    private static BusMessage TransformMessage(
        BusMessage message,
        PaymentSimulation paymentSimulation,
        bool failInventoryRelease)
    {
        if (message.RoutingKey == SagaRoutingKeys.PaymentProcess &&
            paymentSimulation != PaymentSimulation.None)
        {
            var envelope = JsonNode.Parse(message.Body)!.AsObject();
            var payload = envelope["payload"]!.AsObject();
            payload["simulateFailure"] = paymentSimulation == PaymentSimulation.TransientFailure;
            payload["simulateUnknownOutcome"] = paymentSimulation == PaymentSimulation.UnknownOutcome;
            payload["simulatePermanentBusinessError"] = paymentSimulation == PaymentSimulation.PermanentFailure;
            return message with { Body = envelope.ToJsonString() };
        }

        if (message.RoutingKey == SagaRoutingKeys.InventoryRelease && failInventoryRelease)
        {
            var envelope = JsonNode.Parse(message.Body)!;
            var payload = envelope["payload"]!;
            var failedRelease = new InventoryReleasedEvent(
                Guid.Parse(payload["orderId"]!.GetValue<string>()),
                Guid.Parse(envelope["sagaId"]!.GetValue<string>()),
                Succeeded: false,
                "Injected compensation failure for the end-to-end test.",
                DateTimeOffset.UtcNow);
            return message with
            {
                RoutingKey = SagaRoutingKeys.InventoryReleased,
                Body = JsonSerializer.Serialize(failedRelease, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            };
        }

        return message;
    }
}

internal sealed record AcceptedOrder(Guid OrderId, Guid SagaId);
internal sealed record WatchdogSweepResponse(int AffectedSagas);
internal sealed record OrderSagaSnapshot(
    Guid OrderId,
    Guid SagaId,
    SagaState State,
    string? FailureReason,
    List<AuditEntrySnapshot> AuditTrail);
internal sealed record AuditEntrySnapshot(string EventType, SagaState? StateAfter, string Details);

internal sealed class InventoryApplicationFactory(
    string databasePath,
    InMemoryEventTransport transport,
    IReadOnlyDictionary<string, int>? initialQuantities = null,
    HttpMessageHandler? imageHandler = null)
    : WebApplicationFactory<InventoryService.IntegrationTestMarker>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["Operations:ApiToken"] = SagaTestRig.OperatorToken,
                ["Inventory:DefaultInitialQuantity"] = "100"
            };
            if (initialQuantities is not null)
            {
                foreach (var (name, quantity) in initialQuantities)
                    settings[$"Inventory:InitialQuantities:{name}"] =
                        quantity.ToString(CultureInfo.InvariantCulture);
            }

            configuration.AddInMemoryCollection(settings);
        });
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDbContextFactory<InventoryDbContext>>();
            services.RemoveAll<DbContextOptions<InventoryDbContext>>();
            services.RemoveAll<InventoryDbContext>();
            services.AddDbContextFactory<InventoryDbContext>(options =>
                options.UseSqlite($"Data Source={databasePath}"));
            services.RemoveAll<IEventTransport>();
            services.AddSingleton<IEventTransport>(transport);
            if (imageHandler is not null)
                services.AddHttpClient("firebaseImages").ConfigurePrimaryHttpMessageHandler(() => imageHandler);
            services.Configure<RabbitMqOptions>(options => options.OutboxPollIntervalMs = 10);
        });
    }
}

internal sealed class PaymentApplicationFactory(
    string databasePath,
    InMemoryEventTransport transport,
    int maxRetries,
    IPaymentProvider? paymentProvider)
    : WebApplicationFactory<PaymentService.IntegrationTestMarker>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Saga:MaxRetries"] = maxRetries.ToString(),
                ["Operations:ApiToken"] = SagaTestRig.OperatorToken
            }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDbContextFactory<PaymentDbContext>>();
            services.RemoveAll<DbContextOptions<PaymentDbContext>>();
            services.RemoveAll<PaymentDbContext>();
            services.AddDbContextFactory<PaymentDbContext>(options =>
                options.UseSqlite($"Data Source={databasePath}"));
            services.RemoveAll<IEventTransport>();
            services.AddSingleton<IEventTransport>(transport);
            if (paymentProvider is not null)
            {
                services.RemoveAll<IPaymentProvider>();
                services.AddSingleton(paymentProvider);
            }
            services.Configure<RabbitMqOptions>(options => options.OutboxPollIntervalMs = 10);
        });
    }
}

internal sealed class SuccessfulInquiryPaymentProvider : IPaymentProvider
{
    public int InquiryAttempts { get; private set; }
    public int CancellationAttempts { get; private set; }

    public Task<PaymentProviderResult> ProcessAsync(
        decimal amount,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("The test simulates an unknown initial outcome.");

    public Task<PaymentProviderResult?> GetStatusAsync(
        string? externalTransactionId,
        string idempotencyKey,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        InquiryAttempts++;
        return Task.FromResult<PaymentProviderResult?>(new PaymentProviderResult(
            "psp-confirmed-success",
            PaymentStatus.Succeeded,
            null,
            null));
    }

    public Task<PaymentProviderResult> CancelAsync(
        string externalTransactionId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        CancellationAttempts++;
        Assert.StartsWith("cancel:", idempotencyKey);
        return Task.FromResult(new PaymentProviderResult(
            externalTransactionId,
            PaymentStatus.Cancelled,
            null,
            null));
    }
}

internal sealed class PendingInquiryPaymentProvider : IPaymentProvider
{
    public Task<PaymentProviderResult> ProcessAsync(
        decimal amount, string currency, string idempotencyKey, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<PaymentProviderResult?> GetStatusAsync(
        string? externalTransactionId, string idempotencyKey, decimal amount,
        string currency, CancellationToken cancellationToken) =>
        Task.FromResult<PaymentProviderResult?>(new PaymentProviderResult(
            externalTransactionId, PaymentStatus.PendingReconciliation, ErrorKind.Transient,
            "Provider is still processing.", IsUnknownOutcome: true));

    public Task<PaymentProviderResult> CancelAsync(
        string externalTransactionId, string idempotencyKey, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

internal sealed class SequenceHttpMessageHandler(params HttpResponseMessage[] responses)
    : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _responses = new(responses);
    public List<CapturedHttpRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add(new CapturedHttpRequest(
            request.Method,
            request.RequestUri!.PathAndQuery,
            request.Headers.TryGetValues("Idempotency-Key", out var values)
                ? values.Single()
                : null,
            body));
        return _responses.Dequeue();
    }
}

internal sealed record CapturedHttpRequest(
    HttpMethod Method,
    string Path,
    string? IdempotencyKey,
    string Body);

internal sealed class OrderApplicationFactory(
    string databasePath,
    InMemoryEventTransport transport,
    int maxRetries,
    bool enablePaymentSimulation = false,
    IIncidentEmailSender? emailSender = null)
    : WebApplicationFactory<OrderService.IntegrationTestMarker>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Saga:MaxRetries"] = maxRetries.ToString(),
                ["Saga:BaseDelayMs"] = "1",
                ["Saga:MaxDelayMs"] = "1",
                ["Saga:WatchdogIntervalSeconds"] = "3600",
                ["Saga:DefaultCommandTtlSeconds"] = "5",
                ["Demo:EnablePaymentSimulation"] = enablePaymentSimulation.ToString(),
                ["EmailAlerts:Enabled"] = (emailSender is not null).ToString(),
                ["EmailAlerts:Host"] = "localhost",
                ["EmailAlerts:From"] = "sender@example.test",
                ["EmailAlerts:To"] = "operator@example.test",
                ["EmailAlerts:PollIntervalSeconds"] = "1",
                ["EmailAlerts:MaxAttempts"] = "2",
                ["EmailAlerts:BaseDelayMs"] = "10",
                ["EmailAlerts:MaxDelayMs"] = "10",
                ["Operations:ApiToken"] = SagaTestRig.OperatorToken
            }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDbContextFactory<OrderDbContext>>();
            services.RemoveAll<DbContextOptions<OrderDbContext>>();
            services.RemoveAll<OrderDbContext>();
            services.AddDbContextFactory<OrderDbContext>(options =>
                options.UseSqlite($"Data Source={databasePath}"));
            services.RemoveAll<IEventTransport>();
            services.AddSingleton<IEventTransport>(transport);
            if (emailSender is not null)
            {
                services.RemoveAll<IIncidentEmailSender>();
                services.AddSingleton(emailSender);
            }
            services.Configure<RabbitMqOptions>(options => options.OutboxPollIntervalMs = 10);
        });
    }
}

internal sealed class TestIncidentEmailSender(int failures) : IIncidentEmailSender
{
    private int _attempts;
    public int Attempts => Volatile.Read(ref _attempts);
    public Guid LastOrderId { get; private set; }
    public string? LastIncidentType { get; private set; }

    public Task SendAsync(OperatorIncidentEntity incident, CancellationToken cancellationToken)
    {
        LastOrderId = incident.OrderId;
        LastIncidentType = incident.IncidentType;
        var attempt = Interlocked.Increment(ref _attempts);
        if (attempt <= failures)
            throw new SmtpException("Simulated SMTP failure.");
        return Task.CompletedTask;
    }
}
