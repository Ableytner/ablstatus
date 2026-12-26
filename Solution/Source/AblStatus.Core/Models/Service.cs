namespace AblStatus.Core.Models;

/// <summary>A monitored component.</summary>
public class Service
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public string? Description { get; set; }
    public string? Url { get; set; }
    public Status Status { get; set; }
    /// <summary>Rolling uptime percentage over a window from the first recorded heartbeat, clamped to the configured retention window; null when no healthcheck probe (rendered as "-").</summary>
    public double? Uptime { get; set; }
    public List<Metric> Metrics { get; set; } = new();
    public DateTime Updated { get; set; }
}

/// <summary>Aggregates services that belong together (e.g. "kubernetes", "media").</summary>
public class Group
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>Worst of member services.</summary>
    public Status Status { get; set; }
    /// <summary>Average of member services' uptime (non-null only); null when no member has a healthcheck.</summary>
    public double? Uptime { get; set; }
    public int ServiceCount { get; set; }
    public int UpCount { get; set; }
    public List<Service> Services { get; set; } = new();
}

/// <summary>The aggregated, system-wide statistics.</summary>
public class Overview
{
    public int TotalServices { get; set; }
    public int Up { get; set; }
    public int Degraded { get; set; }
    public int Down { get; set; }
    public int Unknown { get; set; }
    /// <summary>Average of all services' uptime (non-null only); null when none has a healthcheck.</summary>
    public double? AvgUptime { get; set; }
    public Status OverallStatus { get; set; }
    public List<Group> Groups { get; set; } = new();
    public List<Metric>? SystemMetrics { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>A point-in-time view of the whole system.</summary>
public class Snapshot
{
    public Overview Overview { get; set; } = new();
    public List<Service> Services { get; set; } = new();
}
