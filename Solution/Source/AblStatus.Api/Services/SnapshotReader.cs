using System.Globalization;
using AblStatus.Core.Collectors;
using AblStatus.Core.Configuration;
using AblStatus.Core.Models;
using AblStatus.DataAccess;
using AblStatus.DataAccess.Models;

namespace AblStatus.Api.Services;

/// <summary>
/// Reads the latest bucketed rows + recent events from the <see cref="Store"/>
/// and reconstructs the exact frontend <see cref="Snapshot"/> (display shaping:
/// labels, formats, units, status, grouping, uptime). This is the only place
/// that knows how the data looks on screen. Entities the last successful fetch
/// no longer reports (e.g. deleted services) are filtered out via
/// <see cref="ActiveServices"/> — their stored history is kept.
/// </summary>
public sealed class SnapshotReader(Store store, AblStatusOptions options, ActiveServices activeServices, SyncRegistry syncRegistry, InMemoryCache cache)
{
    // Display-level sync map (synced service id → target service id), rebuilt
    // by each Read(). The series endpoint reads it to redirect a synced
    // service's latency history to the target's. Swapped as a whole reference,
    // so concurrent readers always see a consistent snapshot.
    private volatile IReadOnlyDictionary<string, string> _syncTargets = new Dictionary<string, string>(StringComparer.Ordinal);

    // Trailing window the restart counters cover (overview column + detail
    // card), stored as a duration string parsed like the env-var config. The
    // metric label is built from the same string, so changing the window
    // changes the count and the label together.
    private const string RestartWindow = "24h";
    private static readonly TimeSpan RestartWindowDuration = AblStatusOptions.ParseDuration(RestartWindow, TimeSpan.FromHours(24));
    private static string RestartsLabel => $"Restarts ({RestartWindow})";

    /// <summary>
    /// Display-level sync map (synced service id → target service id) from the
    /// last <see cref="Read"/>. Empty before the first read or when nothing is
    /// synced.
    /// </summary>
    public IReadOnlyDictionary<string, string> SyncTargets() => _syncTargets;

