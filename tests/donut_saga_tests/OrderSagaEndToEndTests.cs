using System.Net;
using System.Net.Http.Json;
using System.Text;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using OrderService;
using PaymentService;

namespace DonutSaga.Tests;

public sealed class OrderSagaEndToEndTests
{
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
        using var rig = new SagaTestRig(
            PaymentSimulation.TransientFailure,
            maxRetries: 1);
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

        var payments = await rig.GetPaymentsAsync();
        var payment = Assert.Single(payments);
        Assert.Equal(PaymentStatus.Failed, payment.Status);

        var currentStock = await rig.GetDonutAsync();
        Assert.Equal(50, currentStock.AvailableQuantity);
        Assert.Equal(0, currentStock.ReservedQuantity);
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

        var currentStock = await rig.GetDonutAsync();
        Assert.Equal(49, currentStock.AvailableQuantity);
        Assert.Equal(1, currentStock.ReservedQuantity);
    }

    [Fact]
    public async Task Permanent_payment_failure_escalates_to_needs_attention()
    {
        using var rig = new SagaTestRig(PaymentSimulation.PermanentFailure);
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
        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.Equal(ErrorKind.PermanentBusinessError, payment.ErrorKind);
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
        Assert.Equal(49, currentStock.AvailableQuantity);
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
        Assert.Equal(49, currentStock.AvailableQuantity);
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
    private readonly string _databaseDirectory;
    private readonly InventoryApplicationFactory _inventoryFactory;
    private readonly PaymentApplicationFactory _paymentFactory;
    private readonly OrderApplicationFactory _orderFactory;
    private readonly HttpClient _inventoryClient;
    private readonly HttpClient _paymentClient;
    private readonly HttpClient _orderClient;

    public int PaymentProcessAttempts { get; private set; }
    public int InventoryReleaseAttempts { get; private set; }

    public HttpClient InventoryClient => _inventoryClient;

    public SagaTestRig(
        PaymentSimulation paymentSimulation,
        int maxRetries = 0,
        bool failInventoryRelease = false)
    {
        _databaseDirectory = Path.Combine(
            Path.GetTempPath(),
            "donut-saga-e2e",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_databaseDirectory);

        _inventoryFactory = new InventoryApplicationFactory(
            Path.Combine(_databaseDirectory, "inventory.db"));
        _paymentFactory = new PaymentApplicationFactory(
            Path.Combine(_databaseDirectory, "payments.db"));
        _inventoryClient = _inventoryFactory.CreateClient();
        _paymentClient = _paymentFactory.CreateClient();

        _orderFactory = new OrderApplicationFactory(
            Path.Combine(_databaseDirectory, "orders.db"),
            _inventoryFactory.Server,
            _paymentFactory.Server,
            paymentSimulation,
            failInventoryRelease,
            maxRetries,
            incrementPaymentAttempts: () => PaymentProcessAttempts++,
            incrementInventoryReleaseAttempts: () => InventoryReleaseAttempts++);
        _orderClient = _orderFactory.CreateClient();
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

    public async Task<OrderSagaSnapshot> PlaceOrderAsync(DonutStockItem donut)
    {
        var request = new CreateOrderRequest(
            donut.Price,
            [new OrderItemDto(donut.DonutId, donut.Name, 1, donut.Price)]);
        using var response = await _orderClient.PostAsJsonAsync("/orders", request);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var saga = await response.Content.ReadFromJsonAsync<OrderSagaSnapshot>();
        return Assert.IsType<OrderSagaSnapshot>(saga);
    }

    public async Task<PaymentRecord[]> GetPaymentsAsync()
    {
        var payments = await _paymentClient.GetFromJsonAsync<PaymentRecord[]>("/payments");
        return payments ?? [];
    }

    public void Dispose()
    {
        _orderClient.Dispose();
        _orderFactory.Dispose();
        _paymentClient.Dispose();
        _paymentFactory.Dispose();
        _inventoryClient.Dispose();
        _inventoryFactory.Dispose();

        SqliteConnection.ClearAllPools();

        if (Directory.Exists(_databaseDirectory))
            Directory.Delete(_databaseDirectory, recursive: true);
    }
}

internal sealed record OrderSagaSnapshot(
    Guid OrderId,
    SagaState State,
    string? FailureReason,
    List<AuditEntrySnapshot> AuditTrail);

internal sealed record AuditEntrySnapshot(
    string EventType,
    SagaState? StateAfter,
    string Details);

internal sealed class InventoryApplicationFactory(string databasePath)
    : WebApplicationFactory<InventoryService.IntegrationTestMarker>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDbContextFactory<InventoryDbContext>>();
            services.RemoveAll<DbContextOptions<InventoryDbContext>>();
            services.RemoveAll<InventoryDbContext>();
            services.AddDbContextFactory<InventoryDbContext>(options =>
                options.UseSqlite($"Data Source={databasePath}"));
        });
    }
}

internal sealed class PaymentApplicationFactory(string databasePath)
    : WebApplicationFactory<PaymentService.IntegrationTestMarker>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDbContextFactory<PaymentDbContext>>();
            services.RemoveAll<DbContextOptions<PaymentDbContext>>();
            services.RemoveAll<PaymentDbContext>();
            services.AddDbContextFactory<PaymentDbContext>(options =>
                options.UseSqlite($"Data Source={databasePath}"));
        });
    }
}

