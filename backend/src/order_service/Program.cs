using BuildingBlocks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;
using OrderService;

var builder = WebApplication.CreateBuilder(args);

var databasePath = Path.Combine(builder.Environment.ContentRootPath, "orders.db");
var connectionString = builder.Configuration.GetConnectionString("Orders")
    ?? $"Data Source={databasePath}";

builder.Services.Configure<SagaOptions>(builder.Configuration.GetSection(SagaOptions.SectionName));
builder.Services.Configure<ServiceEndpointsOptions>(builder.Configuration.GetSection(ServiceEndpointsOptions.SectionName));
builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.Configure<EmailAlertOptions>(builder.Configuration.GetSection("EmailAlerts"));
builder.Services.AddDbContextFactory<OrderDbContext>(options =>
    options.UseSqlite(connectionString));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<OrderSagaStore>();
builder.Services.AddSingleton<OrderSagaEngine>();
builder.Services.AddSingleton<IEventTransport, RabbitMqEventTransport>();
builder.Services.AddHostedService<OrderWatchdogWorker>();
builder.Services.AddHostedService<OutboxDispatcher<OrderDbContext>>();
builder.Services.AddHostedService<OrderMessageConsumer>();
builder.Services.AddSingleton<IIncidentEmailSender, SmtpIncidentEmailSender>();
builder.Services.AddHostedService<IncidentEmailWorker>();

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyHeader()
              .AllowAnyMethod();
    });
});

var app = builder.Build();
app.Services.GetRequiredService<IOptions<EmailAlertOptions>>().Value.Validate();
var operatorToken = app.Configuration["Operations:ApiToken"];
if (string.IsNullOrWhiteSpace(operatorToken))
    app.Logger.LogWarning("Operations:ApiToken is not configured; operator endpoints will return 503.");

await using (var scope = app.Services.CreateAsyncScope())
{
    var database = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
    await database.Database.EnsureCreatedAsync();
}
var orderDbFactory = app.Services.GetRequiredService<IDbContextFactory<OrderDbContext>>();
await OutboxMessage.EnsureStorageAsync(orderDbFactory);
await OutboxMessage.EnsureColumnAsync(
    orderDbFactory, "Orders", "PaymentSimulation", "TEXT NULL");
