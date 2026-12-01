using AblStatus.Api.Configuration;
using AblStatus.Core.Collectors;
using AblStatus.Core.Models;
using AblStatus.DataAccess;

namespace AblStatus.Api.Services;

/// <summary>
/// Holds the most recent snapshot so API handlers can serve it without
/// touching the collector or the database on every request.
/// </summary>
public sealed class LatestSnapshot
{
    private readonly Lock _lock = new();
    private Snapshot? _latest;

    public void Set(Snapshot snapshot)
    {
        lock (_lock)
        {
            _latest = snapshot;
        }
    }

    public Snapshot? Get()
    {
        lock (_lock)
        {
            return _latest;
        }
    }
}

/// <summary>
/// Periodically collects a snapshot, persists metric points, backfills history
/// on first run, and prunes old data.
/// </summary>
public sealed class CollectorService(
    ICollector collector,
    Store store,
    LatestSnapshot latest,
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
            var snap = await collector.CollectAsync(CancellationToken.None);
            UpdateTokenTotal(snap);
            latest.Set(snap);
            status.RecordSuccess();
            await Task.Run(() => PersistSnapshot(snap));
        }
        catch (Exception ex)
        {
            // Keep the last good snapshot on screen and in the store — only the
            // reachability state changes. The UI shows a "cached data" banner.
            status.RecordFailure(ex.Message);
            logger.LogWarning(ex, "collect failed; serving last good snapshot");
        }
    }

    /// <summary>
    /// Writes one point per service metric at the current 5-minute bucket so
    /// repeated ticks within a bucket overwrite rather than duplicate.
    /// </summary>
    private void PersistSnapshot(Snapshot snap)
    {
        var ts = DateTime.UtcNow.AddMinutes(-DateTime.UtcNow.Minute % 5);
        foreach (var svc in snap.Services)
        {
            foreach (var m in svc.Metrics)
            {
                if (!double.IsFinite(m.Value)) continue;
                store.WriteMetrics($"{svc.Id}:{m.Name}", new[] { new MetricPoint { Timestamp = ts, Value = m.Value } });
            }
        }

        if (snap.Overview.SystemMetrics is not null)
        {
            foreach (var m in snap.Overview.SystemMetrics)
            {
                if (!double.IsFinite(m.Value)) continue;
                store.WriteMetrics($"system:{m.Name}", new[] { new MetricPoint { Timestamp = ts, Value = m.Value } });
            }
        }
    }

    // Restart-safe cumulative llamacpp token total.
    //
    // The llamacpp Prometheus counter (llamacpp:tokens_predicted_total) resets to
    // 0 whenever llamacpp-server restarts, so the raw value only counts tokens
    // for the current session. To get a total that survives llamacpp restarts,
    // Prometheus restarts and dashboard restarts, we keep two persistent
    // counters in the `counters` table (which PruneMetrics never touches):
    //   - the last raw counter value we saw (to detect a reset), and
    //   - the running cumulative total.
    // Each tick we add the counter's increase since the last tick to the total.
    // When the raw counter drops below the last one we saw, llamacpp restarted:
    // the old session's tokens (the previous raw value) are already in the
    // total, so we simply add the freshly started session counter. Both counters
    // are read back from the DB, so a dashboard restart resumes from where it
    // left off instead of resetting to 0.
    private void UpdateTokenTotal(Snapshot snap)
    {
        const string rawKey = "llamacpp:tokens:last";
        const string totalKey = "llamacpp:tokens:total";
        const string metricName = "llamacppTokens";

        var sys = snap.Overview.SystemMetrics;
        if (sys is null) return;

        var raw = sys.FirstOrDefault(m => m.Name == metricName);
        var now = DateTime.UtcNow;

        if (raw is null)
        {
            // llamacpp not reporting this tick. Keep the last cumulative total
            // on screen (frozen) so the card does not drop out while the server
            // is down.
            var frozen = store.ReadCounter(totalKey);
            if (frozen.HasValue)
                sys.Add(new Metric { Name = metricName, Label = "total tokens", Format = "tokens", Unit = "tokens", Value = frozen.Value });
            return;
        }

        var cNow = raw.Value;
        var cLast = store.ReadCounter(rawKey);
        var tLast = store.ReadCounter(totalKey);

        double tNow;
        if (cLast is null || tLast is null)
        {
            // First tick ever: start accumulating from the current session counter.
            tNow = cNow;
        }
        else if (cNow >= cLast.Value)
        {
            // No reset: add the increase since the last tick.
            tNow = tLast.Value + (cNow - cLast.Value);
        }
        else
        {
            // Reset detected (llamacpp restarted): add the new session counter.
            tNow = tLast.Value + cNow;
        }

        store.WriteCounter(rawKey, cNow, now);
        store.WriteCounter(totalKey, tNow, now);

        // Overwrite the raw session value with the cumulative total for display,
        // keeping the session counter on hover.
        raw.Value = tNow;
        raw.Detail = $"session counter: {cNow:0}";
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
