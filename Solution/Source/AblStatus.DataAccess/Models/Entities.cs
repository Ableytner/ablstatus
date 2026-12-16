namespace AblStatus.DataAccess.Models;

/// <summary>A physical host node (raw data, no display shaping).</summary>
public class Host
{
    /// <summary>Short display name (e.g. "ainz").</summary>
    public string Id { get; set; } = "";
    /// <summary>Full node-exporter instance label (e.g. "ableytner-ainz").</summary>
    public string Instance { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}

/// <summary>A Kubernetes workload (deployment or statefulset; raw data, no display shaping).</summary>
public class KubernetesService
{
    public string Id { get; set; } = "";
    public string Namespace { get; set; } = "";
    /// <summary>Wanted replicas (spec).</summary>
    public int Spec { get; set; }
    /// <summary>Available replicas.</summary>
    public int Available { get; set; }
    /// <summary>Cumulative restarts.</summary>
    public double Restarts { get; set; }
    /// <summary>CPU in cores (nullable).</summary>
    public double? Cpu { get; set; }
    /// <summary>RAM in bytes (nullable).</summary>
    public double? Ram { get; set; }
    /// <summary>When the deployment last had a problem (grace-period data, collector-processed).</summary>
    public DateTime? LastProblemAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>A Docker container (raw data, no display shaping).</summary>
public class DockerService
{
    /// <summary>Display id: name (unique) or instance+name (colliding).</summary>
    public string Id { get; set; } = "";
    public string Instance { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Compose project (nullable).</summary>
    public string? Project { get; set; }
    /// <summary>CPU in cores (nullable).</summary>
    public double? Cpu { get; set; }
    /// <summary>RAM in bytes (nullable).</summary>
    public double? Ram { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>The GPU service (raw data, no display shaping).</summary>
public class GpuService
{
    public string Id { get; set; } = "";
    public double? Util { get; set; }
    public double? VramUsed { get; set; }
    public double? VramTotal { get; set; }
    public double? Temp { get; set; }
    public double? Power { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>The k3s cluster service (raw data, no display shaping).</summary>
public class K3sService
{
    public string Id { get; set; } = "";
    public int NodesReady { get; set; }
    public int NodesTotal { get; set; }
    /// <summary>Live pod count (nullable).</summary>
    public double? Pods { get; set; }
    /// <summary>etcd snapshot duration in seconds (nullable).</summary>
    public double? EtcdSnapshot { get; set; }
    /// <summary>Minimum cert expiry in days (nullable).</summary>
    public double? CertDays { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>One current datapoint (the always-latest value per series).</summary>
public class Datapoint
{
    /// <summary>Series key: "{serviceId}:{metricName}" or "system:{metricName}".</summary>
    public string Series { get; set; } = "";
    public DateTime Ts { get; set; }
    public double Value { get; set; }
    /// <summary>Second value (e.g. wanted-replicas for "frac" format). Nullable.</summary>
    public double? Value2 { get; set; }
    /// <summary>Optional hover detail string (e.g. "session counter: 1234"). Nullable.</summary>
    public string? Detail { get; set; }
}
