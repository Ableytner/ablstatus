namespace AblStatus.Core.Collectors;

/// <summary>
/// In-memory registry of the healthcheck sync relationships (entity → the
/// referenced service's name) reported by the most recent successful fetch. The
/// collector updates it after each persisted tick; the snapshot reader mirrors
/// the referenced service's status onto the synced entity at display time.
/// Nothing is persisted: a failed fetch leaves the last good map in place, so
/// the dashboard keeps mirroring the last known-good relationships (mirroring
/// the cached-data behaviour of <see cref="ActiveServices"/>).
/// </summary>
public sealed class SyncRegistry
{
    private readonly Lock _lock = new();
    private IReadOnlyDictionary<string, string> _syncs = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Replaces the map wholesale with the relationships of the tick that was
    /// just persisted. The new map is built before the lock and swapped in
    /// atomically, so readers holding a reference see a stable view. Keys are
    /// health identities ("entity:kind:host", see
    /// <see cref="DataAccess.Store.HealthKey"/>); values are the referenced
    /// service's name.
    /// </summary>
    public void Update(IReadOnlyDictionary<string, string> syncs)
    {
        var copy = new Dictionary<string, string>(syncs, StringComparer.Ordinal);
        lock (_lock) _syncs = copy;
    }

    /// <summary>The current map (thread-safe; the reference is stable).</summary>
    public IReadOnlyDictionary<string, string> Get()
    {
        lock (_lock) return _syncs;
    }
}