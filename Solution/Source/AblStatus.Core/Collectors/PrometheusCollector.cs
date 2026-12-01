using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AblStatus.Core.Models;

namespace AblStatus.Core.Collectors;

/// <summary>
/// Reads homelab metrics from a Prometheus-compatible HTTP API and builds a
/// <see cref="Snapshot"/> of five groups: hosts, kubernetes, containers, gpu
/// and k3s. <see cref="IBackfillable"/> seeds chart history straight from
/// Prometheus on first run.
/// </summary>
public sealed class PrometheusCollector(HttpClient http, string baseUrl) : ICollector, IBackfillable
{
    private readonly HttpClient _http = http;
    private readonly string _baseUrl = baseUrl.TrimEnd('/');

    public string Name => "prometheus";

    /// <summary>
    /// A deployment that has been fully healthy (all replicas up, no new
    /// restarts) for this long has its "degraded" status cleared. The restart
    /// counter is cumulative and never resets, so without this grace period a
    /// deployment that ever restarted would stay degraded forever.
    /// </summary>
    private static readonly TimeSpan DegradedGrace = TimeSpan.FromHours(1);

    // Per-deployment status state, kept across ticks (the collector is a
    // singleton). `lastProblemAt` is when the deployment last had a problem
    // (replicas down or a new restart); `lastRestarts` is the previous
    // cumulative restart count, used to detect new restarts. Keyed by
    // (namespace, deployment).
    private sealed class DepStatus
    {
        public DateTime? LastProblemAt;
        public double? LastRestarts;
    }

    private readonly ConcurrentDictionary<(string ns, string dep), DepStatus> _depStatus = new();

    // ------------------------------------------------------------------
    // Live snapshot
    // ------------------------------------------------------------------

