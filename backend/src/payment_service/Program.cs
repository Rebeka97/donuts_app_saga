using BuildingBlocks;
using Microsoft.EntityFrameworkCore;
using PaymentService;

var builder = WebApplication.CreateBuilder(args);

var databasePath = Path.Combine(builder.Environment.ContentRootPath, "payments.db");
var connectionString = builder.Configuration.GetConnectionString("Payments")
    ?? $"Data Source={databasePath}";

builder.Services.Configure<SagaOptions>(builder.Configuration.GetSection(SagaOptions.SectionName));
builder.Services.AddDbContextFactory<PaymentDbContext>(options =>
    options.UseSqlite(connectionString));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<PaymentStore>();
builder.Services.AddSingleton<PaymentEngine>();

var app = builder.Build();

var paymentsDbFactory = app.Services.GetRequiredService<IDbContextFactory<PaymentDbContext>>();
await using (var database = await paymentsDbFactory.CreateDbContextAsync())
{
    await database.Database.EnsureCreatedAsync();
}
app.Services.GetRequiredService<PaymentStore>();

app.MapGet("/health", () => Results.Ok(new { service = "PaymentService", status = "Healthy" }));

app.MapGet("/payments", (PaymentStore store) =>
    Results.Ok(store.ByIdempotencyKey.Values.OrderByDescending(p => p.ProcessedAt)));

app.MapPost("/payments/commands/process", (
    MessageEnvelope<ProcessPaymentPayload> command,
    PaymentEngine engine) =>
{
    var outcome = engine.HandleProcessPayment(command);
    return Results.Ok(outcome);
});

app.MapPost("/payments/commands/cancel", (
    MessageEnvelope<CancelPaymentPayload> command,
    PaymentEngine engine) =>
{
    var outcome = engine.HandleCancelPayment(command);
    return Results.Ok(outcome);
});

app.MapPost("/payments/reconcile", (
    ResolvePaymentReconciliationRequest request,
    PaymentEngine engine) => engine.TryResolveReconciliation(request, out var record)
        ? Results.Ok(record)
        : Results.NotFound());

app.Run();