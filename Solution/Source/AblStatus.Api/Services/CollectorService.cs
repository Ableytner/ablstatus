using AblStatus.Api.Configuration;
using AblStatus.Core.Collectors;
using AblStatus.DataAccess;

namespace AblStatus.Api.Services;

/// <summary>
/// Periodically collects data, persists metric points, backfills history on
/// first run, and prunes old data.
/// </summary>
public sealed class CollectorService(
    ICollector collector,
    Store store,
    CollectorStatus status,
    AblStatusOptions options,
    ILogger<CollectorService> logger) : CyclicBackgroundService(logger)
{
    private TimeSpan _pruneEvery;
    private DateTime _nextPrune;

    protected override string Name => nameof(CollectorService);
    protected override TimeSpan CycleTime => options.IntervalDuration;

    protected override async Task Initialize()
    {
        // Prune at most once per day (the retention window is days, so more
        // frequent pruning would not remove anything extra).
        var pruneEvery = options.PruneAfterDuration / 24;
        _pruneEvery = pruneEvery > TimeSpan.FromMinutes(1) ? pruneEvery : TimeSpan.FromMinutes(1);
        _nextPrune = DateTime.UtcNow + _pruneEvery;

        // Backfill history so charts are populated on first run.
        try
        {
            await BackfillAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "backfill failed");
        }
    }

    protected override async Task Cyclic()
    {
        await TickAsync();

        var now = DateTime.UtcNow;
        if (now >= _nextPrune)
        {
            Prune();
            _nextPrune = now + _pruneEvery;
        }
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

    /// <summary>Seeds historical points for every service metric over [now-backfill, now].</summary>
    private async Task BackfillAsync(CancellationToken ct)
    {
        if (collector is not IBackfillable backfillable)
        {
            return;
        }

        var span = options.BackfillDuration;
        var until = DateTime.UtcNow.AddMinutes(-DateTime.UtcNow.Minute % 5);
        var since = until - span;
        var step = TimeSpan.FromMinutes(5);

        var seriesCount = 0;
        foreach (var series in backfillable.SeriesKeys)
        {
            ct.ThrowIfCancellationRequested();
            var pts = backfillable.Backfill(series, since, until, step);
            if (pts.Count == 0)
            {
                continue;
            }

            await Task.Run(() => store.WriteMetrics(series, pts), ct);
            seriesCount++;
        }

        // system aggregate series
        foreach (var key in backfillable.SystemSeriesKeys)
        {
            ct.ThrowIfCancellationRequested();
            var sysPts = backfillable.SystemSeries(key, since, until, step);
            if (sysPts.Count == 0)
            {
                continue;
            }
            await Task.Run(() => store.WriteMetrics(key, sysPts), ct);
            seriesCount++;
        }

        logger.LogInformation("backfilled {Span} of history for {Count} series", span, seriesCount);
    }

    private void Prune()
    {
        try
        {
            var n = store.PruneMetrics(DateTime.UtcNow - options.PruneAfterDuration);
            if (n > 0)
            {
                logger.LogInformation("pruned {Count} metric points older than {Span}", n, options.PruneAfterDuration);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "prune failed");
        }
    }
}
