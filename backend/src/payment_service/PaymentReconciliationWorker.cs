using BuildingBlocks;
using Microsoft.Extensions.Options;

namespace PaymentService;

public sealed class PaymentReconciliationWorker : BackgroundService
{
    private readonly PaymentEngine _engine;
    private readonly SagaOptions _options;
    private readonly ILogger<PaymentReconciliationWorker> _logger;

    public PaymentReconciliationWorker(
        PaymentEngine engine,
        IOptions<SagaOptions> options,
        ILogger<PaymentReconciliationWorker> logger)
    {
        _engine = engine;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, _options.ReconciliationIntervalSeconds));
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await _engine.ReconcilePendingAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Payment status reconciliation failed.");
            }
        }
    }
}
