namespace AblStatus.Api.Services;

/// <summary>
/// Tracks the reachability / freshness of the data source. Updated by
/// <see cref="CollectorService"/> on every tick; read by the API so the UI can
/// distinguish live data from cached data.
/// </summary>
public sealed class CollectorStatus
{
    private readonly Lock _lock = new();
    private DateTime? _lastSuccessAt;
    private DateTime? _lastAttemptAt;
    private string? _lastError;
    private bool _everSucceeded;

    public void RecordSuccess()
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            _lastSuccessAt = now;
            _lastAttemptAt = now;
            _lastError = null;
            _everSucceeded = true;
        }
    }

    public void RecordFailure(string error)
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            _lastAttemptAt = now;
            _lastError = error;
        }
    }

    /// <summary>Snapshot of the current reachability state (thread-safe).</summary>
    public (DateTime? lastSuccessAt, DateTime? lastAttemptAt, string? lastError, bool everSucceeded) Get()
    {
        lock (_lock)
        {
            return (_lastSuccessAt, _lastAttemptAt, _lastError, _everSucceeded);
        }
    }
}

/// <summary>
/// JSON view of the data source's health. <see cref="Stale"/> is true when the
/// last successful collection is older than the threshold.
/// </summary>
public sealed class SourceStatus
{
    public string Collector { get; set; } = "";
    /// <summary>The most recent collection attempt succeeded.</summary>
    public bool Reachable { get; set; }
    /// <summary>The last successful collection is older than the freshness threshold.</summary>
    public bool Stale { get; set; }
    public DateTime? LastSuccessAt { get; set; }
    public DateTime? LastAttemptAt { get; set; }
    public string? LastError { get; set; }
    public double IntervalSeconds { get; set; }
}
