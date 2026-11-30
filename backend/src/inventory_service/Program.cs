using BuildingBlocks;
using InventoryService;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<SagaOptions>(builder.Configuration.GetSection(SagaOptions.SectionName));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<InventoryStore>();
builder.Services.AddSingleton<InventoryEngine>();

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { service = "InventoryService", status = "Healthy" }));

app.MapGet("/inventory", (InventoryStore store) =>
    Results.Ok(store.Items.Values.OrderBy(i => i.Name)));

app.MapPost("/inventory/commands/reserve", (
    MessageEnvelope<ReserveInventoryPayload> command,
    InventoryEngine engine) =>
{
    var outcome = engine.HandleReserveCommand(command);
    return Results.Ok(outcome);
});

app.MapPost("/inventory/commands/release", (
    MessageEnvelope<ReleaseInventoryPayload> command,
    InventoryEngine engine) =>
{
    var outcome = engine.HandleReleaseCommand(command);
    return Results.Ok(outcome);
});

app.MapPost("/inventory/simulate-fault", (
    StockFaultSimulationRequest request,
    InventoryEngine engine) => engine.TryConfigureSimulation(request, out var item)
        ? Results.Ok(item)
        : Results.NotFound());

app.Run();