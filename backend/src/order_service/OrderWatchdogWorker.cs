using BuildingBlocks;
using Microsoft.Extensions.Options;

namespace OrderService;

public sealed class OrderWatchdogWorker : BackgroundService
{
    private readonly OrderSagaEngine _engine;
    private readonly SagaOptions _options;
    private readonly ILogger<OrderWatchdogWorker> _logger;

    public OrderWatchdogWorker(
        OrderSagaEngine engine,
        IOptions<SagaOptions> options,
        ILogger<OrderWatchdogWorker> logger)
    {
        _engine = engine;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, _options.WatchdogIntervalSeconds));
        using var timer = new PeriodicTimer(interval);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var affected = _engine.RunWatchdogSweep();
            if (affected > 0)
            {
                _logger.LogWarning("Watchdog sweep handled {Count} timed-out or expired saga(s).", affected);
            }
        }
    }
}