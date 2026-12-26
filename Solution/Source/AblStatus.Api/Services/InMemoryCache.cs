using System.Collections.Concurrent;

namespace AblStatus.Api.Services;

/// <summary>
/// Process-wide in-memory cache keyed by service/host identity
/// (<see cref="DataAccess.Store.HealthKey"/> strings). Sections hold values
/// that are stable for a given key; a new cache concern is a new section.
/// Entries live for the process lifetime and are repopulated on demand after
/// a restart.
/// </summary>
public sealed class InMemoryCache
{
    /// <summary>First recorded heartbeat per identity — the start of its uptime window.</summary>
    public CacheSection<DateTime> UptimeWindows { get; } = new();

    /// <summary>A thread-safe key→value map with add-once semantics.</summary>
    public sealed class CacheSection<T>
    {
        private readonly ConcurrentDictionary<string, T> _entries = new(StringComparer.Ordinal);

        public T GetOrAdd(string key, Func<T> factory) => _entries.GetOrAdd(key, _ => factory());
    }
}