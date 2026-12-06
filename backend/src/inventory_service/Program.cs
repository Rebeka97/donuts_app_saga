using BuildingBlocks;
using InventoryService;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var databasePath = Path.Combine(builder.Environment.ContentRootPath, "inventory.db");
var connectionString = builder.Configuration.GetConnectionString("Inventory")
    ?? $"Data Source={databasePath}";

builder.Services.Configure<SagaOptions>(builder.Configuration.GetSection(SagaOptions.SectionName));
builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.Configure<InventoryOptions>(builder.Configuration.GetSection(InventoryOptions.SectionName));
builder.Services.AddHttpClient("firebaseImages", client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddDbContextFactory<InventoryDbContext>(options =>
    options.UseSqlite(connectionString));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<InventoryStore>();
builder.Services.AddSingleton<InventoryEngine>();
builder.Services.AddSingleton<IEventTransport, RabbitMqEventTransport>();
builder.Services.AddHostedService<OutboxDispatcher<InventoryDbContext>>();
builder.Services.AddHostedService<InventoryMessageConsumer>();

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
var imageBucket = app.Configuration["FirebaseStorage:Bucket"];
if (string.IsNullOrWhiteSpace(imageBucket))
    throw new InvalidOperationException("FirebaseStorage:Bucket must be configured.");
var operatorToken = app.Configuration["Operations:ApiToken"];
if (string.IsNullOrWhiteSpace(operatorToken))
    app.Logger.LogWarning("Operations:ApiToken is not configured; operator endpoints will return 503.");

var inventoryDbFactory = app.Services.GetRequiredService<IDbContextFactory<InventoryDbContext>>();
await using (var database = await inventoryDbFactory.CreateDbContextAsync())
{
    await database.Database.EnsureCreatedAsync();
}
await OutboxMessage.EnsureStorageAsync(inventoryDbFactory);
await OutboxMessage.EnsureColumnAsync(
    inventoryDbFactory,
    "StockItems",
    "InitialQuantity",
    "INTEGER NOT NULL DEFAULT 50");
app.Services.GetRequiredService<InventoryStore>();

app.UseCors();

app.MapGet("/health", () => Results.Ok(new { service = "InventoryService", status = "Healthy" }));

app.MapGet("/images/{fileName}", async (
    string fileName,
    InventoryStore store,
    IHttpClientFactory clients,
    HttpContext context,
    ILogger<InventoryStore> logger,
    CancellationToken cancellationToken) =>
{
    if (!store.Catalog.Any(item => string.Equals(item.Picture, fileName, StringComparison.Ordinal)))
        return Results.NotFound();

    var url = $"https://firebasestorage.googleapis.com/v0/b/{Uri.EscapeDataString(imageBucket)}/o/{Uri.EscapeDataString(fileName)}?alt=media";
    try
    {
        var response = await clients.CreateClient("firebaseImages").GetAsync(
            url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Firebase image {FileName} returned HTTP {StatusCode}.", fileName, (int)response.StatusCode);
            response.Dispose();
            return Results.StatusCode(StatusCodes.Status502BadGateway);
        }

        context.Response.RegisterForDispose(response);
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return Results.Stream(stream, response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream");
    }
    catch (HttpRequestException exception)
    {
        logger.LogError(exception, "Could not retrieve Firebase image {FileName}.", fileName);
        return Results.StatusCode(StatusCodes.Status502BadGateway);
    }
    catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
    {
        logger.LogWarning(exception, "Timed out retrieving Firebase image {FileName}.", fileName);
        return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
    }
});

app.MapGet("/inventory", (InventoryStore store) =>
    Results.Ok(store.Items.Values.OrderBy(i => i.Name)));

app.MapGet("/donuts", (HttpRequest request, InventoryStore store) =>
{
    var donuts = store.Catalog
        .Select(i => new
        {
            donutId = i.DonutId.ToString(),
            name = i.Name,
            description = i.Description,
            price = i.Price,
            discount = i.Discount,
            availableQuantity = i.AvailableQuantity,
            picture = $"{request.Scheme}://{request.Host}/images/{Uri.EscapeDataString(i.Picture)}",
            isFilled = i.IsFilled,
            isGlazed = i.IsGlazed,
            macros = i.Macros
        });

    return Results.Ok(donuts);
});

app.MapPost("/inventory/commands/reserve", (
    MessageEnvelope<ReserveInventoryPayload> command,
    InventoryEngine engine) =>
{
    var outcome = engine.HandleReserveCommand(command);
    return Results.Ok(outcome);
}).RequireOperatorToken(operatorToken);

app.MapPost("/inventory/commands/release", (
    MessageEnvelope<ReleaseInventoryPayload> command,
    InventoryEngine engine) =>
{
    var outcome = engine.HandleReleaseCommand(command);
    return Results.Ok(outcome);
}).RequireOperatorToken(operatorToken);

app.MapPost("/inventory/simulate-fault", (
    StockFaultSimulationRequest request,
    InventoryEngine engine) => engine.TryConfigureSimulation(request, out var item)
        ? Results.Ok(item)
        : Results.NotFound())
    .RequireOperatorToken(operatorToken);

app.Run();