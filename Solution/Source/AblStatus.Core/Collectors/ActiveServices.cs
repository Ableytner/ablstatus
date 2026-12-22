using AblStatus.DataAccess.Models;

namespace AblStatus.Core.Collectors;

/// <summary>
/// In-memory registry of the entity identities reported by the most recent
/// successful fetch. The collector updates it after each persisted tick; the
/// snapshot reader uses it to hide entities that are no longer reported (e.g.
/// deleted services) without touching their stored history — a returning
/// service reappears with its data intact. A failed fetch leaves the last good
/// snapshot in place, so the dashboard keeps serving the last known-good set
/// (mirroring the cached-data behaviour).
/// </summary>
public sealed class ActiveServices
{
    private readonly Lock _lock = new();
    private Snapshot _snapshot = Snapshot.Empty;

    /// <summary>
    /// Replaces the active identities with those of <paramref name="data"/> —
    /// the tick that was just persisted. The new sets are built before the lock
    /// and swapped in atomically; published sets are never mutated, so readers
    /// holding a snapshot see a stable view.
    /// </summary>
    public void Update(TickData data)
    {
        var hosts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in data.Hosts) hosts.Add(h.Host);

        var k8s = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in data.K8sServices) k8s.Add($"{k.Namespace}:{k.Workload}");

        var docker = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in data.DockerServices) docker.Add($"{d.Host}:{d.Container}");

        var gpus = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in data.Gpus) gpus.Add($"{g.Host}:{g.Gpu}");

        var snapshot = new Snapshot(hosts, k8s, docker, gpus, k3s: data.K3s is not null, populated: true);
        lock (_lock) _snapshot = snapshot;
    }

    /// <summary>The current snapshot (thread-safe; the set references are stable).</summary>
    public Snapshot Get()
    {
        lock (_lock) return _snapshot;
    }

    /// <summary>
    /// The active identities of one fetch. Keys match the identity strings of
    /// <see cref="AblStatus.DataAccess.LatestData"/> ("namespace:workload",
    /// "instance:name", "host:gpu"); hosts are keyed by display id.
    /// </summary>
    public sealed class Snapshot
    {
        /// <summary>The initial state: no fetch registered yet — the reader applies no filtering.</summary>
        public static readonly Snapshot Empty = new(
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            k3s: false,
            populated: false);

        /// <summary>False until the first fetch has been registered.</summary>
        public bool Populated { get; }
        public IReadOnlySet<string> Hosts { get; }
        public IReadOnlySet<string> K8sServices { get; }
        public IReadOnlySet<string> DockerServices { get; }
        public IReadOnlySet<string> Gpus { get; }
        public bool K3s { get; }

        internal Snapshot(
            HashSet<string> hosts,
            HashSet<string> k8sServices,
            HashSet<string> dockerServices,
            HashSet<string> gpus,
            bool k3s,
            bool populated)
        {
            Hosts = hosts;
            K8sServices = k8sServices;
            DockerServices = dockerServices;
            Gpus = gpus;
            K3s = k3s;
            Populated = populated;
        }
    }
}