    /// <summary>
    /// Builds the current <see cref="Snapshot"/> from the database.
    /// Returns null when no entities have been persisted yet (first run, before
    /// the first successful collect).
    /// </summary>
    public Snapshot? Read()
    {
        // All retained events (full retention window) so the restart/scale
        // cells can show a cumulative SUM(counter); the "grace" window is
        // filtered below.
        var latest = store.ReadLatest(options.PruneAfterDuration);

        // Hide entities the last successful fetch no longer reports (e.g. a
        // deleted service). The stored history is kept (pruned after the
        // retention window), so a returning service reappears with its data
        // intact. Before the first successful fetch the registry is empty and
        // nothing is filtered — the persisted data shows as-is until the first
        // tick lands.
        var active = activeServices.Get();
        if (active.Populated)
        {
            RemoveInactive(latest.Hosts, active.Hosts);
            RemoveInactive(latest.K8sServices, active.K8sServices);
            RemoveInactive(latest.DockerServices, active.DockerServices);
            RemoveInactive(latest.Gpus, active.Gpus);
            if (!active.K3s) latest.K3s = null;
        }

        if (latest.Hosts.Count == 0 && latest.K8sServices.Count == 0 && latest.DockerServices.Count == 0
            && latest.Gpus.Count == 0 && latest.K3s is null)
            return null;

        var now = DateTime.UtcNow;
        var graceCutoff = now - options.RestartGraceDuration;
        // Only events within the configured grace period count toward the "degraded" grace.
        var recentEvents = latest.Events.Where(e => e.OccurredAt >= graceCutoff).ToList();
        var services = new List<Service>();
        var hostActuals = new List<Metric>();

        // ---- health probes: rolling uptime per identity ----
        // "Probed" = has a heartbeat row in the retention window. The uptime
        // window runs from the identity's first recorded heartbeat (cached in
        // InMemoryCache), clamped to the retention window; Uptime = fraction
        // of expected ticks with a success row over it. Non-probed services
        // keep their derived status and show "-" for uptime. Down detection
        // (a stale heartbeat) lives in the per-service builders.
        var since = now - options.PruneAfterDuration;
        var uptimeFor = BuildUptimeResolver(store.ReadUptime(since), since, now);

        // ---- hosts ----
        foreach (var (id, h) in latest.Hosts)
        {
            double? cpu = h.CpuUtilization;
            double? ram = Pct(h.RamUsedBytes, h.RamTotalBytes);
            double? cpuCores = h.CpuCores;
            double? cpuTotal = h.CpuTotalCores;
            double? ramUsed = h.RamUsedBytes;
            double? ramTotal = h.RamTotalBytes;

            if (cpuCores.HasValue)
                hostActuals.Add(Metric($"cpuByHost:{id}", "CPU cores", "cores", cpuCores, "cores", hidden: true));
            if (cpuTotal.HasValue)
                hostActuals.Add(Metric($"cpuTotalByHost:{id}", "CPU cores total", "cores", cpuTotal, "cores", hidden: true));
            if (ramUsed.HasValue)
                hostActuals.Add(Metric($"ramByHost:{id}", "RAM used", "bytes", ramUsed, "bytes", hidden: true));
            if (ramTotal.HasValue)
                hostActuals.Add(Metric($"ramTotalByHost:{id}", "RAM total", "bytes", ramTotal, "bytes", hidden: true));

            // Per-disk metrics from the disks table (keys are "{id}:{mountpoint}").
            var diskMetrics = new List<Metric>();
            var diskKeys = latest.Disks.Keys
                .Where(k => k.StartsWith(id + ":", StringComparison.Ordinal))
                .OrderBy(k => k[(id.Length + 1)..] == "/" ? 0 : 1)
                .ThenBy(k => k, StringComparer.Ordinal)
                .ToList();

            foreach (var key in diskKeys)
            {
                var mp = key[(id.Length + 1)..];
                var d = latest.Disks[key];
                var b = mp == "/" ? "" : $":{mp}";
                var mountLabel = mp == "/" ? "Root disk" : mp;
                string? dDetail = null;
                if (d.UsedBytes.HasValue && d.TotalBytes.HasValue)
                    dDetail = $"{FmtBytes(d.UsedBytes.Value)} / {FmtBytes(d.TotalBytes.Value)}";

                diskMetrics.Add(Metric("disk" + b, mountLabel, "pct", Pct(d.UsedBytes, d.TotalBytes), "%", null, dDetail));
                diskMetrics.Add(Metric("diskUsed" + b, "Disk used", "bytes", d.UsedBytes, "bytes", hidden: true));
                diskMetrics.Add(Metric("diskTotal" + b, "Disk total", "bytes", d.TotalBytes, "bytes", hidden: true));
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
                Uptime = null,
                Updated = h.FetchedAt,
                Metrics = hostMetrics,
            });
        }

        // ---- kubernetes ----
        foreach (var k in latest.K8sServices.Values)
        {
            services.Add(BuildK8sService(k, latest, recentEvents, uptimeFor));
        }

        // ---- gpu (one service; values aggregated across all gpu rows) ----
        if (latest.Gpus.Count > 0)
        {
            double? gUtil = latest.Gpus.Values.Where(g => g.Utilization.HasValue).Select(g => g.Utilization!.Value).DefaultIfEmpty().Max();
            double? gVramPct = latest.Gpus.Values
                .Where(g => g.VramUsedBytes is { } vu && g.VramTotalBytes is { } vt && vt > 0)
                .Select(g => g.VramUsedBytes!.Value / g.VramTotalBytes!.Value * 100)
                .DefaultIfEmpty()
                .Max();
            double? gTemp = latest.Gpus.Values.Where(g => g.Temperature.HasValue).Select(g => g.Temperature!.Value).DefaultIfEmpty().Max();
            double? gPower = latest.Gpus.Values.Where(g => g.PowerWatts.HasValue).Select(g => g.PowerWatts!.Value).DefaultIfEmpty().Max();
            var gpuUpdated = latest.Gpus.Values.Select(g => g.FetchedAt).DefaultIfEmpty().Max();

            // Energy over the full retention window, so this always covers
            // all retained data. Card only — a fixed retention aggregate has
            // no meaningful per-range history to chart.
            var energy = store.ReadGpuEnergyKwh(now - options.PruneAfterDuration);

            services.Add(new Service
            {
                Id = "gpu",
                Name = "AMD RX 9070 XT",
                Group = "gpu",
                Description = "GPU",
                Status = gUtil.HasValue ? Status.Up : Status.Unknown,
                Uptime = null,
                Updated = gpuUpdated,
                Metrics = new List<Metric>
                {
                    Metric("util", "Utilisation", "pct", gUtil, "%"),
                    Metric("vram", "VRAM", "pct", gVramPct, "%"),
                    Metric("temp", "Temp", "c", gTemp, "°C"),
                    Metric("power", "Power", "w", gPower, "W"),
                    Metric("energy", $"Power used ({options.PruneAfter})", "kwh", energy, "kWh", cardOnly: true),
                },
            });
        }

