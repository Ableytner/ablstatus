using System.Globalization;
using AblStatus.Core.Models;
using AblStatus.DataAccess;
using AblStatus.DataAccess.Models;

namespace AblStatus.Api.Services;

/// <summary>
/// Reads entities + datapoints from the <see cref="Store"/> and reconstructs
/// the exact frontend <see cref="Snapshot"/> (display shaping: labels, formats,
/// units, status, grouping, uptime). This is the only place that knows how the
/// data looks on screen.
/// </summary>
public sealed class SnapshotReader(Store store)
{
    private static readonly TimeSpan DegradedGrace = TimeSpan.FromHours(1);

    /// <summary>
    /// Builds the current <see cref="Snapshot"/> from the database.
    /// Returns null when no entities have been persisted yet (first run, before
    /// the first successful collect).
    /// </summary>
    public Snapshot? Read()
    {
        var (hosts, k8s, docker, gpu, k3s) = store.ReadEntities();
        if (hosts.Count == 0 && k8s.Count == 0 && docker.Count == 0 && gpu is null && k3s is null)
            return null;

        var datapoints = store.ReadDatapoints();
        var dpMap = datapoints.ToDictionary(d => d.Series, StringComparer.Ordinal);
        var now = DateTime.UtcNow;

        var services = new List<Service>();
        var hostActuals = new List<Metric>();

        // ---- hosts ----
        foreach (var h in hosts)
        {
            var id = h.Id;
            double? cpu = DpVal(dpMap, $"{id}:cpu");
            double? ram = DpVal(dpMap, $"{id}:ram");
            double? cpuCores = DpVal(dpMap, $"system:cpuByHost:{id}");
            double? cpuTotal = DpVal(dpMap, $"system:cpuTotalByHost:{id}");
            double? ramUsed = DpVal(dpMap, $"system:ramByHost:{id}");
            double? ramTotal = DpVal(dpMap, $"system:ramTotalByHost:{id}");

            if (cpuCores.HasValue)
                hostActuals.Add(Metric($"cpuByHost:{id}", "CPU cores", "cores", cpuCores, "cores", hidden: true));
            if (cpuTotal.HasValue)
                hostActuals.Add(Metric($"cpuTotalByHost:{id}", "CPU cores total", "cores", cpuTotal, "cores", hidden: true));
            if (ramUsed.HasValue)
                hostActuals.Add(Metric($"ramByHost:{id}", "RAM used", "bytes", ramUsed, "bytes", hidden: true));
            if (ramTotal.HasValue)
                hostActuals.Add(Metric($"ramTotalByHost:{id}", "RAM total", "bytes", ramTotal, "bytes", hidden: true));

            // Per-disk metrics: discover mountpoints from datapoints.
            var diskMetrics = new List<Metric>();
            var diskSeries = datapoints
                .Where(d => d.Series.StartsWith($"{id}:disk", StringComparison.Ordinal))
                .Where(d => !d.Series.Contains("Used", StringComparison.Ordinal) && !d.Series.Contains("Total", StringComparison.Ordinal))
                .Select(d => d.Series)
                .Distinct()
                .ToList();

            foreach (var series in diskSeries)
            {
                var mp = series[$"{id}:disk".Length..]; // "" or ":/mnt"
                var mountLabel = mp.Length == 0 ? "/" : mp[1..];
                var d = DpVal(dpMap, series);
                var dUsed = DpVal(dpMap, $"{id}:diskUsed{mp}");
                var dTotal = DpVal(dpMap, $"{id}:diskTotal{mp}");
                string? dDetail = null;
                if (dUsed.HasValue && dTotal.HasValue)
                    dDetail = $"{FmtBytes(dUsed.Value)} / {FmtBytes(dTotal.Value)}";

                var b = mp.Length == 0 ? "" : mp;
                diskMetrics.Add(Metric("disk" + b, mountLabel == "/" ? "Root disk" : mountLabel, "pct", d, "%", null, dDetail));
                diskMetrics.Add(Metric("diskUsed" + b, "Disk used", "bytes", dUsed, "bytes", hidden: true));
                diskMetrics.Add(Metric("diskTotal" + b, "Disk total", "bytes", dTotal, "bytes", hidden: true));
            }

            var status = Status.Up;
            if (diskMetrics.Any(m => m.Format == "pct" && m.Value >= 95)) status = Status.Degraded;
            if (cpu.HasValue && cpu.Value >= 95) status = status.Worse(Status.Degraded);

            string? cpuDetail = null, ramDetail = null;
            if (cpuCores.HasValue && cpuTotal.HasValue)
                cpuDetail = $"{cpuCores.Value:0.00} / {cpuTotal.Value:0} cores";
            if (ram.HasValue && ramUsed.HasValue && ramTotal.HasValue)
                ramDetail = $"{FmtBytes(ramUsed.Value)} / {FmtBytes(ramTotal.Value)}";

            var hostMetrics = new List<Metric>
            {
                Metric("cpu", "CPU", "pct", cpu, "%", null, cpuDetail),
                Metric("ram", "RAM", "pct", ram, "%", null, ramDetail),
            };
            hostMetrics.AddRange(diskMetrics);

            services.Add(new Service
            {
                Id = id,
                Name = id,
                Group = "hosts",
                Description = "Host node",
                Status = status,
                Uptime = 100.0,
                Updated = h.UpdatedAt,
                Metrics = hostMetrics,
            });
        }

        // ---- kubernetes ----
        foreach (var k in k8s)
        {
            var id = k.Id;
            double? cpu = k.Cpu;
            double? ram = k.Ram;
            var avail = (double)k.Available;
            var spec = (double)k.Spec;
            var restarts = k.Restarts;

            Status status;
            if (k.Available <= 0 && k.Spec > 0) status = Status.Down;
            else if (k.Available < k.Spec) status = Status.Degraded;
            else if (k.LastProblemAt is { } sinceProblem && now - sinceProblem < DegradedGrace) status = Status.Degraded;
            else status = Status.Up;

            services.Add(new Service
            {
                Id = id,
                Name = id,
                Group = "kubernetes",
                Description = k.Namespace,
                Status = status,
                Uptime = 100.0,
                Updated = k.UpdatedAt,
                Metrics = new List<Metric>
                {
                    Metric("replicas", "Replicas", "frac", avail, null, spec),
                    Metric("cpu", "CPU", "cores", cpu, "cores"),
                    Metric("ram", "RAM", "bytes", ram, "B"),
                    Metric("restarts", "Restarts", "num", restarts, null),
                },
            });
        }

        // ---- gpu ----
        if (gpu is not null)
        {
            double? gUtil = gpu.Util;
            double? gVramPct = gpu.VramUsed is { } vu && gpu.VramTotal is { } vt && vt > 0 ? vu / vt * 100 : null;

            services.Add(new Service
            {
                Id = "gpu",
                Name = "AMD RX 9070 XT",
                Group = "gpu",
                Description = "GPU",
                Status = gUtil.HasValue ? Status.Up : Status.Unknown,
                Uptime = 100.0,
                Updated = gpu.UpdatedAt,
                Metrics = new List<Metric>
                {
                    Metric("util", "Utilisation", "pct", gUtil, "%"),
                    Metric("vram", "VRAM", "pct", gVramPct, "%"),
                    Metric("temp", "Temp", "c", gpu.Temp, "°C"),
                    Metric("power", "Power", "w", gpu.Power, "W"),
                },
            });
        }

        // ---- k3s ----
        if (k3s is not null)
        {
            Status k3sStatus;
            if (k3s.NodesReady == 0) k3sStatus = Status.Down;
            else if (k3s.NodesReady < k3s.NodesTotal) k3sStatus = Status.Degraded;
            else if (k3s.CertDays is { } cd && cd < 7) k3sStatus = Status.Degraded;
            else k3sStatus = Status.Up;

            services.Add(new Service
            {
                Id = "k3s",
                Name = "k3s cluster",
                Group = "k3s",
                Description = $"{k3s.NodesReady}/{k3s.NodesTotal} nodes ready",
                Status = k3sStatus,
                Uptime = 100.0,
                Updated = k3s.UpdatedAt,
                Metrics = new List<Metric>
                {
                    Metric("nodes", "Nodes ready", "num", k3s.NodesReady, null),
                    Metric("pods", "Pods", "num", k3s.Pods, null),
                    Metric("etcdSnapshot", "etcd snapshot", "s", k3s.EtcdSnapshot, "s"),
                    Metric("certDays", "Cert expiry", "d", k3s.CertDays, "d"),
                },
            });
        }

        // ---- docker containers ----
        foreach (var d in docker)
        {
            var description = !string.IsNullOrEmpty(d.Project) ? $"{d.Instance} · compose: {d.Project}" : d.Instance;
            services.Add(new Service
            {
                Id = d.Id,
                Name = d.Name,
                Group = "containers",
                Description = description,
                Status = Status.Up,
                Uptime = 100.0,
                Updated = d.UpdatedAt,
                Metrics = new List<Metric>
                {
                    Metric("cpu", "CPU", "cores", d.Cpu, "cores"),
                    Metric("ram", "RAM", "bytes", d.Ram, "B"),
                },
            });
        }

        // ---- groups + overview ----
        var groupOrder = new[] { "hosts", "gpu", "kubernetes", "containers", "k3s" };
        var groups = groupOrder.Select(id => new Group
        {
            Id = id,
            Name = id == "containers" ? "Docker containers" : id,
            Status = Status.Up,
            Services = new List<Service>(),
        }).ToDictionary(g => g.Id);

        var counts = new Dictionary<Status, int>();
        double totalUptime = 0;
        foreach (var svc in services)
        {
            var g = groups[svc.Group];
            g.Services.Add(svc);
            g.ServiceCount++;
            if (svc.Status == Status.Up) g.UpCount++;
            g.Status = g.Status.Worse(svc.Status);
            totalUptime += svc.Uptime;
            counts[svc.Status] = counts.GetValueOrDefault(svc.Status) + 1;
        }
        foreach (var g in groups.Values)
        {
            if (g.Services.Count > 0) g.Uptime = g.Services.Average(m => m.Uptime);
        }

        var overall = Status.Up;
        if (counts.GetValueOrDefault(Status.Down, 0) > 0) overall = Status.Down;
        else if (counts.GetValueOrDefault(Status.Degraded, 0) > 0) overall = Status.Degraded;

        var systemCpu = DpVal(dpMap, "system:cpu");
        var systemCpuCores = DpVal(dpMap, "system:cpuCores");
        var systemRam = DpVal(dpMap, "system:ram");
        var systemGpuUtil = DpVal(dpMap, "system:gpuUtil");

        var systemMetrics = new List<Metric>
        {
            Metric("cpu", "Cluster CPU", "pct", systemCpu, "%"),
            Metric("cpuCores", "CPU cores", "cores", systemCpuCores, "cores"),
            Metric("ram", "Cluster RAM", "gib", systemRam, "GiB"),
            Metric("gpuUtil", "GPU", "pct", systemGpuUtil, "%"),
        };
        systemMetrics.AddRange(hostActuals);

        // llamacpp tokens (from datapoint, which has the cumulative total + detail)
        if (dpMap.TryGetValue("system:llamacppTokens", out var tokenDp))
        {
            systemMetrics.Add(new Metric
            {
                Name = "llamacppTokens",
                Label = "total tokens",
                Format = "tokens",
                Unit = "tokens",
                Value = tokenDp.Value,
                Detail = tokenDp.Detail,
            });
        }

        var overview = new Overview
        {
            TotalServices = services.Count,
            Up = counts.GetValueOrDefault(Status.Up),
            Degraded = counts.GetValueOrDefault(Status.Degraded),
            Down = counts.GetValueOrDefault(Status.Down),
            Unknown = counts.GetValueOrDefault(Status.Unknown),
            AvgUptime = services.Count > 0 ? totalUptime / services.Count : 0,
            OverallStatus = overall,
            Groups = groupOrder.Where(id => groups[id].Services.Count > 0).Select(id => groups[id]).ToList(),
            SystemMetrics = systemMetrics,
            UpdatedAt = now,
        };

        return new Snapshot { Overview = overview, Services = services };
    }

    // ---- helpers ----

    private static double? DpVal(Dictionary<string, Datapoint> dpMap, string series)
    {
        if (dpMap.TryGetValue(series, out var dp) && double.IsFinite(dp.Value))
            return dp.Value;
        return null;
    }

    private static Metric Metric(string name, string label, string format, double? value, string? unit, double? value2 = null, string? detail = null, bool hidden = false) => new()
    {
        Name = name,
        Label = label,
        Format = format,
        Value = value is not null && double.IsFinite(value.Value) ? value.Value : 0,
        Value2 = value2 is not null && double.IsFinite(value2.Value) ? value2.Value : (double?)null,
        Unit = unit,
        Detail = detail,
        Hidden = hidden,
    };

    private static string FmtBytes(double v)
    {
        if (!double.IsFinite(v)) return "–";
        string[] units = { "B", "KB", "MB", "GB", "TB", "PB" };
        int u = 0;
        double x = Math.Abs(v);
        while (x >= 1024 && u < units.Length - 1) { x /= 1024; u++; }
        return (u == 0 ? x.ToString("F0", CultureInfo.InvariantCulture) : x.ToString("F1", CultureInfo.InvariantCulture)) + " " + units[u];
    }
}
