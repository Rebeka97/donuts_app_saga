using BuildingBlocks;
using Microsoft.EntityFrameworkCore;
using OrderService;

var builder = WebApplication.CreateBuilder(args);

var databasePath = Path.Combine(builder.Environment.ContentRootPath, "orders.db");
var connectionString = builder.Configuration.GetConnectionString("Orders")
    ?? $"Data Source={databasePath}";

builder.Services.Configure<SagaOptions>(builder.Configuration.GetSection(SagaOptions.SectionName));
builder.Services.Configure<ServiceEndpointsOptions>(builder.Configuration.GetSection(ServiceEndpointsOptions.SectionName));
builder.Services.AddDbContextFactory<OrderDbContext>(options =>
    options.UseSqlite(connectionString));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<OrderSagaStore>();
builder.Services.AddSingleton<OrderSagaEngine>();
builder.Services.AddHttpClient<SagaOrchestrator>();
builder.Services.AddHostedService<OrderWatchdogWorker>();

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

await using (var scope = app.Services.CreateAsyncScope())
{
    var database = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
    await database.Database.EnsureCreatedAsync();
}

app.UseCors();

app.MapGet("/health", () => Results.Ok(new { service = "OrderService", status = "Healthy" }));

app.MapPost("/orders", async (
    CreateOrderRequest request,
    SagaOrchestrator orchestrator,
    CancellationToken ct) =>
{
    try
    {
        var saga = await orchestrator.ExecuteOrderSagaAsync(request, ct);
        return Results.Accepted($"/orders/{saga.OrderId}", saga);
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
});

app.MapGet("/orders", (OrderSagaStore store) =>
    Results.Ok(store.SagasByOrderId.Values.OrderByDescending(s => s.CreatedAt)));

app.MapGet("/orders/{orderId:guid}", (Guid orderId, OrderSagaStore store) =>
    store.TryGetByOrderId(orderId, out var saga)
        ? Results.Ok(saga)
        : Results.NotFound());

app.MapPost("/orders/events/inventory-reserved", (InventoryReservedEvent evt, OrderSagaEngine engine) =>
{
    var nextCommand = engine.HandleInventoryReserved(evt);
    return Results.Ok(new { handled = true, nextCommand });
});

app.MapPost("/orders/events/inventory-reservation-failed", (InventoryReservationFailedEvent evt, OrderSagaEngine engine) =>
{
    var compensationCommand = engine.HandleInventoryReservationFailed(evt);
    return Results.Ok(new { handled = true, compensationCommand });
});

app.MapPost("/orders/events/payment-completed", (PaymentCompletedEvent evt, OrderSagaEngine engine) =>
{
    engine.HandlePaymentCompleted(evt);
    return Results.Ok(new { handled = true });
});

app.MapPost("/orders/events/payment-failed", (PaymentFailedEvent evt, OrderSagaEngine engine) =>
{
    var compensationCommand = engine.HandlePaymentFailed(evt);
    return Results.Ok(new { handled = true, compensationCommand });
});

app.MapPost("/orders/events/inventory-released", (InventoryReleasedEvent evt, OrderSagaEngine engine) =>
{
    engine.HandleInventoryReleased(evt);
    return Results.Ok(new { handled = true });
});

app.MapPost("/orders/watchdog/run", (OrderSagaEngine engine) =>
{
    var affected = engine.RunWatchdogSweep();
    return Results.Ok(new { affectedSagas = affected });
});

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
});

app.Run();