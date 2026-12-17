namespace AblStatus.DataAccess.Models;

// Row POCOs for the wide-table schema. Every table except `k3s` is keyed by
// `name` (a free-form string chosen by the collector); every table stores one
// row per tick at `fetched_at` (the tick time) and is pruned after the
// retention window. Historical series bucket the ticks into 5-minute windows
// and average them at read time (counters take the last value). `events` is
// append-only.

/// <summary>One bucketed row in the hosts table (key: hostname).</summary>
public class HostRow
{
    public string Name { get; set; } = "";
    public DateTime FetchedAt { get; set; }
    public double? CpuUtilization { get; set; }
    /// <summary>Cores in use (sum of non-idle rate). "system:cpuByHost:&lt;host&gt;".</summary>
    public double? CpuCores { get; set; }
    /// <summary>Total core count. "system:cpuTotalByHost:&lt;host&gt;".</summary>
    public double? CpuTotalCores { get; set; }
    public double? RamTotalBytes { get; set; }
    public double? RamUsedBytes { get; set; }
    public double? DiskTotalBytes { get; set; }
    public double? DiskUsedBytes { get; set; }
}

/// <summary>One bucketed row in the disks table (key: "hostname:mountpath").</summary>
public class DiskRow
{
    public string Name { get; set; } = "";
    public DateTime FetchedAt { get; set; }
    public double? TotalBytes { get; set; }
    public double? UsedBytes { get; set; }
}

/// <summary>
/// One tick row in the docker-compose-services table (key: "instance:service
/// name" — instance is the raw cAdvisor instance).
/// </summary>
public class DockerServiceRow
{
    public string Name { get; set; } = "";
    public DateTime FetchedAt { get; set; }
    public double? CpuUtilization { get; set; }
    public double? RamUtilization { get; set; }
}

/// <summary>One bucketed row in the kubernetes-services table (key: "namespace:workload name").</summary>
public class K8sServiceRow
{
    public string Name { get; set; } = "";
    public DateTime FetchedAt { get; set; }
    public int? ReplicasDesired { get; set; }
    public int? ReplicasReady { get; set; }
    public double? CpuUtilization { get; set; }
    public double? RamUtilization { get; set; }
    /// <summary>Cumulative restart count (running value, not a delta).</summary>
    public double? RestartsTotal { get; set; }
}

/// <summary>One bucketed row in the gpus table (key: "hostname:gpu name").</summary>
public class GpuRow
{
    public string Name { get; set; } = "";
    public DateTime FetchedAt { get; set; }
    public double? Utilization { get; set; }
    public double? VramTotalBytes { get; set; }
    public double? VramUsedBytes { get; set; }
    public double? Temperature { get; set; }
    public double? PowerWatts { get; set; }
}

/// <summary>One bucketed row in the tokens table (key: hardcoded "llamacpp").</summary>
public class TokenRow
{
    public string Name { get; set; } = "";
    public DateTime FetchedAt { get; set; }
    /// <summary>Restart-safe cumulative total (only ever increases).</summary>
    public double? TotalTokens { get; set; }
    /// <summary>Raw value reported by llamacpp this fetch.</summary>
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

/// <summary>
/// One event (append-only; PK = name + occurred_at + type).
/// counter: restart/recreate = 1; scale = new targeted pod count; host-restart = 1.
/// </summary>
public class EventRow
{
    public string Name { get; set; } = "";
    public DateTime OccurredAt { get; set; }
    /// <summary>'restart' | 'recreate' | 'scale' | 'host-restart'.</summary>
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
}