    public async Task<Snapshot> CollectAsync(CancellationToken ct = default)
    {
        // Fire every instant query in parallel.
        var hosts = await QueryAsync("up{job=~\"node-exporter.*\"}", ct);
        var hostCpu = await QueryAsync("100 - avg(rate(node_cpu_seconds_total{mode=\"idle\"}[5m])) by (instance) * 100", ct);
        var hostRam = await QueryAsync("(1 - node_memory_MemAvailable_bytes / node_memory_MemTotal_bytes) * 100", ct);
        // Per-disk usage: every real disk on every host (see DiskFlt), not just
        // the root mount. Each (instance, mountpoint) pair is its own series.
        var hostDisk = await QueryAsync($"(1 - node_filesystem_avail_bytes{{{DiskFlt}}} / node_filesystem_size_bytes{{{DiskFlt}}}) * 100", ct);
        // Raw values behind each host percentage, surfaced as hover detail.
        var hostCpuCores = await QueryAsync("count(node_cpu_seconds_total{mode=\"idle\"}) by (instance)", ct);
        var hostRamTotal = await QueryAsync("node_memory_MemTotal_bytes", ct);
        var hostRamUsed = await QueryAsync("node_memory_MemTotal_bytes - node_memory_MemAvailable_bytes", ct);
        var hostDiskTotal = await QueryAsync($"node_filesystem_size_bytes{{{DiskFlt}}}", ct);
        var hostDiskUsed = await QueryAsync($"node_filesystem_size_bytes{{{DiskFlt}}} - node_filesystem_avail_bytes{{{DiskFlt}}}", ct);

        var depSpec = await QueryAsync("kube_deployment_spec_replicas", ct);
        var depAvail = await QueryAsync("kube_deployment_status_replicas_available", ct);
        var depRestarts = await QueryAsync("sum by (namespace, pod) (kube_pod_container_status_restarts_total)", ct);
        // Per-workload CPU (cores) + RAM (working set) from kubelet cAdvisor:
        // pod-slice cgroups are joined to kube_pod_info on the pod uid, then
        // summed per workload. rate() wraps the raw counter (before the join)
        // because a range may only be applied to a vector selector.
        var k8sCpu = await QueryAsync(K8sCpuByWorkload(), ct);
        var k8sRam = await QueryAsync(K8sRamByWorkload(), ct);

        var gpuUtil = await QueryAsync("amd_gpu_gfx_activity", ct);
        var gpuVramUsed = await QueryAsync("amd_gpu_used_vram", ct);
        var gpuVramTotal = await QueryAsync("amd_gpu_total_vram", ct);
        var gpuTemp = await QueryAsync("amd_gpu_junction_temperature", ct);
        var gpuPower = await QueryAsync("amd_gpu_average_package_power", ct);

        var etcd = await QueryAsync("sum(increase(k3s_etcd_snapshot_reconcile_duration_seconds_sum[24h])) / sum(increase(k3s_etcd_snapshot_reconcile_duration_seconds_count[24h]))", ct);
        var certs = await QueryAsync("k3s_certificate_expiration_seconds", ct);
        var nodes = await QueryAsync("kube_node_status_condition{condition=\"Ready\"}", ct);

        // Cluster-wide aggregates (all node-exporter nodes): total CPU used
        // (cores) and total RAM used (bytes). These back the overview "Cluster
        // CPU" / "Cluster RAM" charts and are persisted as system:cpuCores /
        // system:ram.
        var clusterCpuCores = await QueryAsync("sum(rate(node_cpu_seconds_total{job=~\"node-exporter.*\", mode!=\"idle\"}[5m]))", ct);
        var clusterRam = await QueryAsync("sum(node_memory_MemTotal_bytes{job=~\"node-exporter.*\"}) - sum(node_memory_MemAvailable_bytes{job=~\"node-exporter.*\"})", ct);
        // Total live pods: the best available "pods created" proxy — ARC runner
        // churn shows up as step changes in this count.
        var livePods = await QueryAsync("count(kube_pod_info)", ct);

        // llamacpp-server: tokens generated this session. A Prometheus counter
        // that resets to 0 whenever llamacpp restarts, so the raw value is only
        // a per-session figure. It is exposed as a system metric; CollectorService
        // accumulates it across llamacpp restarts (and survives dashboard restarts)
        // before it is shown.
        var llamacppTokens = await QueryAsync("sum(llamacpp:tokens_predicted_total)", ct);

        // Docker containers (cAdvisor): per-container CPU (cores) + RAM (working
        // set) across BOTH hosts. job=~"cadvisor-docker(-fith)?" matches ainz
        // ("cadvisor-docker") and fith ("cadvisor-docker-fith"); grouping by
        // (instance, name) keeps same-named containers on different hosts apart.
        var contCpu = await QueryAsync("sum by (instance, name) (rate(container_cpu_usage_seconds_total{job=~\"cadvisor-docker(-fith)?\", id=~\".system.slice.docker-.*\"}[5m]))", ct);
        var contRam = await QueryAsync("container_memory_working_set_bytes{job=~\"cadvisor-docker(-fith)?\", id=~\".system.slice.docker-.*\"}", ct);

        var now = DateTime.UtcNow;

        // ---- hosts ----
        var hostNames = hosts
            .Where(r => r.Value == 1)
            .Select(r => r.Labels.GetValueOrDefault("instance"))
            .Where(h => !string.IsNullOrEmpty(h))
            .Select(h => h!)
            .Distinct()
            .OrderBy(h => h, StringComparer.Ordinal)
            .ToList();

        var services = new List<Service>();
        // Per-host actuals (cores / RAM bytes) behind the "Cluster CPU/memory
        // per host" percentage charts. Hidden metrics: persisted for the
        // tooltip series, never rendered as cards.
        var hostActuals = new List<Metric>();

        foreach (var host in hostNames)
        {
            // The instance label is the full hostname ("ableytner-ainz"); the
            // prefix is split off so ids, routes and persisted series keys use
            // the short name ("ainz"). Hosts without it (fith) are unchanged.
            var id = HostDisplayName(host);
            var cpu = Val(hostCpu, r => r.Labels.GetValueOrDefault("instance") == host);
            var ram = Val(hostRam, r => r.Labels.GetValueOrDefault("instance") == host);

            var cpuCores = Val(hostCpuCores, r => r.Labels.GetValueOrDefault("instance") == host);
            var ramTotal = Val(hostRamTotal, r => r.Labels.GetValueOrDefault("instance") == host);
            var ramUsed = Val(hostRamUsed, r => r.Labels.GetValueOrDefault("instance") == host);
            // Live points for the per-host tooltip series (backfill alone would
            // leave them stale after the backfill window).
            if (cpuCores.HasValue)
                hostActuals.Add(Metric($"cpuByHost:{id}", "CPU cores", "cores", cpuCores, "cores", hidden: true));
            if (ramUsed.HasValue)
                hostActuals.Add(Metric($"ramByHost:{id}", "RAM used", "bytes", ramUsed, "bytes", hidden: true));
            if (ramTotal.HasValue)
                hostActuals.Add(Metric($"ramTotalByHost:{id}", "RAM total", "bytes", ramTotal, "bytes", hidden: true));

            // Every real disk on this host becomes its own metric: the root
            // mount keeps the historic name "disk" (and its persisted series),
            // the others are "disk:<mountpoint>". Root first, then in
            // mountpoint order.
            var mountpoints = hostDisk
                .Where(r => r.Labels.GetValueOrDefault("instance") == host)
                .Select(r => r.Labels.GetValueOrDefault("mountpoint"))
                .Where(mp => !string.IsNullOrEmpty(mp))
                .Distinct()
                .OrderBy(mp => mp == "/" ? 0 : 1)
                .ThenBy(mp => mp!, StringComparer.Ordinal)
                .ToList();

            var diskMetrics = new List<Metric>();
            foreach (var mp in mountpoints)
            {
                var d = Val(hostDisk, r => r.Labels.GetValueOrDefault("instance") == host && r.Labels.GetValueOrDefault("mountpoint") == mp);
                var dTotal = Val(hostDiskTotal, r => r.Labels.GetValueOrDefault("instance") == host && r.Labels.GetValueOrDefault("mountpoint") == mp);
                var dUsed = Val(hostDiskUsed, r => r.Labels.GetValueOrDefault("instance") == host && r.Labels.GetValueOrDefault("mountpoint") == mp);
                string? dDetail = null;
                if (dUsed.HasValue && dTotal.HasValue)
                    dDetail = $"{FmtBytes(dUsed.Value)} / {FmtBytes(dTotal.Value)}";
                // The plotted percentage plus the byte actuals behind it. The
                // actuals are hidden metrics: persisted (so the hover tooltip
                // can show "used / total" per point) but not rendered.
                var b = mp == "/" ? "" : $":{mp}";
                diskMetrics.Add(Metric("disk" + b, mp == "/" ? "Root disk" : mp!, "pct", d, "%", null, dDetail));
                diskMetrics.Add(Metric("diskUsed" + b, "Disk used", "bytes", dUsed, "bytes", hidden: true));
                diskMetrics.Add(Metric("diskTotal" + b, "Disk total", "bytes", dTotal, "bytes", hidden: true));
            }

            var status = Status.Up;
            // Only the percentage metrics count (the hidden byte actuals live
            // in diskMetrics too and are not comparable to 95).
            if (diskMetrics.Any(m => m.Format == "pct" && m.Value >= 95)) status = Status.Degraded;
            if (cpu.HasValue && cpu.Value >= 95) status = status.Worse(Status.Degraded);

            string? cpuDetail = null, ramDetail = null;
            if (cpu.HasValue && cpuCores.HasValue)
                cpuDetail = $"{cpu.Value / 100.0 * cpuCores.Value:0.00} / {cpuCores.Value:0} cores";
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
                Updated = now,
                Metrics = hostMetrics,
            });
        }

        // ---- kubernetes deployments ----
        var podsByDep = new Dictionary<(string ns, string dep), double>();
        foreach (var r in depRestarts)
        {
            var pod = r.Labels.GetValueOrDefault("pod");
            var ns = r.Labels.GetValueOrDefault("namespace");
            if (string.IsNullOrEmpty(pod) || string.IsNullOrEmpty(ns)) continue;
            var dep = DeploymentFromPod(pod);
            if (dep is null) continue;
            var key = (ns, dep);
            podsByDep[key] = podsByDep.GetValueOrDefault(key) + r.Value;
        }

        // Per-deployment CPU/RAM from the cAdvisor join. The join is grouped by
        // (namespace, created_by_name); created_by_name is the ReplicaSet for a
        // Deployment, so we strip its trailing hash to recover the deployment
        // name and re-sum (a deployment may momentarily span >1 ReplicaSet).
        var k8sCpuByDep = WorkloadToDep(k8sCpu);
        var k8sRamByDep = WorkloadToDep(k8sRam);

        var depKeys = depSpec
            .Select(r => (ns: r.Labels.GetValueOrDefault("namespace"), dep: r.Labels.GetValueOrDefault("deployment")))
            .Where(t => !string.IsNullOrEmpty(t.dep) && !string.IsNullOrEmpty(t.ns))
            .Select(t => (ns: t.ns!, dep: t.dep!))
            .Distinct()
            .OrderBy(t => t.ns, StringComparer.Ordinal).ThenBy(t => t.dep, StringComparer.Ordinal);

        foreach (var (ns, dep) in depKeys)
        {
            var spec = depSpec.FirstOrDefault(r => r.Labels.GetValueOrDefault("namespace") == ns && r.Labels.GetValueOrDefault("deployment") == dep)?.Value ?? 0;
            var avail = depAvail.FirstOrDefault(r => r.Labels.GetValueOrDefault("namespace") == ns && r.Labels.GetValueOrDefault("deployment") == dep)?.Value ?? 0;
            var restarts = podsByDep.GetValueOrDefault((ns, dep));
            var cpu = k8sCpuByDep.GetValueOrDefault((ns, dep));
            var ram = k8sRamByDep.GetValueOrDefault((ns, dep));
            var st = _depStatus.GetOrAdd((ns, dep), _ => new DepStatus());

            // A deployment is "degraded" while it is not fully available, and
            // for up to <see cref="DegradedGrace"/> after its last problem
            // (replicas down or a new restart). The restart counter is
            // cumulative and never resets, so the grace window — not the raw
            // count — decides when the degraded status clears.
            var replicasDown = avail < spec;
            var newRestart = st.LastRestarts is { } prev && restarts > prev;
            if (replicasDown || newRestart) st.LastProblemAt = now;
            st.LastRestarts = restarts;

            Status status;
            if (avail <= 0 && spec > 0) status = Status.Down;
            else if (replicasDown) status = Status.Degraded;
            else if (st.LastProblemAt is { } sinceProblem && now - sinceProblem < DegradedGrace) status = Status.Degraded;
            else status = Status.Up;

            services.Add(new Service
            {
                Id = dep,
                Name = dep,
                Group = "kubernetes",
                Description = ns,
                Status = status,
                Uptime = 100.0,
                Updated = now,
                Metrics = new List<Metric>
                {
                    // "replicas/wanted" as a single column (avail/spec).
                    Metric("replicas", "Replicas", "frac", avail, null, spec),
                    Metric("cpu", "CPU", "cores", cpu, "cores"),
                    Metric("ram", "RAM", "bytes", ram, "B"),
                    Metric("restarts", "Restarts", "num", restarts, null),
                },
            });
        }

        // ---- gpu ----
        var gUtil = gpuUtil.FirstOrDefault()?.Value;
        var gUsed = gpuVramUsed.FirstOrDefault()?.Value;
        var gTotal = gpuVramTotal.FirstOrDefault()?.Value;
        var gTemp = gpuTemp.FirstOrDefault()?.Value;
        var gPower = gpuPower.FirstOrDefault()?.Value;
        double? gVramPct = gUsed.HasValue && gTotal.HasValue && gTotal.Value > 0 ? gUsed.Value / gTotal.Value * 100 : null;

        services.Add(new Service
        {
            Id = "gpu",
            Name = "AMD RX 9070 XT",
            Group = "gpu",
            Description = "GPU",
            Status = gUtil.HasValue ? Status.Up : Status.Unknown,
            Uptime = 100.0,
            Updated = now,
            Metrics = new List<Metric>
            {
                Metric("util", "Utilisation", "pct", gUtil, "%"),
                Metric("vram", "VRAM", "pct", gVramPct, "%"),
                Metric("temp", "Temp", "c", gTemp, "°C"),
                Metric("power", "Power", "w", gPower, "W"),
            },
        });

        // ---- k3s ----
        var etcdV = Val(etcd, _ => true);
        double? certDays = certs.Count > 0 ? certs.Min(r => r.Value) / 86400.0 : null;
        var nodesReady = nodes.Where(r => r.Labels.GetValueOrDefault("status") == "true" && r.Value == 1)
            .Select(r => r.Labels.GetValueOrDefault("node"))
            .Where(n => !string.IsNullOrEmpty(n)).Distinct().Count();
        var nodesTotal = nodes.Where(r => r.Labels.ContainsKey("node"))
            .Select(r => r.Labels.GetValueOrDefault("node")).Distinct().Count();

        Status k3sStatus;
        if (nodesReady == 0) k3sStatus = Status.Down;
        else if (nodesReady < nodesTotal) k3sStatus = Status.Degraded;
        else if (certDays.HasValue && certDays.Value < 7) k3sStatus = Status.Degraded;
        else k3sStatus = Status.Up;

        services.Add(new Service
        {
            Id = "k3s",
            Name = "k3s cluster",
            Group = "k3s",
            Description = $"{nodesReady}/{nodesTotal} nodes ready",
            Status = k3sStatus,
            Uptime = 100.0,
            Updated = now,
            Metrics = new List<Metric>
            {
                Metric("nodes", "Nodes ready", "num", nodesReady, null),
                Metric("pods", "Pods", "num", Val(livePods, _ => true), null),
                Metric("etcdSnapshot", "etcd snapshot", "s", etcdV, "s"),
                Metric("certDays", "Cert expiry", "d", certDays, "d"),
            },
        });

        // ---- docker containers (cAdvisor) ----
        // Union of (instance, name) pairs seen in either query, so a container
        // that reports only one of the two still shows up.
        var contPairs = new List<(string instance, string name)>();
        var seenPairs = new HashSet<(string, string)>();
        foreach (var r in contCpu)
        {
            var inst = r.Labels.GetValueOrDefault("instance");
            var n = r.Labels.GetValueOrDefault("name");
            if (!string.IsNullOrEmpty(inst) && !string.IsNullOrEmpty(n) && seenPairs.Add((inst!, n!)))
                contPairs.Add((inst!, n!));
        }
        foreach (var r in contRam)
        {
            var inst = r.Labels.GetValueOrDefault("instance");
            var n = r.Labels.GetValueOrDefault("name");
            if (!string.IsNullOrEmpty(inst) && !string.IsNullOrEmpty(n) && seenPairs.Add((inst!, n!)))
                contPairs.Add((inst!, n!));
        }

        // A container name that exists on more than one host gets an
        // `instance+name` id (the `+` is URL-safe and cannot appear in a
        // container name or hostname) so its series never mix; unique names
        // keep a plain `name` id (stable across the two-host rollout).
        var nameCounts = new Dictionary<string, int>();
        foreach (var (_, n) in contPairs)
            nameCounts[n] = nameCounts.GetValueOrDefault(n) + 1;

        var sortedPairs = contPairs
            .OrderBy(p => p.name, StringComparer.Ordinal)
            .ThenBy(p => p.instance, StringComparer.Ordinal)
            .ToList();

        foreach (var (inst, n) in sortedPairs)
        {
            var id = nameCounts[n] > 1 ? $"{inst}+{n}" : n;
            var cpu = Val(contCpu, r => r.Labels.GetValueOrDefault("name") == n && r.Labels.GetValueOrDefault("instance") == inst);
            var ram = Val(contRam, r => r.Labels.GetValueOrDefault("name") == n && r.Labels.GetValueOrDefault("instance") == inst);
            // Show the host, and the compose project when available.
            var ramSample = contRam.FirstOrDefault(r => r.Labels.GetValueOrDefault("name") == n && r.Labels.GetValueOrDefault("instance") == inst);
            var project = ramSample?.Labels.GetValueOrDefault("container_label_com_docker_compose_project");
            var description = !string.IsNullOrEmpty(project) ? $"{inst} · compose: {project}" : inst;

            services.Add(new Service
            {
                Id = id,
                Name = n,
                Group = "containers",
                Description = description,
                Status = Status.Up,
                Uptime = 100.0,
                Updated = now,
                Metrics = new List<Metric>
                {
                    Metric("cpu", "CPU", "cores", cpu, "cores"),
                    Metric("ram", "RAM", "bytes", ram, "B"),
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

        var hostCpuVals = hostCpu.Where(r => r.Labels.ContainsKey("instance")).Select(r => r.Value).ToList();
        double? avgHostCpu = hostCpuVals.Count > 0 ? hostCpuVals.Average() : null;

        var systemMetrics = new List<Metric>
        {
            Metric("cpu", "Cluster CPU", "pct", avgHostCpu, "%"),
            Metric("cpuCores", "CPU cores", "cores", Val(clusterCpuCores, _ => true), "cores"),
            Metric("ram", "Cluster RAM", "gib", ToGiB(Val(clusterRam, _ => true)), "GiB"),
            Metric("gpuUtil", "GPU", "pct", gUtil, "%"),
        };
        systemMetrics.AddRange(hostActuals);

        // Only add the token metric when llamacpp is reporting (otherwise the
        // card would read "0" while the server is down). CollectorService turns
        // the raw session counter into the restart-safe cumulative total.
        var llamacppTokensVal = Val(llamacppTokens, _ => true);
        if (llamacppTokensVal.HasValue)
            systemMetrics.Add(Metric("llamacppTokens", "total tokens", "tokens", llamacppTokensVal, "tokens"));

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

    // ------------------------------------------------------------------
    // Backfill (seed charts from Prometheus on first run)
    // ------------------------------------------------------------------

    public IReadOnlyList<string> SeriesKeys
    {
        get
        {
            var keys = new List<string>();
            foreach (var h in DefaultHosts())
            {
                keys.Add($"{h}:cpu"); keys.Add($"{h}:ram"); keys.Add($"{h}:disk");
            }
            keys.Add("gpu:util"); keys.Add("gpu:vram"); keys.Add("gpu:temp"); keys.Add("gpu:power");
            keys.Add("k3s:etcdSnapshot"); keys.Add("k3s:certDays"); keys.Add("k3s:pods"); keys.Add("k3s:nodes");
            keys.Add("system:cpu"); keys.Add("system:gpuUtil");
            keys.Add("system:cpuCores"); keys.Add("system:ram");
            // Per-host actuals behind the "Cluster CPU/memory per host" charts,
            // which plot the <host>:cpu / <host>:ram percentages but show the
            // real cores / GiB in the hover tooltip.
            foreach (var h in DefaultHosts())
            {
                keys.Add($"system:ramByHost:{h}");
                keys.Add($"system:cpuByHost:{h}");
                keys.Add($"system:ramTotalByHost:{h}");
            }

            // Deployment replica history (has a `deployment` label, so it can be
            // range-queried directly). Restart history accumulates via ticks only.
            // cpu/ram are backfilled from the pod→workload join (see K8sDepCpu/Ram).
            try
            {
                foreach (var r in QueryAsync("kube_deployment_spec_replicas", CancellationToken.None).GetAwaiter().GetResult())
                {
                    var dep = r.Labels.GetValueOrDefault("deployment");
                    if (!string.IsNullOrEmpty(dep))
                    {
                        keys.Add($"{dep}:replicas");
                        keys.Add($"{dep}:cpu");
                        keys.Add($"{dep}:ram");
                    }
                }
            }
            catch
            {
                // Prometheus unreachable at backfill time — deployment charts
                // will simply accumulate from the first tick onward.
            }

            // Docker container history (cAdvisor series are keyed by the stable
            // (instance, name) pair, so they can be range-queried directly).
            try
            {
                foreach (var (id, _, _) in ContainerIds())
                {
                    keys.Add($"{id}:cpu");
                    keys.Add($"{id}:ram");
                }
            }
            catch
            {
                // cAdvisor/Prometheus unreachable at backfill time — container
                // charts will simply accumulate from the first tick onward.
            }

            // Per-disk history. The root disk percentage is already covered by
            // the "{h}:disk" keys above; add one series per non-root
            // mountpoint, plus the byte actuals ("diskUsed" / "diskTotal")
            // behind every disk's hover tooltip.
            try
            {
                foreach (var (host, mp) in HostDiskMounts())
                {
                    var b = mp == "/" ? "" : $":{mp}";
                    keys.Add($"{host}:diskUsed{b}");
                    keys.Add($"{host}:diskTotal{b}");
                    if (mp != "/") keys.Add($"{host}:disk{b}");
                }
            }
            catch
            {
                // Prometheus unreachable at backfill time — per-disk charts
                // will simply accumulate from the first tick onward.
            }
            return keys;
        }
    }

    // The prometheus collector's system aggregates (system:cpu, system:gpuUtil)
    // are already enumerated in SeriesKeys above, so there is nothing extra to
    // backfill via SystemSeries.
    public IReadOnlyList<string> SystemSeriesKeys => Array.Empty<string>();

    public IReadOnlyList<MetricPoint> Backfill(string series, DateTime since, DateTime until, TimeSpan step)
    {
        var (promql, transform) = ResolveSeries(series);
        if (promql is null) return Array.Empty<MetricPoint>();
        return QueryRange(promql, since, until, step)
            .Where(p => double.IsFinite(p.Value))
            .Select(p => new MetricPoint
            {
                Timestamp = p.Timestamp,
                Value = transform(p.Value),
            })
            .Where(p => double.IsFinite(p.Value))
            .ToList();
    }

    // Identical to Backfill — there is no separate system-series path for the
    // prometheus collector (SystemSeriesKeys is empty), so delegate.
    public IReadOnlyList<MetricPoint> SystemSeries(string key, DateTime since, DateTime until, TimeSpan step)
        => Backfill(key, since, until, step);

    // ------------------------------------------------------------------
    // Internals
    // ------------------------------------------------------------------

    private static string[] DefaultHosts() =>
        new[] { "ainz", "aura", "mare", "fith" };

    /// <summary>
    /// Display/id form of a host: the "ableytner-" prefix is split off (so the
    /// nodes read as ainz / aura / mare); hosts without it (fith) are unchanged.
    /// </summary>
    private static string HostDisplayName(string host) =>
        host.StartsWith("ableytner-", StringComparison.Ordinal) ? host["ableytner-".Length..] : host;

    /// <summary>Maps a persisted series key to its PromQL + value transform.</summary>
    private (string? Promql, Func<double, double> Transform) ResolveSeries(string series)
    {
        var idx = series.IndexOf(':');
        if (idx < 0) return (null, v => v);
        var id = series[..idx];
        var metric = series[(idx + 1)..];

        // system aggregates
        if (id == "system")
        {
            // Per-host actuals behind the per-host overlay charts (which plot
            // percentages): "ramByHost:<host>" (bytes) and "cpuByHost:<host>"
            // (cores used).
            if (metric.StartsWith("ramByHost:", StringComparison.Ordinal))
                return (HostRamUsed(metric["ramByHost:".Length..]), v => v);
            if (metric.StartsWith("cpuByHost:", StringComparison.Ordinal))
                return (HostCpuCores(metric["cpuByHost:".Length..]), v => v);
            if (metric.StartsWith("ramTotalByHost:", StringComparison.Ordinal))
                return (HostRamTotal(metric["ramTotalByHost:".Length..]), v => v);
            switch (metric)
            {
                case "cpu": return (HostCpuAll(), Clamp0100);
                case "cpuCores": return (ClusterCpuCores(), v => v);
                // Cluster RAM is stored in GiB to match the live tick (the
                // Overview metric is ToGiB(...), format "gib"); the backfill
                // must use the same unit or the series mixes GiB + bytes.
                case "ram": return (ClusterRam(), v => v / 1073741824.0);
                case "gpuUtil": return ("amd_gpu_gfx_activity", Clamp0100);
            }
        }

        // gpu
        if (id == "gpu")
        {
            switch (metric)
            {
                case "util": return ("amd_gpu_gfx_activity", Clamp0100);
                case "vram": return (GpuVramPct(), Clamp0100);
                case "temp": return ("amd_gpu_junction_temperature", v => v);
                case "power": return ("amd_gpu_average_package_power", v => v);
            }
        }

        // k3s
        if (id == "k3s")
        {
            switch (metric)
            {
                case "etcdSnapshot": return (EtcdSnapshot(), v => v);
                // min() across all cert subjects, matching the live tick
                // (certs.Min(...)): the raw metric has ~22 series (one per
                // certificate) and an unaggregated backfill would flatten them
                // into one line, keeping whichever series sorts last — so the
                // chart flopped between different certs' expiries.
                case "certDays": return ("min(k3s_certificate_expiration_seconds)", v => v / 86400.0);
                case "pods": return ("count(kube_pod_info)", v => v);
                // Ready nodes: matches the live tick (status=="true" && value==1),
                // counting the distinct node series in that state.
                case "nodes": return ("count(kube_node_status_condition{condition=\"Ready\", status=\"true\"} == 1)", v => v);
            }
        }

        // hosts
        if (DefaultHosts().Contains(id))
        {
            switch (metric)
            {
                case "cpu": return (HostCpu(id), Clamp0100);
                case "ram": return (HostRam(id), Clamp0100);
                case "disk": return (HostDisk(id), Clamp0100);
            }
            // Per-disk series: "disk:<mountpoint>".
            if (metric.StartsWith("disk:", StringComparison.Ordinal))
                return (HostDisk(id, metric["disk:".Length..]), Clamp0100);
            // Per-disk byte actuals behind the hover tooltips: "diskUsed" /
            // "diskTotal" (root) or "diskUsed:<mp>" / "diskTotal:<mp>".
            if (metric.StartsWith("diskUsed", StringComparison.Ordinal) || metric.StartsWith("diskTotal", StringComparison.Ordinal))
            {
                var isUsed = metric.StartsWith("diskUsed", StringComparison.Ordinal);
                var prefix = isUsed ? "diskUsed" : "diskTotal";
                var mp = metric.Length == prefix.Length ? "/" : metric[(prefix.Length + 1)..];
                return (isUsed ? HostDiskUsed(id, mp) : HostDiskTotal(id, mp), v => v);
            }
        }

        // kubernetes deployments: replicas / restarts / cpu / ram. The cpu and
        // ram metric names collide with docker containers, so we only route an
        // id here when it is a known deployment (see K8sDeploymentIds).
        if (metric is "replicas" or "restarts" or "cpu" or "ram")
        {
            var isDep = K8sDeploymentIds().Contains(id);
            if (isDep)
            {
                switch (metric)
                {
                    case "replicas": return ($"sum(kube_deployment_status_replicas_available{{deployment=\"{id}\"}})", v => v);
                    case "restarts": return ($"sum(kube_pod_container_status_restarts_total{{deployment=\"{id}\"}})", v => v);
                    case "cpu": return (K8sDepCpu(id), v => v);
                    case "ram": return (K8sDepRam(id), v => v);
                }
            }
        }

        // docker containers (cAdvisor): cpu cores / ram bytes. The id is either
        // a plain `name` (unique across hosts) or `instance+name` (colliding),
        // both mapped back to an unambiguous label selector. Reached only for
        // ids that are not hosts/gpu/k3s/system and not a known deployment.
        switch (metric)
        {
            case "cpu": return ($"sum by (instance, name) (rate(container_cpu_usage_seconds_total{{{ContSelector(id)}}}[5m]))", v => v);
            case "ram": return ($"container_memory_working_set_bytes{{{ContSelector(id)}}}", v => v);
        }

        return (null, v => v);
    }

    /// <summary>
    /// Cached set of deployment names (from <c>kube_deployment_spec_replicas</c>).
    /// Used to tell a kubernetes deployment's <c>cpu</c>/<c>ram</c> series apart
    /// from a docker container's, which share the same metric names.
    /// </summary>
    private HashSet<string>? _k8sDepIds;
    private HashSet<string> K8sDeploymentIds()
    {
        if (_k8sDepIds is not null) return _k8sDepIds;
        var set = new HashSet<string>();
        try
        {
            foreach (var r in QueryAsync("kube_deployment_spec_replicas", CancellationToken.None).GetAwaiter().GetResult())
            {
                var dep = r.Labels.GetValueOrDefault("deployment");
                if (!string.IsNullOrEmpty(dep)) set.Add(dep!);
            }
        }
        catch
        {
            // Prometheus unreachable — fall back to an empty set; docker
            // containers then resolve normally and deployment charts simply
            // accumulate from the next successful tick.
        }
        _k8sDepIds = set;
        return set;
    }

    /// <summary>Per-deployment CPU (cores): the pod→workload join filtered to this
    /// deployment's workloads and summed to a single series. The hash is {6,}
    /// hex, not {10}: this cluster has 8–9 char ReplicaSet hashes too.</summary>
    private static string K8sDepCpu(string dep) =>
        $"sum(({K8sCpuByWorkload()} and on(created_by_name) (kube_pod_info{{created_by_name=~\"{dep}-[0-9a-f]{{6,}}\"}})))";

    /// <summary>Per-deployment RAM (bytes): the pod→workload join filtered to this
    /// deployment's workloads and summed to a single series.</summary>
    private static string K8sDepRam(string dep) =>
        $"sum(({K8sRamByWorkload()} and on(created_by_name) (kube_pod_info{{created_by_name=~\"{dep}-[0-9a-f]{{6,}}\"}})))";

    /// <summary>
    /// Label selector that unambiguously matches one container across both
    /// cAdvisor jobs. A plain <c>name</c> id matches by name only; an
    /// <c>instance+name</c> id also pins the host.
    /// </summary>
    private static string ContSelector(string id)
    {
        var plus = id.IndexOf('+');
        if (plus < 0)
            return $"job=~\"cadvisor-docker(-fith)?\", name=\"{id}\"";
        var inst = id[..plus];
        var name = id[(plus + 1)..];
        return $"job=~\"cadvisor-docker(-fith)?\", instance=\"{inst}\", name=\"{name}\"";
    }

    /// <summary>
    /// Enumerates the (id, instance, name) of every Docker container across both
    /// hosts. The id is <c>name</c> when the name is unique across hosts,
    /// otherwise <c>instance+name</c> — matching the ids used by
    /// <see cref="CollectAsync"/>.
    /// </summary>
    private List<(string id, string instance, string name)> ContainerIds()
    {
        var pairs = new List<(string instance, string name)>();
        var seen = new HashSet<(string, string)>();
        var q = "count by (instance, name) (container_memory_working_set_bytes{job=~\"cadvisor-docker(-fith)?\", id=~\".system.slice.docker-.*\"})";
        foreach (var r in QueryAsync(q, CancellationToken.None).GetAwaiter().GetResult())
        {
            var inst = r.Labels.GetValueOrDefault("instance");
            var n = r.Labels.GetValueOrDefault("name");
            if (!string.IsNullOrEmpty(inst) && !string.IsNullOrEmpty(n) && seen.Add((inst!, n!)))
                pairs.Add((inst!, n!));
        }
        var counts = new Dictionary<string, int>();
        foreach (var (_, n) in pairs) counts[n] = counts.GetValueOrDefault(n) + 1;
        return pairs
            .Select(p => (id: counts[p.name] > 1 ? $"{p.instance}+{p.name}" : p.name, p.instance, p.name))
            .ToList();
    }

    /// <summary>
    /// Enumerates the (host, mountpoint) of every real disk on every default
    /// host, from the live node_filesystem data. Used to backfill the
    /// per-disk series ("disk:<mountpoint>").
    /// </summary>
    private List<(string host, string mp)> HostDiskMounts()
    {
        var pairs = new List<(string, string)>();
        var seen = new HashSet<(string, string)>();
        foreach (var r in QueryAsync($"node_filesystem_size_bytes{{{DiskFlt}}}", CancellationToken.None).GetAwaiter().GetResult())
        {
            var inst = r.Labels.GetValueOrDefault("instance");
            var mp = r.Labels.GetValueOrDefault("mountpoint");
            if (string.IsNullOrEmpty(inst) || string.IsNullOrEmpty(mp)) continue;
            var host = HostDisplayName(inst!);
            if (!DefaultHosts().Contains(host)) continue;
            if (seen.Add((host, mp!))) pairs.Add((host, mp!));
        }
        return pairs;
    }

    /// <summary>
    /// Label filter for real host disks: excludes virtual/ephemeral
    /// filesystems (tmpfs, container overlay, squashfs), k8s PV mounts
    /// (kubelet pod volumes), the tiny EFI boot partition and the ZFS pool
    /// root dataset (/tank), which holds no data of its own. Note PromQL
    /// regex matchers are fully anchored, so the kubelet exclusion needs a
    /// trailing "/.*" to match whole mountpoint values.
    /// </summary>
    private const string DiskFlt =
        "fstype!~\"tmpfs|overlay|squashfs\", mountpoint!~\"^/var/lib/kubelet/.*\", mountpoint!=\"/boot/efi\", mountpoint!=\"/tank\"";

    // The per-host backfill queries are keyed by the short host name (see
    // DefaultHosts), but node-exporter's instance label is the full hostname
    // ("ableytner-ainz"), so match the short name as an optional dash-separated
    // suffix ("ainz" matches "ainz" and "ableytner-ainz", but not "rainz").
    private static string HostInstance(string host) => $"(.+-)?{host}";

    private static string HostCpu(string host) =>
        $"100 - avg(rate(node_cpu_seconds_total{{mode=\"idle\",instance=~\"{HostInstance(host)}\"}}[5m])) by (instance) * 100";
    // Cluster-wide average CPU (%). Must be a SINGLE series: the live tick
    // writes the average of the per-host values, and an unaggregated
    // by (instance) query would flatten ~4 series into one backfill line,
    // keeping whichever instance sorts last.
    private static string HostCpuAll() =>
        "avg(100 - avg(rate(node_cpu_seconds_total{mode=\"idle\"}[5m])) by (instance) * 100)";
    private static string ClusterCpuCores() =>
        "sum(rate(node_cpu_seconds_total{job=~\"node-exporter.*\", mode!=\"idle\"}[5m]))";
    private static string ClusterRam() =>
        "sum(node_memory_MemTotal_bytes{job=~\"node-exporter.*\"}) - sum(node_memory_MemAvailable_bytes{job=~\"node-exporter.*\"})";
    private static string HostRam(string host) =>
        $"(1 - node_memory_MemAvailable_bytes{{instance=~\"{HostInstance(host)}\"}} / node_memory_MemTotal_bytes{{instance=~\"{HostInstance(host)}\"}}) * 100";
    private static string HostDisk(string host) =>
        $"(1 - node_filesystem_avail_bytes{{instance=~\"{HostInstance(host)}\",mountpoint=\"/\"}} / node_filesystem_size_bytes{{instance=~\"{HostInstance(host)}\",mountpoint=\"/\"}}) * 100";
    // Escapes a label value for embedding in a PromQL matcher.
    private static string MpEsc(string mp) => mp.Replace("\\", "\\\\").Replace("\"", "\\\"");
    // Per-disk usage for a specific mountpoint (the live tick reports every
    // real disk; "disk" above stays root-only for the historic series).
    private static string HostDisk(string host, string mountpoint)
    {
        var mp = MpEsc(mountpoint);
        return $"(1 - node_filesystem_avail_bytes{{instance=~\"{HostInstance(host)}\",mountpoint=\"{mp}\"}} / node_filesystem_size_bytes{{instance=~\"{HostInstance(host)}\",mountpoint=\"{mp}\"}}) * 100";
    }
    // Per-disk byte actuals for the hover tooltip (used / total).
    private static string HostDiskUsed(string host, string mountpoint)
    {
        var mp = MpEsc(mountpoint);
        return $"node_filesystem_size_bytes{{instance=~\"{HostInstance(host)}\",mountpoint=\"{mp}\"}} - node_filesystem_avail_bytes{{instance=~\"{HostInstance(host)}\",mountpoint=\"{mp}\"}}";
    }
    private static string HostDiskTotal(string host, string mountpoint)
    {
        var mp = MpEsc(mountpoint);
        return $"node_filesystem_size_bytes{{instance=~\"{HostInstance(host)}\",mountpoint=\"{mp}\"}}";
    }
    // Per-host RAM (bytes) for the "Cluster memory per host" overlay.
    private static string HostRamUsed(string host) =>
        $"node_memory_MemTotal_bytes{{instance=~\"{HostInstance(host)}\"}} - node_memory_MemAvailable_bytes{{instance=~\"{HostInstance(host)}\"}}";
    // Per-host total RAM (bytes) — the upper bound shown on the RAM chart's
    // hover tooltip ("used / total").
    private static string HostRamTotal(string host) =>
        $"node_memory_MemTotal_bytes{{instance=~\"{HostInstance(host)}\"}}";
    // Per-host CPU (cores used) for the "Cluster CPU per host" overlay's hover
    // detail: the summed non-idle rate is cores in use (e.g. 12.9 of 16).
    private static string HostCpuCores(string host) =>
        $"sum(rate(node_cpu_seconds_total{{mode!=\"idle\",instance=~\"{HostInstance(host)}\"}}[5m]))";
    private static string GpuVramPct() =>
        "amd_gpu_used_vram / amd_gpu_total_vram * 100";
    private static string EtcdSnapshot() =>
        "sum(increase(k3s_etcd_snapshot_reconcile_duration_seconds_sum[24h])) / sum(increase(k3s_etcd_snapshot_reconcile_duration_seconds_count[24h]))";

    private static double Clamp0100(double v) => Math.Clamp(v, 0, 100);

    /// <summary>Compact byte size for hover detail strings (e.g. "42.3 GB").</summary>
    private static string FmtBytes(double v)
    {
        if (!double.IsFinite(v)) return "–";
        string[] units = { "B", "KB", "MB", "GB", "TB", "PB" };
        int u = 0;
        double x = Math.Abs(v);
        while (x >= 1024 && u < units.Length - 1) { x /= 1024; u++; }
        // Use the standard "F0"/"F1" formats, not custom "0"/"0.1": this .NET
        // runtime mis-parses the custom fractional placeholder ("0.1" rendered
        // 125.565 as "1261"). "F1" is correct and culture-stable for our needs.
        return (u == 0 ? x.ToString("F0", CultureInfo.InvariantCulture) : x.ToString("F1", CultureInfo.InvariantCulture)) + " " + units[u];
    }

    /// <summary>Converts a byte count to GiB (2^30), preserving null.</summary>
    private static double? ToGiB(double? bytes) =>
        bytes is { } b && double.IsFinite(b) ? b / 1073741824.0 : null;

    /// <summary>Strips the trailing <c>-&lt;hash&gt;-&lt;suffix&gt;</c> of a pod name to recover the deployment.</summary>
    private static string? DeploymentFromPod(string pod)
    {
        // pod: <deployment>-<replicasetHash>-<podHash>
        var parts = pod.Split('-');
        if (parts.Length < 3) return null;
        // The replicaset hash is 10 hex chars; the pod hash is 5. Reconstruct everything before the last two segments.
        return string.Join('-', parts.Take(parts.Length - 2));
    }

    // Per-workload CPU/RAM from kubelet cAdvisor. The pod-slice cgroups carry
    // only instance + id, so we recover the pod uid from the id (underscores
    // -> dashes) and join to kube_pod_info on it. rate() must wrap the raw
    // counter *before* the join, because a range may only be applied to a
    // vector selector. The result is summed per workload.
    private static string K8sWorkloadUid(string metricExpr) =>
        "label_replace(label_replace(" + metricExpr + ","
        + " \"uid_raw\", \"$1\", \"id\", \".*pod([0-9a-f_]{36}).slice$\"),"
        + " \"uid\", \"$1-$2-$3-$4-$5\", \"uid_raw\", \"([0-9a-f]{8})_([0-9a-f]{4})_([0-9a-f]{4})_([0-9a-f]{4})_([0-9a-f]{12})\")";

    private static string K8sCpuByWorkload() =>
        "sum by (namespace, created_by_name, created_by_kind) ("
        + K8sWorkloadUid("rate(container_cpu_usage_seconds_total{job=\"kubelet-cadvisor\", id=~\".*pod[0-9a-f_]{36}.slice$\"}[5m])")
        + " * on(uid) group_left(namespace, created_by_name, created_by_kind) kube_pod_info)";

    private static string K8sRamByWorkload() =>
        "sum by (namespace, created_by_name, created_by_kind) ("
        + K8sWorkloadUid("container_memory_working_set_bytes{job=\"kubelet-cadvisor\", id=~\".*pod[0-9a-f_]{36}.slice$\"}")
        + " * on(uid) group_left(namespace, created_by_name, created_by_kind) kube_pod_info)";

    /// <summary>
    /// Strips a ReplicaSet name's trailing <c>-&lt;hex&gt;</c> hash to recover
    /// the deployment it belongs to. A ReplicaSet is named
    /// <c>&lt;deployment&gt;-&lt;hash&gt;</c>, so the deployment is everything
    /// before the last segment (when that segment looks like a hash). The hash
    /// is normally 10 hex chars, but this cluster also has 8–9 char hashes, so
    /// any all-hex tail of 6+ chars is treated as the hash.
    /// </summary>
    private static string DeploymentFromReplicaSet(string rs)
    {
        var parts = rs.Split('-');
        if (parts.Length < 2) return rs;
        var last = parts[^1];
        if (last.Length >= 6 && last.All(c => char.IsAsciiHexDigit(c)))
            return string.Join('-', parts.Take(parts.Length - 1));
        return rs;
    }

    /// <summary>
    /// Maps the per-workload join (grouped by namespace + created_by_name) to
    /// deployment keys. For a Deployment the created_by_name is a ReplicaSet,
    /// so its trailing <c>-&lt;10hex&gt;</c> hash is stripped; DaemonSet and
    /// StatefulSet names pass through unchanged. Values are re-summed per
    /// deployment (a deployment may momentarily span more than one ReplicaSet).
    /// </summary>
    private static Dictionary<(string ns, string dep), double> WorkloadToDep(IEnumerable<Sample> samples)
    {
        var map = new Dictionary<(string, string), double>();
        foreach (var r in samples)
        {
            var ns = r.Labels.GetValueOrDefault("namespace");
            var workload = r.Labels.GetValueOrDefault("created_by_name");
            var kind = r.Labels.GetValueOrDefault("created_by_kind");
            if (string.IsNullOrEmpty(ns) || string.IsNullOrEmpty(workload)) continue;
            var dep = kind == "ReplicaSet" ? DeploymentFromReplicaSet(workload) : workload;
            if (string.IsNullOrEmpty(dep)) continue;
            var key = (ns, dep);
            map[key] = map.GetValueOrDefault(key) + r.Value;
        }
        return map;
    }

    private static Metric Metric(string name, string label, string format, double? value, string? unit, double? value2 = null, string? detail = null, bool hidden = false) => new()
    {
        Name = name,
        Label = label,
        Format = format,
        // Coerce NaN/Inf (e.g. a PromQL division by zero) to 0 so the value is
        // always finite and safe to persist and render.
        Value = value is not null && double.IsFinite(value.Value) ? value.Value : 0,
        Value2 = value2 is not null && double.IsFinite(value2.Value) ? value2.Value : (double?)null,
        Unit = unit,
        Detail = detail,
        Hidden = hidden,
    };

    private static double? Val(IEnumerable<Sample> samples, Func<Sample, bool> match)
    {
        foreach (var s in samples)
        {
            if (match(s)) return s.Value;
        }
        return null;
    }

    // ---- Prometheus HTTP ----

    private async Task<List<Sample>> QueryAsync(string promql, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/api/v1/query");
        req.Content = new StringContent($"query={Uri.EscapeDataString(promql)}", Encoding.UTF8, "application/x-www-form-urlencoded");
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"prometheus query failed: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync(ct)}");
        }
        var body = await resp.Content.ReadAsStringAsync(ct);
        return ParseVector(body);
    }

    private List<Sample> QueryRange(string promql, DateTime since, DateTime until, TimeSpan step)
    {
        var stepSec = Math.Max(15, (int)step.TotalSeconds);
        var url = $"{_baseUrl}/api/v1/query_range"
            + $"?query={Uri.EscapeDataString(promql)}"
            + $"&start={since.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)}"
            + $"&end={until.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)}"
            + $"&step={stepSec}s";
        // Backfill runs on a background thread with no SynchronizationContext, so
        // blocking on the async client is safe here.
        var resp = _http.GetAsync(url).GetAwaiter().GetResult();
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"prometheus range query failed: {(int)resp.StatusCode}");
        }
        var body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        return ParseMatrix(body);
    }

    private static List<Sample> ParseVector(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.GetProperty("status").GetString() != "success")
        {
            throw new InvalidOperationException("prometheus returned an error status");
        }
        var result = root.GetProperty("data").GetProperty("result");
        var list = new List<Sample>();
        foreach (var el in result.EnumerateArray())
        {
            var labels = new Dictionary<string, string>();
            foreach (var p in el.GetProperty("metric").EnumerateObject())
            {
                if (p.Name != "__name__") labels[p.Name] = p.Value.GetString() ?? "";
            }
            var value = el.GetProperty("value");
            list.Add(new Sample
            {
                Labels = labels,
                Value = double.Parse(value[1].GetString() ?? "0", CultureInfo.InvariantCulture),
            });
        }
        return list;
    }

    private static List<Sample> ParseMatrix(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.GetProperty("status").GetString() != "success")
        {
            throw new InvalidOperationException("prometheus returned an error status");
        }
        var result = root.GetProperty("data").GetProperty("result");
        var list = new List<Sample>();
        foreach (var el in result.EnumerateArray())
        {
            var values = el.GetProperty("values");
            for (var i = 0; i < values.GetArrayLength(); i++)
            {
                var ts = values[i][0].GetDouble();
                var v = double.Parse(values[i][1].GetString() ?? "0", CultureInfo.InvariantCulture);
                list.Add(new Sample
                {
                    Timestamp = DateTimeOffset.FromUnixTimeSeconds((long)ts).UtcDateTime,
                    Value = v,
                });
            }
        }
        return list;
    }

    private sealed class Sample
    {
        public Dictionary<string, string> Labels { get; init; } = new();
        public DateTime Timestamp { get; init; }
        public double Value { get; init; }
    }
}