await using (var database = await orderDbFactory.CreateDbContextAsync())
{
    await database.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS "OperatorIncidents" (
            "IncidentId" TEXT NOT NULL CONSTRAINT "PK_OperatorIncidents" PRIMARY KEY,
            "OrderId" TEXT NOT NULL,
            "SagaId" TEXT NOT NULL,
            "IncidentType" TEXT NOT NULL,
            "Details" TEXT NOT NULL,
            "CreatedAt" TEXT NOT NULL,
            "IsResolved" INTEGER NOT NULL,
            "ResolutionNote" TEXT NULL,
            "ResolvedAt" TEXT NULL
        );
        CREATE INDEX IF NOT EXISTS "IX_OperatorIncidents_IsResolved_CreatedAt"
            ON "OperatorIncidents" ("IsResolved", "CreatedAt");
        CREATE INDEX IF NOT EXISTS "IX_OperatorIncidents_SagaId"
            ON "OperatorIncidents" ("SagaId");
        CREATE TABLE IF NOT EXISTS "IncidentEmails" (
            "IncidentId" TEXT NOT NULL CONSTRAINT "PK_IncidentEmails" PRIMARY KEY,
            "Status" TEXT NOT NULL,
            "Attempts" INTEGER NOT NULL,
            "NextAttemptAt" TEXT NOT NULL,
            "SentAt" TEXT NULL
        );
        """);
}
await using (var database = await orderDbFactory.CreateDbContextAsync())
{
    await database.Database.ExecuteSqlRawAsync(
        "CREATE INDEX IF NOT EXISTS \"IX_Orders_StepTimeoutAt\" ON \"Orders\" (\"StepTimeoutAt\");");
    await database.Database.ExecuteSqlRawAsync(
        "CREATE INDEX IF NOT EXISTS \"IX_Orders_State\" ON \"Orders\" (\"State\");");
}

app.UseCors();

app.MapGet("/health", () => Results.Ok(new { service = "OrderService", status = "Healthy" }));

app.MapPost("/orders", (
    CreateOrderRequest request,
    OrderSagaEngine engine) =>
    request.PaymentSimulation is null
        ? CreateOrder(request, engine)
        : Results.BadRequest(new { error = "Use the simulation endpoint for payment simulations." }));

app.MapPost("/orders/simulate-payment", (
    CreateOrderRequest request,
    OrderSagaEngine engine) =>
{
    if (request.PaymentSimulation is null || !PaymentSimulations.IsValid(request.PaymentSimulation))
        return Results.BadRequest(new { error = "Unknown payment simulation." });
    if (!app.Configuration.GetValue<bool>("Demo:EnablePaymentSimulation"))
        return Results.BadRequest(new { error = "Payment simulation is disabled on this server." });
    return CreateOrder(request, engine);
})
    .WithSummary("Create a local demo order with a simulated payment failure");

static IResult CreateOrder(CreateOrderRequest request, OrderSagaEngine engine)
{
    try
    {
        var (saga, _, _) = engine.CreateOrder(request);
        return Results.Accepted($"/orders/{saga.OrderId}", new
        {
            saga.OrderId,
            saga.SagaId,
            saga.State,
            saga.CreatedAt
        });
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (HttpRequestException ex)
    {
        return Results.Problem(
            title: "Downstream service unreachable",
            detail: ex.Message,
            statusCode: StatusCodes.Status502BadGateway);
    }
}

app.MapGet("/orders", (OrderSagaStore store) =>
    Results.Ok(store.SagasByOrderId.Values.OrderByDescending(s => s.CreatedAt)));

app.MapGet("/orders/{orderId:guid}", (Guid orderId, OrderSagaStore store) =>
    store.TryGetByOrderId(orderId, out var saga)
        ? Results.Ok(saga)
        : Results.NotFound());

app.MapPost("/orders/watchdog/run", (OrderSagaEngine engine) =>
{
    var affected = engine.RunWatchdogSweep();
    return Results.Ok(new { affectedSagas = affected });
}).RequireOperatorToken(operatorToken);

app.MapPost("/orders/{orderId:guid}/resolve-attention", (
    Guid orderId,
    ResolveAttentionRequest request,
    OrderSagaEngine engine) =>
{
    try
    {
        return engine.TryResolveAttention(orderId, request, out var saga)
            ? Results.Ok(saga)
            : Results.NotFound();
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (InvalidOperationException ex)
    {
        return Results.Conflict(new { error = ex.Message });
    }
}).RequireOperatorToken(operatorToken);

app.MapGet("/orders/operations/attention", (OrderSagaStore store) =>
    Results.Ok(store.SagasByOrderId.Values
        .Where(saga => saga.State == SagaState.NeedsAttention)
        .OrderByDescending(saga => saga.UpdatedAt)))
    .RequireOperatorToken(operatorToken);

app.MapGet("/orders/operations/inconsistent", (OrderSagaStore store) =>
    Results.Ok(store.SagasByOrderId.Values
        .Where(saga => saga.State == SagaState.Inconsistent)
        .OrderByDescending(saga => saga.UpdatedAt)))
    .RequireOperatorToken(operatorToken);

app.MapGet("/orders/operations/incidents", (bool? includeResolved, OrderSagaStore store) =>
    Results.Ok(store.GetOperatorIncidents(includeResolved ?? false)))
    .RequireOperatorToken(operatorToken);

app.MapGet("/orders/{orderId:guid}/retries", (Guid orderId, OrderSagaStore store) =>
    store.TryGetByOrderId(orderId, out var saga)
        ? Results.Ok(saga.AuditTrail.Where(entry =>
            entry.EventType.Contains("Retry", StringComparison.OrdinalIgnoreCase) ||
            entry.EventType.Contains("Retries", StringComparison.OrdinalIgnoreCase)))
        : Results.NotFound())
    .RequireOperatorToken(operatorToken);

app.Run();