using AblStatus.Core.Models;

namespace AblStatus.Core.Collectors;

/// <summary>
/// A Collector produces a point-in-time <see cref="Snapshot"/> of the system.
/// Implement this interface against any data source (an in-cluster API, a
/// metrics endpoint, an encrypted tunnel) and register it in <c>Program.cs</c> —
/// no other part of the system changes.
/// </summary>
public interface ICollector
{
    string Name { get; }
    Task<Snapshot> CollectAsync(CancellationToken ct = default);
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
