namespace AblStatus.Core.Collectors;

/// <summary>
/// A Collector fetches raw data from its source and persists it to the
/// <see cref="AblStatus.DataAccess.Store"/>. It knows nothing about display
/// shaping (labels, formats, units, status, grouping) — that is the Reader's
/// job.
/// </summary>
public interface ICollector
{
    string Name { get; }
    Task CollectAsync(CancellationToken ct = default);
}