        // ---- k3s ----
        if (latest.K3s is { } k3s)
        {
            Status k3sStatus;
            var ready = k3s.ReadyNodeCount ?? 0;
            var total = k3s.NodeCount ?? 0;
            if (ready == 0) k3sStatus = Status.Down;
            else if (ready < total) k3sStatus = Status.Degraded;
            else if (k3s.CertDays is { } cd && cd < 7) k3sStatus = Status.Degraded;
            else k3sStatus = Status.Up;

            services.Add(new Service
            {
                Id = "k3s",
                Name = "k3s cluster",
                Group = "k3s",
                Description = $"{ready}/{total} nodes ready",
                Status = k3sStatus,
                Uptime = null,
                Updated = k3s.FetchedAt,
                Metrics = new List<Metric>
                {
                    Metric("nodes", "Nodes ready", "num", k3s.ReadyNodeCount, null),
                    Metric("pods", "Pods", "num", k3s.PodCount, null),
                    Metric("etcdSnapshot", "etcd snapshot", "s", k3s.EtcdSnapshotSeconds, "s"),
                    Metric("certDays", "Cert expiry", "d", k3s.CertDays, "d"),
                },
            });
        }

        // ---- docker containers ----
        foreach (var d in latest.DockerServices.Values
            .OrderBy(d => d.Container, StringComparer.Ordinal)
            .ThenBy(d => d.Host, StringComparer.Ordinal))
        {
            services.Add(BuildDockerService(d, latest, recentEvents, uptimeFor));
        }

        // ---- healthcheck sync: mirror the referenced service's health ----
        _syncTargets = ApplySyncedHealth(services, syncRegistry.Get());

        // ---- groups + overview ----
        var groupOrder = new[] { "hosts", "kubernetes", "containers", "gpu", "k3s" };
        var groups = groupOrder.Select(id => new Group
        {
            Id = id,
            Name = GroupName(id),
            Status = Status.Up,
            Services = new List<Service>(),
        }).ToDictionary(g => g.Id);

        var counts = new Dictionary<Status, int>();
        double totalUptime = 0;
        int uptimeCount = 0;
        foreach (var svc in services)
        {
            var g = groups[svc.Group];
            g.Services.Add(svc);
            g.ServiceCount++;
            if (svc.Status == Status.Up) g.UpCount++;
            g.Status = g.Status.Worse(svc.Status);
            // Uptime is only averaged over probed services (non-null).
            if (svc.Uptime is { } u)
            {
                totalUptime += u;
                uptimeCount++;
            }
            counts[svc.Status] = counts.GetValueOrDefault(svc.Status) + 1;
        }
        foreach (var g in groups.Values)
        {
            var probed = g.Services.Where(m => m.Uptime.HasValue).Select(m => m.Uptime!.Value);
            if (probed.Any()) g.Uptime = probed.Average();
        }

        var overall = Status.Up;
        if (counts.GetValueOrDefault(Status.Down, 0) > 0) overall = Status.Down;
        else if (counts.GetValueOrDefault(Status.Degraded, 0) > 0) overall = Status.Degraded;

        // System aggregates, derived from the per-host rows (not stored):
        // cluster CPU = avg host cpu%, cores = sum of host cores in use,
        // cluster RAM = sum of host ram bytes / GiB.
        var hostCpus = latest.Hosts.Values.Where(x => x.CpuUtilization.HasValue).Select(x => x.CpuUtilization!.Value).ToList();
        var hostCores = latest.Hosts.Values.Where(x => x.CpuCores.HasValue).Select(x => x.CpuCores!.Value).ToList();
        var hostRamUsed = latest.Hosts.Values.Where(x => x.RamUsedBytes.HasValue).Select(x => x.RamUsedBytes!.Value).ToList();
        var systemCpu = hostCpus.Count > 0 ? hostCpus.Average() : (double?)null;
        var systemCpuCores = hostCores.Count > 0 ? hostCores.Sum() : (double?)null;
        var systemRam = hostRamUsed.Count > 0 ? hostRamUsed.Sum() / 1073741824.0 : (double?)null;
        var systemGpuUtil = latest.Gpus.Values.Where(g => g.Utilization.HasValue).Select(g => g.Utilization!.Value).DefaultIfEmpty().Max();

