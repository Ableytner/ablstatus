using AblStatus.Core.Collectors;
using AblStatus.Core.Configuration;
using AblStatus.DataAccess;

namespace AblStatus.Api.Services;

/// <summary>
/// Periodically collects data and persists metric points.
/// </summary>
public sealed class CollectorService(
    ICollector collector,
    CollectorStatus status,
    AblStatusOptions options,
    ILogger<CollectorService> logger) : CyclicBackgroundService(logger)
{
    protected override string Name => nameof(CollectorService);
    protected override TimeSpan CycleTime => options.IntervalDuration;

    protected override Task Initialize() => Task.CompletedTask;

    protected override async Task Cyclic()
    {
        await TickAsync();
    }

    private async Task TickAsync()
    {
        try
        {
            await collector.CollectAsync(CancellationToken.None);
            status.RecordSuccess();
        }
        catch (Exception ex)
        {
            // Keep the last good data in the DB — only the reachability state
            // changes. The UI shows a "cached data" banner.
            status.RecordFailure(ex.Message);
            logger.LogWarning(ex, "collect failed; serving last good data");
        }
    }
}
