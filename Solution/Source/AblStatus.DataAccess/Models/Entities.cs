namespace AblStatus.DataAccess.Models;

// Row POCOs for the wide-table schema. Every table stores one row per tick at
// `fetched_at` (the tick time) and is pruned after the retention window.
// Historical series bucket the ticks into 5-minute windows at read time
// (gauges averaged, cumulative counters take the last value). Identity is
// normalized into columns (host / namespace+workload / host+container) rather
// than packed into a single string key. `events` is append-only and holds the
// discrete changes (restarts, recreates, scales, host/k3s node changes);
// counter cells and series are running SUMs over events.

/// <summary>One bucketed row in the hosts table (identity: host).</summary>
public class HostRow
{
    public string Host { get; set; } = "";
    public DateTime FetchedAt { get; set; }
    public double? CpuUtilization { get; set; }
    /// <summary>Cores in use (sum of non-idle rate). "system:cpuByHost:&lt;host&gt;".</summary>
    public double? CpuCores { get; set; }
    /// <summary>Total core count. "system:cpuTotalByHost:&lt;host&gt;".</summary>
    public double? CpuTotalCores { get; set; }
    public double? RamTotalBytes { get; set; }
    public double? RamUsedBytes { get; set; }
}

/// <summary>One bucketed row in the disks table (identity: host + mount).</summary>
public class DiskRow
{
    public string Host { get; set; } = "";
    public string Mount { get; set; } = "";
    public DateTime FetchedAt { get; set; }
    public double? TotalBytes { get; set; }
    public double? UsedBytes { get; set; }
}

/// <summary>
/// One tick row in the docker-compose-services table (identity: host +
/// container — host is the raw cAdvisor instance).
/// </summary>
public class DockerServiceRow
{
    public string Host { get; set; } = "";
    public string Container { get; set; } = "";
    public DateTime FetchedAt { get; set; }
    public double? CpuUtilization { get; set; }
    public double? RamUtilization { get; set; }
    public double? FsReadBytes { get; set; }
    public double? FsWriteBytes { get; set; }
}

/// <summary>
/// One bucketed row in the kubernetes-services table (identity: namespace +
/// workload name).
/// </summary>
public class K8sServiceRow
{
    public string Namespace { get; set; } = "";
    public string Workload { get; set; } = "";
    public DateTime FetchedAt { get; set; }
    public int? ReplicasDesired { get; set; }
    public int? ReplicasReady { get; set; }
    public double? CpuUtilization { get; set; }
    public double? RamUtilization { get; set; }
    public double? FsReadBytes { get; set; }
    public double? FsWriteBytes { get; set; }
}

/// <summary>One bucketed row in the gpus table (identity: host + gpu).</summary>
public class GpuRow
{
    public string Host { get; set; } = "";
    public string Gpu { get; set; } = "";
    public DateTime FetchedAt { get; set; }
    public double? Utilization { get; set; }
    public double? VramTotalBytes { get; set; }
    public double? VramUsedBytes { get; set; }
    public double? Temperature { get; set; }
    public double? PowerWatts { get; set; }
}

/// <summary>
/// One bucketed row in the tokens table (identity: name — the supplier's
/// container name, e.g. "llama-server"). One row per tick per supplier; the
/// overview sums each supplier's latest total.
/// </summary>
public class TokenRow
{
    public string Name { get; set; } = "";
    public DateTime FetchedAt { get; set; }
    /// <summary>Restart-safe cumulative total (only ever increases).</summary>
    public double? TotalTokens { get; set; }
    /// <summary>Raw value reported by the supplier this fetch.</summary>
    public double? ReportedTokens { get; set; }
}

/// <summary>One bucketed row in the k3s table (not keyed; one row per fetch).</summary>
public class K3sRow
{
    public DateTime FetchedAt { get; set; }
    /// <summary>Total nodes (status: ready &lt; total => degraded).</summary>
    public int? NodeCount { get; set; }
    /// <summary>Ready nodes. "k3s:nodes".</summary>
    public int? ReadyNodeCount { get; set; }
    /// <summary>Total pods. "k3s:pods".</summary>
    public int? PodCount { get; set; }
    /// <summary>Avg etcd snapshot reconcile duration, seconds. "k3s:etcdSnapshot".</summary>
    public double? EtcdSnapshotSeconds { get; set; }
    /// <summary>Min certificate expiry, days. "k3s:certDays" (status: &lt; 7 => degraded).</summary>
    public double? CertDays { get; set; }
}

/// <summary>Heartbeat row (identity: entity + kind + host); written only on a successful probe.</summary>
public class HealthRow
{
    /// <summary>Identity of the probed entity (container name / workload name).</summary>
    public string Entity { get; set; } = "";
    /// <summary>'docker' | 'k8s'.</summary>
    public string Kind { get; set; } = "";
    /// <summary>Raw cAdvisor instance for docker; '' for k8s.</summary>
    public string Host { get; set; } = "";
    public DateTime FetchedAt { get; set; }
    /// <summary>Probe round-trip time in milliseconds.</summary>
    public double LatencyMs { get; set; }
}

/// <summary>
/// Latest successful probe per identity (key "entity:kind:host" → this struct):
/// the heartbeat timestamp (down-detection) and the probe latency that produced
/// it (the detail page's latency stat card).
/// </summary>
public sealed class HealthLatest
{
    public DateTime FetchedAt { get; set; }
    /// <summary>Probe round-trip time in milliseconds of the latest success.</summary>
    public double? LatencyMs { get; set; }
}

/// <summary>
/// One event (append-only; PK = entity + kind + host + occurred_at + type).
/// counter: restart/recreate = delta count; scale = new targeted count
/// (k8s spec / k3s node count); host-restart/down/recovered = 1.
/// </summary>
public class EventRow
{
    /// <summary>Identity of the changed entity (host / workload / container / "k3s").</summary>
    public string Entity { get; set; } = "";
    /// <summary>'host' | 'k8s' | 'docker' | 'k3s'.</summary>
    public string Kind { get; set; } = "";
    /// <summary>Host name for docker events; null otherwise.</summary>
    public string? Host { get; set; }
    public DateTime OccurredAt { get; set; }
    /// <summary>'restart' | 'recreate' | 'scale' | 'host-restart' | 'down' | 'recovered'.</summary>
    public string Type { get; set; } = "";
    public int Counter { get; set; }
}

/// <summary>
/// Everything the collector persists in a single tick: one row per entity per
/// table plus the events computed for this fetch. Written in one transaction
/// (one commit total).
/// </summary>
public class TickData
{
    public List<HostRow> Hosts { get; set; } = new();
    public List<DiskRow> Disks { get; set; } = new();
    public List<DockerServiceRow> DockerServices { get; set; } = new();
    public List<K8sServiceRow> K8sServices { get; set; } = new();
    public List<GpuRow> Gpus { get; set; } = new();
    public List<TokenRow> Tokens { get; set; } = new();
    public K3sRow? K3s { get; set; }
    public List<EventRow> Events { get; set; } = new();
    public List<HealthRow> Health { get; set; } = new();
}
