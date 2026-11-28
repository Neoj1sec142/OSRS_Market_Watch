using MarketAPI.Diagnostics;
using Microsoft.Extensions.Options;

namespace MarketAPI.Services;

public sealed class MarketCollectorOptions
{
    public bool Enabled { get; set; }
    public int IntervalMinutes { get; set; } = 5;
    public bool RunImmediately { get; set; } = true;
    public int? DegradedAfterMinutes { get; set; }
    public int? UnhealthyAfterMinutes { get; set; }
}

public sealed class MarketCollectionWorker(
    IServiceScopeFactory scopeFactory, IOptions<MarketCollectorOptions> options,
    OperationalMonitor diagnostics) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
            return;

        if (settings.RunImmediately)
            await CollectSafelyAsync(stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Clamp(settings.IntervalMinutes, 1, 1440)));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                await CollectSafelyAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task CollectSafelyAsync(CancellationToken ct)
    {
        var invoked = false;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<MarketIngestionService>();
            invoked = true;
            await service.IngestAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // Ingestion already recorded its own outcome. Report activation failures here.
            if (!invoked)
            {
                var attempt = diagnostics.StartCollection();
                attempt.Operation = "ResolveIngestionService";
                diagnostics.FinishCollection(attempt, null, ex, ct);
            }
        }
    }
}