internal sealed class OrderApplicationFactory(
    string databasePath,
    TestServer inventoryServer,
    TestServer paymentServer,
    PaymentSimulation paymentSimulation,
    bool failInventoryRelease,
    int maxRetries,
    Action incrementPaymentAttempts,
    Action incrementInventoryReleaseAttempts)
    : WebApplicationFactory<OrderService.IntegrationTestMarker>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServiceEndpoints:InventoryServiceUrl"] = "http://inventory.test",
                ["ServiceEndpoints:PaymentServiceUrl"] = "http://payments.test",
                ["Saga:MaxRetries"] = maxRetries.ToString(),
                ["Saga:BaseDelayMs"] = "1",
                ["Saga:MaxDelayMs"] = "1",
                ["Saga:WatchdogIntervalSeconds"] = "3600"
            }));

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDbContextFactory<OrderDbContext>>();
            services.RemoveAll<DbContextOptions<OrderDbContext>>();
            services.RemoveAll<OrderDbContext>();
            services.AddDbContextFactory<OrderDbContext>(options =>
                options.UseSqlite($"Data Source={databasePath}"));

            services.RemoveAll<SagaOrchestrator>();
            services.AddSingleton<HttpClient>(_ => new HttpClient(
                new ServiceRoutingHandler(
                    inventoryServer,
                    paymentServer,
                    paymentSimulation,
                    failInventoryRelease,
                    incrementPaymentAttempts,
                    incrementInventoryReleaseAttempts),
                disposeHandler: true));
            services.AddTransient(serviceProvider => new SagaOrchestrator(
                serviceProvider.GetRequiredService<OrderSagaEngine>(),
                serviceProvider.GetRequiredService<HttpClient>(),
                serviceProvider.GetRequiredService<IOptions<ServiceEndpointsOptions>>(),
                serviceProvider.GetRequiredService<IOptions<SagaOptions>>(),
                serviceProvider.GetRequiredService<ILogger<SagaOrchestrator>>()));
        });
    }
}

internal sealed class ServiceRoutingHandler : HttpMessageHandler
{
    private readonly HttpMessageInvoker _inventory;
    private readonly HttpMessageInvoker _payments;
    private readonly PaymentSimulation _paymentSimulation;
    private readonly bool _failInventoryRelease;
    private readonly Action _incrementPaymentAttempts;
    private readonly Action _incrementInventoryReleaseAttempts;

    public ServiceRoutingHandler(
        TestServer inventoryServer,
        TestServer paymentServer,
        PaymentSimulation paymentSimulation,
        bool failInventoryRelease,
        Action incrementPaymentAttempts,
        Action incrementInventoryReleaseAttempts)
    {
        _inventory = new HttpMessageInvoker(inventoryServer.CreateHandler());
        _payments = new HttpMessageInvoker(paymentServer.CreateHandler());
        _paymentSimulation = paymentSimulation;
        _failInventoryRelease = failInventoryRelease;
        _incrementPaymentAttempts = incrementPaymentAttempts;
        _incrementInventoryReleaseAttempts = incrementInventoryReleaseAttempts;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath
            ?? throw new InvalidOperationException("Downstream request has no URI.");

        if (path == "/payments/commands/process")
        {
            _incrementPaymentAttempts();
            await ApplyPaymentSimulationAsync(request, cancellationToken);
            return await SendToServerAsync(request, _payments, "payments.test", cancellationToken);
        }

        if (path == "/inventory/commands/release")
        {
            _incrementInventoryReleaseAttempts();
            if (_failInventoryRelease)
                return await CreateFailedReleaseResponseAsync(request, cancellationToken);
        }

        if (request.RequestUri.Host == "inventory.test")
            return await SendToServerAsync(request, _inventory, "inventory.test", cancellationToken);
        if (request.RequestUri.Host == "payments.test")
            return await SendToServerAsync(request, _payments, "payments.test", cancellationToken);

        throw new InvalidOperationException($"Unexpected downstream host: {request.RequestUri.Host}");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inventory.Dispose();
            _payments.Dispose();
        }

        base.Dispose(disposing);
    }

    private async Task ApplyPaymentSimulationAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (_paymentSimulation == PaymentSimulation.None)
            return;

        var body = await request.Content!.ReadAsStringAsync(cancellationToken);
        var envelope = JsonNode.Parse(body)!.AsObject();
        var payload = envelope["payload"]!.AsObject();
        payload["simulateFailure"] = _paymentSimulation == PaymentSimulation.TransientFailure;
        payload["simulateUnknownOutcome"] = _paymentSimulation == PaymentSimulation.UnknownOutcome;
        payload["simulatePermanentBusinessError"] = _paymentSimulation == PaymentSimulation.PermanentFailure;

        request.Content.Dispose();
        request.Content = new StringContent(
            envelope.ToJsonString(),
            Encoding.UTF8,
            "application/json");
    }

    private async Task<HttpResponseMessage> CreateFailedReleaseResponseAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = await request.Content!.ReadAsStringAsync(cancellationToken);
        var envelope = JsonNode.Parse(body)!;
        var payload = envelope["payload"]!;
        var failedRelease = new InventoryReleasedEvent(
            Guid.Parse(payload["orderId"]!.GetValue<string>()),
            Guid.Parse(envelope["sagaId"]!.GetValue<string>()),
            Succeeded: false,
            "Injected compensation failure for the end-to-end test.",
            DateTimeOffset.UtcNow);

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(failedRelease)
        };
    }

    private static Task<HttpResponseMessage> SendToServerAsync(
        HttpRequestMessage request,
        HttpMessageInvoker server,
        string host,
        CancellationToken cancellationToken)
    {
        request.RequestUri = new Uri(
            $"http://localhost{request.RequestUri!.PathAndQuery}");
        request.Headers.Host = host;
        return server.SendAsync(request, cancellationToken);
    }
}