        var systemMetrics = new List<Metric>
        {
            Metric("cpu", "Cluster CPU", "pct", systemCpu, "%"),
            Metric("cpuCores", "CPU cores", "cores", systemCpuCores, "cores"),
            Metric("ram", "Cluster RAM", "gib", systemRam, "GiB"),
            Metric("gpuUtil", "GPU", "pct", systemGpuUtil, "%"),
        };
        systemMetrics.AddRange(hostActuals);

        // Tokens (restart-safe cumulative total + per-supplier session detail).
        // Total = sum of each supplier's latest cumulative total; the detail
        // shows each supplier's raw session counter.
        if (latest.Tokens.Count > 0)
        {
            var total = latest.Tokens.Values.Where(t => t.TotalTokens.HasValue).Sum(t => t.TotalTokens!.Value);
            var detail = latest.Tokens.Values
                .Where(t => t.ReportedTokens.HasValue)
                .Select(t => $"{t.Name}: {t.ReportedTokens!.Value:0}")
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();
            systemMetrics.Add(new Metric
            {
                Name = "tokens",
                Label = "total tokens",
                Format = "tokens",
                Unit = "tokens",
                Value = total,
                Detail = detail.Count > 0 ? string.Join(", ", detail) : null,
            });
        }

        var overview = new Overview
        {
            TotalServices = services.Count,
            Up = counts.GetValueOrDefault(Status.Up),
            Degraded = counts.GetValueOrDefault(Status.Degraded),
            Down = counts.GetValueOrDefault(Status.Down),
            Unknown = counts.GetValueOrDefault(Status.Unknown),
            AvgUptime = uptimeCount > 0 ? totalUptime / uptimeCount : null,
            OverallStatus = overall,
            Groups = groupOrder.Where(id => groups[id].Services.Count > 0).Select(id => groups[id]).ToList(),
            SystemMetrics = systemMetrics,
            UpdatedAt = now,
        };

