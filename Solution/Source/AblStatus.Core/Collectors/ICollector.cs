using AblStatus.DataAccess;

namespace AblStatus.Core.Collectors;

/// <summary>
/// A Collector fetches raw data from its source and persists entities,
/// datapoints, and counters to the <see cref="Store"/>. It knows nothing about
/// display shaping (labels, formats, units, status, grouping) — that is the
/// Reader's job.
/// </summary>
public interface ICollector
{
    string Name { get; }
    Task CollectAsync(CancellationToken ct = default);
}

/// <summary>
/// Optional: collectors that can seed historical points straight from the data
/// source, so charts are populated on first run instead of waiting for ticks
/// to accumulate.
/// </summary>
public interface IBackfillable
{
    IReadOnlyList<string> SeriesKeys { get; }
    /// <summary>System-level aggregate series (e.g. <c>system:requests</c>). Backfilled separately from per-service <see cref="SeriesKeys"/>.</summary>
    IReadOnlyList<string> SystemSeriesKeys { get; }
    IReadOnlyList<MetricPoint> Backfill(string series, DateTime since, DateTime until, TimeSpan step);
    IReadOnlyList<MetricPoint> SystemSeries(string key, DateTime since, DateTime until, TimeSpan step);
}
