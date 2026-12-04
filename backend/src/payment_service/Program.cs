using BuildingBlocks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PaymentService;

var builder = WebApplication.CreateBuilder(args);

var databasePath = Path.Combine(builder.Environment.ContentRootPath, "payments.db");
var connectionString = builder.Configuration.GetConnectionString("Payments")
    ?? $"Data Source={databasePath}";

builder.Services.Configure<SagaOptions>(builder.Configuration.GetSection(SagaOptions.SectionName));
builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.AddOptions<PaymentProviderOptions>()
    .Bind(builder.Configuration.GetSection(PaymentProviderOptions.SectionName))
    .Validate(
        options => string.Equals(options.Type, "Fake", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(options.Type, "Stripe", StringComparison.OrdinalIgnoreCase),
        "PaymentProvider:Type must be either 'Fake' or 'Stripe'.")
    .Validate(
        options => !string.Equals(options.Type, "Stripe", StringComparison.OrdinalIgnoreCase) ||
                   !string.IsNullOrWhiteSpace(options.Stripe.SecretKey),
        "PaymentProvider:Stripe:SecretKey is required when the Stripe provider is enabled.")
    .ValidateOnStart();
builder.Services.AddDbContextFactory<PaymentDbContext>(options =>
    options.UseSqlite(connectionString));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<PaymentStore>();
builder.Services.AddSingleton<FakePaymentProvider>();
builder.Services.AddHttpClient<StripeTestPaymentProvider>()
    .AddStandardResilienceHandler();
builder.Services.AddTransient<IPaymentProvider>(serviceProvider =>
{
    var providerOptions = serviceProvider.GetRequiredService<IOptions<PaymentProviderOptions>>().Value;
    return string.Equals(providerOptions.Type, "Stripe", StringComparison.OrdinalIgnoreCase)
        ? serviceProvider.GetRequiredService<StripeTestPaymentProvider>()
        : serviceProvider.GetRequiredService<FakePaymentProvider>();
});
builder.Services.AddTransient<PaymentEngine>();
builder.Services.AddSingleton<IEventTransport, RabbitMqEventTransport>();
builder.Services.AddHostedService<OutboxDispatcher<PaymentDbContext>>();
builder.Services.AddHostedService<PaymentMessageConsumer>();
builder.Services.AddHostedService<PaymentReconciliationWorker>();

var app = builder.Build();
var operatorToken = app.Configuration["Operations:ApiToken"];
if (string.IsNullOrWhiteSpace(operatorToken))
    app.Logger.LogWarning("Operations:ApiToken is not configured; operator endpoints will return 503.");

var paymentsDbFactory = app.Services.GetRequiredService<IDbContextFactory<PaymentDbContext>>();
await using (var database = await paymentsDbFactory.CreateDbContextAsync())
{
    await database.Database.EnsureCreatedAsync();
}
await OutboxMessage.EnsureStorageAsync(paymentsDbFactory);
await OutboxMessage.EnsureColumnAsync(
    paymentsDbFactory,
    "Payments",
    "RetryCount",
    "INTEGER NOT NULL DEFAULT 0");
await OutboxMessage.EnsureColumnAsync(
    paymentsDbFactory,
    "Payments",
    "CancelRequested",
    "INTEGER NOT NULL DEFAULT 0");
app.Services.GetRequiredService<PaymentStore>();

app.MapGet("/health", () => Results.Ok(new { service = "PaymentService", status = "Healthy" }));

app.MapGet("/payments", (PaymentStore store) =>
    Results.Ok(store.ByIdempotencyKey.Values.OrderByDescending(p => p.ProcessedAt)))
    .RequireOperatorToken(operatorToken);

app.MapGet("/payments/{idempotencyKey}", (string idempotencyKey, PaymentStore store) =>
    store.ByIdempotencyKey.TryGetValue(idempotencyKey, out var payment)
        ? Results.Ok(payment)
        : Results.NotFound())
    .RequireOperatorToken(operatorToken);

app.MapPost("/payments/commands/process", async (
    MessageEnvelope<ProcessPaymentPayload> command,
    PaymentEngine engine,
    CancellationToken cancellationToken) =>
{
    var outcome = await engine.HandleProcessPaymentAsync(command, cancellationToken);
    return Results.Ok(outcome);
}).RequireOperatorToken(operatorToken);

app.MapPost("/payments/commands/cancel", async (
    MessageEnvelope<CancelPaymentPayload> command,
    PaymentEngine engine,
    CancellationToken cancellationToken) =>
{
    var outcome = await engine.HandleCancelPaymentAsync(command, cancellationToken);
    return Results.Ok(outcome);
}).RequireOperatorToken(operatorToken);

app.MapPost("/payments/reconcile", async (
    ResolvePaymentReconciliationRequest request,
    PaymentEngine engine,
    CancellationToken cancellationToken) =>
{
    try
    {
        var record = await engine.ResolveReconciliationAsync(request, cancellationToken);
        return record is not null
            ? Results.Ok(record)
            : Results.NotFound();
    }
    catch (ArgumentException exception)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
    catch (InvalidOperationException exception)
    {
        return Results.Conflict(new { error = exception.Message });
    }
}).RequireOperatorToken(operatorToken);

app.Run();