        return new Snapshot { Overview = overview, Services = services };
    }

    /// <summary>
    /// One service by id, for the detail page. An active service is returned as
    /// in the snapshot; a service the last successful fetch no longer reports
    /// (deleted) is returned with its last stored data and status
    /// <see cref="Status.Deleted"/> — the page stays reachable by direct link.
    /// Null when the id was never seen.
    /// </summary>
    public Service? ReadService(string id)
    {
        var svc = Read()?.Services.FirstOrDefault(s => s.Id == id);
        if (svc is not null) return svc;

        // Before the first successful fetch nothing is filtered, so every
        // persisted service was already found above; past that point a miss
        // means the service is no longer reported.
        if (!activeServices.Get().Populated) return null;

        return ReadDeletedService(id);
    }

    // ---- helpers ----

    /// <summary>
    /// Builds the deleted service for <paramref name="id"/> from the latest
    /// stored rows (docker, then k8s) with its last data and status
    /// <see cref="Status.Deleted"/>. Grace events are irrelevant once the
    /// status is forced, so none are passed to the builders.
    /// </summary>
    private Service? ReadDeletedService(string id)
    {
        var latest = store.ReadLatest(options.PruneAfterDuration);

        var now = DateTime.UtcNow;
        var since = now - options.PruneAfterDuration;
        var uptimeFor = BuildUptimeResolver(store.ReadUptime(since), since, now);

        // docker: bare name, or "instance+name" when the name ran on more than
        // one host (the docker group's id scheme).
        var plus = id.IndexOf('+');
        var docker = plus > 0
            ? latest.DockerServices.Values.FirstOrDefault(d => d.Host == id[..plus] && d.Container == id[(plus + 1)..])
            : latest.DockerServices.Values.Where(d => d.Container == id).OrderByDescending(d => d.FetchedAt).FirstOrDefault();
        if (docker is not null)
        {
            var svc = BuildDockerService(docker, latest, [], uptimeFor);
            svc.Status = Status.Deleted;
            return svc;
        }

        // k8s: bare workload name (names are unique across namespaces).
        var k8s = latest.K8sServices.Values.FirstOrDefault(k => k.Workload == id);
        if (k8s is not null)
        {
            var svc = BuildK8sService(k8s, latest, [], uptimeFor);
            svc.Status = Status.Deleted;
            return svc;
        }

        return null;
    }

    /// <summary>Shapes one k8s workload row into the frontend service.</summary>
    private Service BuildK8sService(K8sServiceRow k, LatestData latest, List<EventRow> recentEvents, Func<string, string, string, double?> uptimeFor)
    {
        var id = k.Workload;
        var ns = k.Namespace;

        double? cpu = k.CpuUtilization;
        double? ram = k.RamUtilization;
        double? avail = k.ReplicasReady.HasValue ? (double)k.ReplicasReady.Value : null;
        double? spec = k.ReplicasDesired.HasValue ? (double)k.ReplicasDesired.Value : null;

        Status status;
        if (avail is { } a && spec is { } sp)
        {
            if (a <= 0 && sp > 0) status = Status.Down;
            else if (a < sp) status = Status.Degraded;
            else status = Status.Up;
        }
        else status = Status.Unknown;

        // Grace: a restart or scale event within the grace period keeps it Degraded.
        if (status == Status.Up && recentEvents.Any(e => e.Kind == "k8s" && e.Entity == id && e.Type is "restart" or "scale"))
            status = Status.Degraded;

        // Health probe: a stale heartbeat (no success within the last two
        // fetches) overrides the derived status to Down.
        var k8sHealthKey = Store.HealthKey(id, "k8s", "");
        if (latest.Health.ContainsKey(k8sHealthKey) && HealthDown(latest, k8sHealthKey))
            status = Status.Down;

        // The restarts cell is the count within the trailing RestartWindow
        // (SUM of the 'restart' event counters since the cutoff). Card-only:
        // the detail page lists the events instead of charting the counter.
        var restartCutoff = DateTime.UtcNow - RestartWindowDuration;
        var restarts = latest.Events
            .Where(e => e.Kind == "k8s" && e.Entity == id && e.Type == "restart" && e.OccurredAt >= restartCutoff)
            .Sum(e => (double)e.Counter);

        var k8sMetrics = new List<Metric>
        {
            Metric("replicas", "Replicas", "frac", avail, null, spec),
            Metric("cpu", "CPU", "cores", cpu, "cores"),
            Metric("ram", "RAM", "bytes", ram, "B"),
            Metric("restarts", RestartsLabel, "num", restarts, null, cardOnly: true),
        };

        // Per-service disk I/O throughput (rootfs/writable layer). Only shown
        // when cAdvisor has an fs sample for this workload.
        if (k.FsReadBytes.HasValue)
        {
            k8sMetrics.Add(Metric("fsRead", "Disk read (5m avg)", "bps", k.FsReadBytes, "B/s"));
        }
        if (k.FsWriteBytes.HasValue)
        {
            k8sMetrics.Add(Metric("fsWrite", "Disk write (5m avg)", "bps", k.FsWriteBytes, "B/s"));
        }

        // Health probe latency (ms). Only probed services have a heartbeat
        // row; the card shows the latest probe, the chart the 5-min
        // averages (null-filled across down periods).
        if (latest.Health.TryGetValue(k8sHealthKey, out var k8sHealth) && k8sHealth.LatencyMs.HasValue)
        {
            k8sMetrics.Add(Metric("latency", "Latency", "ms", k8sHealth.LatencyMs, "ms"));
        }

        return new Service
        {
            Id = id,
            Name = id,
            Group = "kubernetes",
            Description = ns,
            Status = status,
            Uptime = latest.Health.ContainsKey(k8sHealthKey) ? uptimeFor(id, "k8s", "") : null,
            Updated = k.FetchedAt,
            Metrics = k8sMetrics,
        };
    }

    /// <summary>Shapes one docker container row into the frontend service.</summary>
    private Service BuildDockerService(DockerServiceRow d, LatestData latest, List<EventRow> recentEvents, Func<string, string, string, double?> uptimeFor)
    {
        // The frontend id: bare name when unique, else "instance+name".
        var inst = d.Host;
        var n = d.Container;
        var id = latest.DockerServices.Values.Count(x => x.Container == n) > 1 ? $"{inst}+{n}" : n;
        // The description is the host; the frontend builds the display name
        // "host · container" from it (svcDisplayName in app.js).
        var description = inst;

        // Grace: a recreate event within the grace period keeps it Degraded.
        // A stopped container drops out of cAdvisor, so there is no "down" state.
        var status = recentEvents.Any(e => e.Kind == "docker" && e.Entity == n && e.Host == inst && e.Type == "recreate")
            ? Status.Degraded
            : Status.Up;

        // Health probe: a stale heartbeat (no success within the last two
        // fetches) overrides the derived status to Down.
        var dockerHealthKey = Store.HealthKey(n, "docker", inst);
        if (latest.Health.ContainsKey(dockerHealthKey) && HealthDown(latest, dockerHealthKey))
            status = Status.Down;

        // The restarts cell is the recreate count within the trailing
        // RestartWindow (SUM of the 'recreate' event counters since the
        // cutoff). Card-only: the detail page lists the events instead of
        // charting the counter.
        var restartCutoff = DateTime.UtcNow - RestartWindowDuration;
        var restarts = latest.Events
            .Where(e => e.Kind == "docker" && e.Entity == n && e.Host == inst && e.Type == "recreate" && e.OccurredAt >= restartCutoff)
            .Sum(e => (double)e.Counter);

        var dockerMetrics = new List<Metric>
        {
            Metric("cpu", "CPU", "cores", d.CpuUtilization, "cores"),
            Metric("ram", "RAM", "bytes", d.RamUtilization, "B"),
            Metric("restarts", RestartsLabel, "num", restarts, null, cardOnly: true),
        };

        // Token suppliers (the tokens table is keyed by container name):
        // the cumulative total, restart-safe across the supplier's own
        // restarts.
        if (latest.Tokens.TryGetValue(n, out var tok) && tok.TotalTokens.HasValue)
        {
            dockerMetrics.Add(Metric("tokens", "Total tokens", "tokens", tok.TotalTokens.Value, "tokens"));
        }

        // Per-service disk I/O throughput (rootfs/writable layer). Only shown
        // when cAdvisor has an fs sample for this container.
        if (d.FsReadBytes.HasValue)
        {
            dockerMetrics.Add(Metric("fsRead", "Disk read (5m avg)", "bps", d.FsReadBytes, "B/s"));
        }
        if (d.FsWriteBytes.HasValue)
        {
            dockerMetrics.Add(Metric("fsWrite", "Disk write (5m avg)", "bps", d.FsWriteBytes, "B/s"));
        }

        // Health probe latency (ms). Only probed services have a heartbeat
        // row; the card shows the latest probe, the chart the 5-min
        // averages (null-filled across down periods).
        if (latest.Health.TryGetValue(dockerHealthKey, out var dockerHealth) && dockerHealth.LatencyMs.HasValue)
        {
            dockerMetrics.Add(Metric("latency", "Latency", "ms", dockerHealth.LatencyMs, "ms"));
        }

        return new Service
        {
            Id = id,
            Name = n,
            Group = "containers",
            Description = description,
            Status = status,
            Uptime = latest.Health.ContainsKey(dockerHealthKey) ? uptimeFor(n, "docker", inst) : null,
            Updated = d.FetchedAt,
            Metrics = dockerMetrics,
        };
    }

    /// <summary>
    /// Builds the per-identity uptime resolver: Uptime = successful ticks over
    /// the window from the identity's first recorded heartbeat, clamped to the
    /// retention window. The first-entry timestamp is immutable per identity,
    /// so it is cached in <see cref="InMemoryCache"/> and fetched from the
    /// store on a cache miss only. Identities with no heartbeat row in the
    /// window return null (not probed).
    /// </summary>
    private Func<string, string, string, double?> BuildUptimeResolver(
        Dictionary<string, int> uptimeMap, DateTime since, DateTime now)
    {
        return (entity, kind, host) =>
        {
            var key = Store.HealthKey(entity, kind, host);
            if (!uptimeMap.TryGetValue(key, out var upTicks)) return null;
            var first = cache.UptimeWindows.GetOrAdd(key,
                () => store.ReadFirstHeartbeat(entity, kind, host) ?? since);
            var start = first > since ? first : since;
            var expected = Math.Max(1, (int)Math.Floor((now - start).TotalSeconds / options.IntervalDuration.TotalSeconds));
            return Math.Clamp(upTicks / (double)expected * 100.0, 0, 100);
        };
    }

    /// <summary>True when the identity has a heartbeat but it is stale (no
    /// success within the last two fetches) — the "down" signal for probed
    /// services.</summary>
    private bool HealthDown(LatestData latest, string key) =>
        latest.Health.TryGetValue(key, out var last) && last.FetchedAt < DateTime.UtcNow - 2 * options.IntervalDuration;

    /// <summary>
    /// Mirrors the referenced service's health display — status, rolling uptime
    /// and probe latency — onto each synced service. Display time only, nothing
    /// is persisted. Single hop: the target's own (pre-mirror) values are used,
    /// so chains and cycles are never followed. A synced service keeps its own
    /// values when the target is not found or references itself. The synced
    /// service's own infrastructure metrics (replicas, CPU, RAM, restarts) are
    /// untouched. Returns the display-level map (synced id → target id) the
    /// series endpoint uses to redirect the latency history.
    /// </summary>
    private static IReadOnlyDictionary<string, string> ApplySyncedHealth(
        List<Service> services, IReadOnlyDictionary<string, string> syncs)
    {
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        if (syncs.Count == 0) return targets;

        // The targets' own health display, captured before any mirror is
        // applied, so chains and cycles are never followed (single hop).
        var ownStatus = services.Select(s => s.Status).ToArray();
        var ownUptime = services.Select(s => s.Uptime).ToArray();
        var ownLatency = services.Select(s => s.Metrics.FirstOrDefault(m => m.Name == "latency")).ToArray();

        for (int i = 0; i < services.Count; i++)
        {
            var svc = services[i];

            // Reconstruct the collector's health identity ("entity:kind:host").
            string key = svc.Group switch
            {
                "containers" => Store.HealthKey(svc.Name, "docker", svc.Description ?? ""),
                "kubernetes" => Store.HealthKey(svc.Id, "k8s", ""),
                _ => "",
            };
            if (key.Length == 0 || !syncs.TryGetValue(key, out var target) || string.IsNullOrEmpty(target)) continue;

            // Target lookup: same group first, then any service with a matching
            // id or name; first match wins.
            int? targetIndex = null;
            for (int pass = 0; pass < 2 && targetIndex is null; pass++)
            {
                for (int j = 0; j < services.Count; j++)
                {
                    if (j == i) continue; // self-reference: keep the own values
                    var t = services[j];
                    if (pass == 0 && t.Group != svc.Group) continue;
                    if (t.Id == target || t.Name == target) { targetIndex = j; break; }
                }
            }

            if (targetIndex is not { } ti) continue;

            svc.Status = ownStatus[ti];
            svc.Uptime = ownUptime[ti];
            if (ownLatency[ti] is { } latency)
            {
                svc.Metrics.RemoveAll(m => m.Name == "latency");
                svc.Metrics.Add(latency);
            }
            targets[svc.Id] = services[ti].Id;
        }

        return targets;
    }

    /// <summary>Removes every entry whose key is not in the active set (in place).</summary>
    private static void RemoveInactive<T>(Dictionary<string, T> entries, IReadOnlySet<string> active)
    {
        foreach (var key in entries.Keys.Where(k => !active.Contains(k)).ToList())
        {
            entries.Remove(key);
        }
    }

    private static string GroupName(string id) => id switch
    {
        "containers" => "Docker containers",
        "gpu" => "GPUs",
        _ => id,
    };

    private static Metric Metric(string name, string label, string format, double? value, string? unit, double? value2 = null, string? detail = null, bool hidden = false, bool cardOnly = false) => new()
    {
        Name = name,
        Label = label,
        Format = format,
        Value = value is not null && double.IsFinite(value.Value) ? value.Value : 0,
        Value2 = value2 is not null && double.IsFinite(value2.Value) ? value2.Value : (double?)null,
        Unit = unit,
        Detail = detail,
        Hidden = hidden,
        CardOnly = cardOnly,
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

    /// <summary>Percentage = used/total*100, or null when either is missing or total is 0.</summary>
    private static double? Pct(double? used, double? total)
        => used is { } u && total is { } t && t > 0 ? u / t * 100.0 : null;
}
