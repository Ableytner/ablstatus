using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AblStatus.Core.Configuration;
using AblStatus.DataAccess;
using AblStatus.DataAccess.Models;
using Microsoft.Extensions.Logging;

namespace AblStatus.Core.Collectors;

/// <summary>
/// Reads homelab metrics from a Prometheus-compatible HTTP API and persists one
/// <see cref="TickData"/> per fetch (bucketed wide rows + events) to the
/// <see cref="Store"/>. It knows nothing about display shaping (labels, formats,
/// units, status, grouping) — that is the Reader's job. Events (restarts,
/// recreates, scales, host restarts, health down/recovered) are computed here by
/// comparing the current fetch against the previous stored state.
/// </summary>
public sealed class PrometheusCollector(
    HttpClient http,
    AblStatusOptions options,
    Store store,
    ActiveServices activeServices,
    SyncRegistry syncRegistry,
    ILogger<PrometheusCollector> logger) : ICollector
{
    private readonly HttpClient _http = http;
    private readonly AblStatusOptions _options = options;
    private readonly Store _store = store;
    private readonly ActiveServices _activeServices = activeServices;
    private readonly SyncRegistry _syncs = syncRegistry;
    private readonly ILogger<PrometheusCollector> _logger = logger;
    // Health-endpoint probe timeout: a slow endpoint gets up to this long to
    // answer before the tick counts the probe as failed (no heartbeat written).
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    // Dedicated probe client: uses ProbeTimeout so a hung endpoint can't stall the tick.
    private readonly HttpClient _probeHttp = new() { Timeout = ProbeTimeout };

    public string Name => "prometheus";

    // ------------------------------------------------------------------
    // Live collection: fetch raw → build rows + compute events → persist
    // ------------------------------------------------------------------

    public async Task CollectAsync(CancellationToken ct = default)
    {
        // Fire every instant query in parallel: each query is independent, so
        // the tick's Prometheus latency is the slowest query, not the sum.
        var hostsQ = QueryAsync("up{job=~\"node-exporter.*\"}", ct);
        var hostCpuQ = QueryAsync("100 - avg(rate(node_cpu_seconds_total{mode=\"idle\"}[5m])) by (instance) * 100", ct);
        var hostRamQ = QueryAsync("(1 - node_memory_MemAvailable_bytes / node_memory_MemTotal_bytes) * 100", ct);
        var hostDiskQ = QueryAsync($"(1 - node_filesystem_avail_bytes{{{DiskFlt}}} / node_filesystem_size_bytes{{{DiskFlt}}}) * 100", ct);
        // Current cores in use per host (the live value behind the CPU %);
        // the total core count is the upper bound.
        var hostCpuCoresQ = QueryAsync("sum(rate(node_cpu_seconds_total{mode!=\"idle\"}[5m])) by (instance)", ct);
        var hostCpuTotalQ = QueryAsync("count(node_cpu_seconds_total{mode=\"idle\"}) by (instance)", ct);
        var hostRamTotalQ = QueryAsync("node_memory_MemTotal_bytes", ct);
        var hostRamUsedQ = QueryAsync("node_memory_MemTotal_bytes - node_memory_MemAvailable_bytes", ct);
        var hostDiskTotalQ = QueryAsync($"node_filesystem_size_bytes{{{DiskFlt}}}", ct);
        var hostDiskUsedQ = QueryAsync($"node_filesystem_size_bytes{{{DiskFlt}}} - node_filesystem_avail_bytes{{{DiskFlt}}}", ct);
        // Boot time is internal-only (host-restart detection); not a chart series.
        var hostBootQ = QueryAsync("node_boot_time_seconds", ct);

        var depSpecQ = QueryAsync("kube_deployment_spec_replicas", ct);
        var depAvailQ = QueryAsync("kube_deployment_status_replicas_available", ct);
        var stsSpecQ = QueryAsync("kube_statefulset_replicas", ct);
        var stsAvailQ = QueryAsync("kube_statefulset_status_replicas_ready", ct);
        var depRestartsQ = QueryAsync("sum by (namespace, pod) (kube_pod_container_status_restarts_total)", ct);
        var podInfoQ = QueryAsync("kube_pod_info", ct);
        var k8sCpuQ = QueryAsync(K8sCpuByWorkload(), ct);
        var k8sRamQ = QueryAsync(K8sRamByWorkload(), ct);
        var k8sFsReadsQ = QueryAsync(K8sFsReadsByWorkload(), ct);
        var k8sFsWritesQ = QueryAsync(K8sFsWritesByWorkload(), ct);

        var gpuUtilQ = QueryAsync("amd_gpu_gfx_activity", ct);
        var gpuVramUsedQ = QueryAsync("amd_gpu_used_vram", ct);
        var gpuVramTotalQ = QueryAsync("amd_gpu_total_vram", ct);
        var gpuTempQ = QueryAsync("amd_gpu_junction_temperature", ct);
        var gpuPowerQ = QueryAsync("amd_gpu_average_package_power", ct);

        var etcdQ = QueryAsync("sum(increase(k3s_etcd_snapshot_reconcile_duration_seconds_sum[24h])) / sum(increase(k3s_etcd_snapshot_reconcile_duration_seconds_count[24h]))", ct);
        var certsQ = QueryAsync("k3s_certificate_expiration_seconds", ct);
        var nodesQ = QueryAsync("kube_node_status_condition{condition=\"Ready\"}", ct);

        var livePodsQ = QueryAsync("count(kube_pod_info)", ct);

        var llamacppTokensQ = QueryAsync("sum(llamacpp:tokens_predicted_total)", ct);

        var contCpuQ = QueryAsync("sum by (instance, name) (rate(container_cpu_usage_seconds_total{job=~\"cadvisor-docker(-fith)?\", id=~\".system.slice.docker-.*\"}[5m]))", ct);
        var contRamQ = QueryAsync("container_memory_working_set_bytes{job=~\"cadvisor-docker(-fith)?\", id=~\".system.slice.docker-.*\"}", ct);
        // Per-container rootfs/writable-layer disk I/O throughput (bytes/sec). The
        // 5m rate window is the shortest that stays stable at the homelab's 30s
        // cAdvisor scrape interval (a 30s window only spans 1-2 samples).
        var contFsReadsQ = QueryAsync("sum by (instance, name) (rate(container_fs_reads_bytes_total{job=~\"cadvisor-docker(-fith)?\", id=~\".system.slice.docker-.*\"}[5m]))", ct);
        var contFsWritesQ = QueryAsync("sum by (instance, name) (rate(container_fs_writes_bytes_total{job=~\"cadvisor-docker(-fith)?\", id=~\".system.slice.docker-.*\"}[5m]))", ct);
        // Start-time gauge: jumps whenever a container restarts. cAdvisor exposes no
        // restart counter for docker, so recreates are detected as start-time changes
        // between ticks (the durable baseline lives in the previous row's fetched_at).
        var contStartQ = QueryAsync("container_start_time_seconds{job=~\"cadvisor-docker(-fith)?\", id=~\".system.slice.docker-.*\"}", ct);

        // Healthcheck discovery: a container/pod is probed when it carries either
        // `healthcheck.ablstatus.url` (base URL, suffix appended) or
        // `healthcheck.ablstatus.fullurl` (complete URL, probed as-is), and is
        // discovered (not probed) for status mirroring when it carries
        // `healthcheck.ablstatus.syncwith` (the referenced service's name).
        // Docker: cAdvisor surfaces container labels as `container_label_*`
        // (dots → underscores). Kubernetes: kube-state-metrics exports pod
        // annotations as `kube_pod_annotations` (opt-in via
        // --metric-annotations-allowlist); each allowed annotation is a label
        // `annotation_<key>` (dots → underscores), value 1.
        var contHealthQ = QueryAsync(HealthDiscoveryQuery("job=~\"cadvisor-docker(-fith)?\"", "id=~\".system.slice.docker-.*\""), ct);
        var podHealthQ = QueryAsync(
            "kube_pod_annotations{annotation_healthcheck_ablstatus_url!=\"\"}" +
            " or kube_pod_annotations{annotation_healthcheck_ablstatus_fullurl!=\"\"}" +
            " or kube_pod_annotations{annotation_healthcheck_ablstatus_syncwith!=\"\"}", ct);

        await Task.WhenAll(
            hostsQ, hostCpuQ, hostRamQ, hostDiskQ, hostCpuCoresQ, hostCpuTotalQ, hostRamTotalQ, hostRamUsedQ, hostDiskTotalQ, hostDiskUsedQ, hostBootQ,
            depSpecQ, depAvailQ, stsSpecQ, stsAvailQ, depRestartsQ, podInfoQ, k8sCpuQ, k8sRamQ, k8sFsReadsQ, k8sFsWritesQ,
            gpuUtilQ, gpuVramUsedQ, gpuVramTotalQ, gpuTempQ, gpuPowerQ,
            etcdQ, certsQ, nodesQ,
            livePodsQ,
            llamacppTokensQ,
            contCpuQ, contRamQ, contStartQ, contFsReadsQ, contFsWritesQ,
            contHealthQ, podHealthQ);

        // All tasks are complete here, so these awaits return synchronously.
        var hosts = await hostsQ;
        var hostCpu = await hostCpuQ;
        var hostRam = await hostRamQ;
        var hostDisk = await hostDiskQ;
        var hostCpuCores = await hostCpuCoresQ;
        var hostCpuTotal = await hostCpuTotalQ;
        var hostRamTotal = await hostRamTotalQ;
        var hostRamUsed = await hostRamUsedQ;
        var hostDiskTotal = await hostDiskTotalQ;
        var hostDiskUsed = await hostDiskUsedQ;
        var hostBoot = await hostBootQ;
        var depSpec = await depSpecQ;
        var depAvail = await depAvailQ;
        var stsSpec = await stsSpecQ;
        var stsAvail = await stsAvailQ;
        var depRestarts = await depRestartsQ;
        var podInfo = await podInfoQ;
        var k8sCpu = await k8sCpuQ;
        var k8sRam = await k8sRamQ;
        var k8sFsReads = await k8sFsReadsQ;
        var k8sFsWrites = await k8sFsWritesQ;
        var gpuUtil = await gpuUtilQ;
        var gpuVramUsed = await gpuVramUsedQ;
        var gpuVramTotal = await gpuVramTotalQ;
        var gpuTemp = await gpuTempQ;
        var gpuPower = await gpuPowerQ;
        var etcd = await etcdQ;
        var certs = await certsQ;
        var nodes = await nodesQ;
        var livePods = await livePodsQ;
        var llamacppTokens = await llamacppTokensQ;
        var contCpu = await contCpuQ;
        var contRam = await contRamQ;
        var contStart = await contStartQ;
        var contFsReads = await contFsReadsQ;
        var contFsWrites = await contFsWritesQ;
        var contHealth = await contHealthQ;
        var podHealth = await podHealthQ;

        var now = DateTime.UtcNow;
        // Rows are stored per tick (fetched_at = the tick time); ReadSeries
        // buckets them into 5-minute windows at read time.

        // Previous stored state, for event computation (restarts, scales,
        // recreates, host restarts). A zero window returns the latest row per
        // name and no events.
        var prev = _store.ReadLatest(TimeSpan.Zero);

        var data = new TickData();

        // ---- hosts + aggregate disk + host-restart events ----
        var hostNames = hosts
            .Where(r => r.Value == 1)
            .Select(r => r.Labels.GetValueOrDefault("instance"))
            .Where(h => !string.IsNullOrEmpty(h))
            .Select(h => h!)
            .Distinct()
            .OrderBy(h => h, StringComparer.Ordinal)
            .ToList();

        foreach (var host in hostNames)
        {
            var id = HostDisplayName(host);
            var cpu = Val(hostCpu, r => r.Labels.GetValueOrDefault("instance") == host);
            var cpuCores = Val(hostCpuCores, r => r.Labels.GetValueOrDefault("instance") == host);
            var cpuTotal = Val(hostCpuTotal, r => r.Labels.GetValueOrDefault("instance") == host);
            var ramTotal = Val(hostRamTotal, r => r.Labels.GetValueOrDefault("instance") == host);
            var ramUsed = Val(hostRamUsed, r => r.Labels.GetValueOrDefault("instance") == host);
            var boot = Val(hostBoot, r => r.Labels.GetValueOrDefault("instance") == host);

            data.Hosts.Add(new HostRow
            {
                Host = id,
                FetchedAt = now,
                CpuUtilization = cpu,
                CpuCores = cpuCores,
                CpuTotalCores = cpuTotal,
                RamTotalBytes = ramTotal,
                RamUsedBytes = ramUsed,
            });

            // Host-restart detection: the boot time falls after the previous row's
            // fetched_at (the machine came up since we last saw it) — the same rule
            // as docker recreates. Boot time is read live from Prometheus and is
            // never persisted.
            if (boot is { } b && prev.Hosts.TryGetValue(id, out var pHost)
                && pHost.FetchedAt > DateTime.MinValue && b > ToEpochSeconds(pHost.FetchedAt))
            {
                data.Events.Add(new EventRow { Kind = "host", Entity = id, OccurredAt = now, Type = "host-restart", Counter = 1 });
            }
        }

        // ---- disks (one row per hostname:mountpath) ----
        var diskSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var host in hostNames)
        {
            var id = HostDisplayName(host);
            var mountpoints = hostDisk
                .Where(r => r.Labels.GetValueOrDefault("instance") == host)
                .Select(r => r.Labels.GetValueOrDefault("mountpoint"))
                .Where(mp => !string.IsNullOrEmpty(mp))
                .Distinct()
                .OrderBy(mp => mp == "/" ? 0 : 1)
                .ThenBy(mp => mp!, StringComparer.Ordinal)
                .ToList();

            foreach (var mp in mountpoints)
            {
                var key = $"{id}:{mp}";
                if (!diskSeen.Add(key)) continue;
                var dTotal = Val(hostDiskTotal, r => r.Labels.GetValueOrDefault("instance") == host && r.Labels.GetValueOrDefault("mountpoint") == mp);
                var dUsed = Val(hostDiskUsed, r => r.Labels.GetValueOrDefault("instance") == host && r.Labels.GetValueOrDefault("mountpoint") == mp);
                data.Disks.Add(new DiskRow
                {
                    Host = id,
                    Mount = mp!,
                    FetchedAt = now,
                    TotalBytes = dTotal,
                    UsedBytes = dUsed,
                });
            }
        }

        // ---- kubernetes workloads (deployments + statefulsets) ----
        // Pod → workload join from kube_pod_info: attributes restarts to the
        // owning deployment/statefulset by workload kind.
        var podWorkload = new Dictionary<string, (string ns, string name, string kind)>();
        foreach (var r in podInfo)
        {
            var pod = r.Labels.GetValueOrDefault("pod");
            var ns = r.Labels.GetValueOrDefault("namespace");
            var name = r.Labels.GetValueOrDefault("created_by_name");
            var kind = r.Labels.GetValueOrDefault("created_by_kind");
            if (string.IsNullOrEmpty(pod) || string.IsNullOrEmpty(ns) || string.IsNullOrEmpty(name) || string.IsNullOrEmpty(kind)) continue;
            podWorkload[pod!] = (ns!, name!, kind!);
        }

        var podsByDep = new Dictionary<(string ns, string dep), double>();
        foreach (var r in depRestarts)
        {
            var pod = r.Labels.GetValueOrDefault("pod");
            var ns = r.Labels.GetValueOrDefault("namespace");
            if (string.IsNullOrEmpty(pod) || string.IsNullOrEmpty(ns)) continue;
            string? dep = null;
            if (podWorkload.TryGetValue(pod!, out var w))
            {
                dep = w.kind switch
                {
                    "ReplicaSet" => DeploymentFromReplicaSet(w.name),
                    "StatefulSet" => w.name,
                    _ => null,
                };
            }
            else
            {
                dep = DeploymentFromPod(pod!); // fallback: pod-name heuristic
            }
            if (dep is null) continue;
            var key = (ns, dep);
            podsByDep[key] = podsByDep.GetValueOrDefault(key) + r.Value;
        }

        var k8sCpuByDep = WorkloadToDep(k8sCpu);
        var k8sRamByDep = WorkloadToDep(k8sRam);
        var k8sFsReadsByDep = WorkloadToDep(k8sFsReads);
        var k8sFsWritesByDep = WorkloadToDep(k8sFsWrites);

        var workloadKeys = new List<(string ns, string name, string kind)>();
        var seenWorkloads = new HashSet<(string, string)>();
        foreach (var r in depSpec)
        {
            var ns = r.Labels.GetValueOrDefault("namespace");
            var name = r.Labels.GetValueOrDefault("deployment");
            if (string.IsNullOrEmpty(ns) || string.IsNullOrEmpty(name)) continue;
            if (seenWorkloads.Add((ns!, name!)))
                workloadKeys.Add((ns!, name!, "Deployment"));
        }
        foreach (var r in stsSpec)
        {
            var ns = r.Labels.GetValueOrDefault("namespace");
            var name = r.Labels.GetValueOrDefault("statefulset");
            if (string.IsNullOrEmpty(ns) || string.IsNullOrEmpty(name)) continue;
            if (seenWorkloads.Add((ns!, name!)))
                workloadKeys.Add((ns!, name!, "StatefulSet"));
        }
        workloadKeys.Sort((a, b) =>
            a.ns != b.ns ? StringComparer.Ordinal.Compare(a.ns, b.ns)
            : StringComparer.Ordinal.Compare(a.name, b.name));

        foreach (var (ns, name, kind) in workloadKeys)
        {
            var key = $"{ns}:{name}";
            var spec = kind == "Deployment"
                ? depSpec.FirstOrDefault(r => r.Labels.GetValueOrDefault("namespace") == ns && r.Labels.GetValueOrDefault("deployment") == name)?.Value ?? 0
                : stsSpec.FirstOrDefault(r => r.Labels.GetValueOrDefault("namespace") == ns && r.Labels.GetValueOrDefault("statefulset") == name)?.Value ?? 0;
            var avail = kind == "Deployment"
                ? depAvail.FirstOrDefault(r => r.Labels.GetValueOrDefault("namespace") == ns && r.Labels.GetValueOrDefault("deployment") == name)?.Value ?? 0
                : stsAvail.FirstOrDefault(r => r.Labels.GetValueOrDefault("namespace") == ns && r.Labels.GetValueOrDefault("statefulset") == name)?.Value ?? 0;
            var restarts = podsByDep.GetValueOrDefault((ns, name));
            var cpu = k8sCpuByDep.GetValueOrDefault((ns, name));
            var ram = k8sRamByDep.GetValueOrDefault((ns, name));
            var fsReads = k8sFsReadsByDep.GetValueOrDefault((ns, name));
            var fsWrites = k8sFsWritesByDep.GetValueOrDefault((ns, name));

            data.K8sServices.Add(new K8sServiceRow
            {
                Namespace = ns,
                Workload = name,
                FetchedAt = now,
                ReplicasDesired = (int)spec,
                ReplicasReady = (int)avail,
                CpuUtilization = cpu,
                RamUtilization = ram,
                FsReadBytes = fsReads,
                FsWriteBytes = fsWrites,
            });

            prev.K8sServices.TryGetValue(key, out var pK8s);

            // k8s pod restart: the Prometheus cumulative (restarts) has grown past
            // the running SUM of restart events (the durable baseline). One event
            // with counter = the delta, so SUM(counter) over restart events equals
            // the true cumulative restarts_total.
            var prevRestarts = _store.ReadRestartCounter(name);
            if (restarts > prevRestarts)
            {
                data.Events.Add(new EventRow { Kind = "k8s", Entity = name, OccurredAt = now, Type = "restart", Counter = (int)(restarts - prevRestarts) });
            }

            // k8s scale (bidirectional): current spec differs from the baseline
            // (last scale event's counter, or the first-seen spec).
            var baseline = _store.ReadLastScaleCounter(name);
            if (baseline is null)
            {
                baseline = pK8s?.ReplicasDesired;
            }
            if (baseline is { } b && (int)spec != b)
            {
                data.Events.Add(new EventRow { Kind = "k8s", Entity = name, OccurredAt = now, Type = "scale", Counter = (int)spec });
            }
        }

        // ---- gpu (one row per hostname:gpu name) ----
        // The AMD exporter exposes one GPU; key it by the instance (hostname).
        var gUtil = gpuUtil.FirstOrDefault()?.Value;
        var gUsed = gpuVramUsed.FirstOrDefault()?.Value;
        var gTotal = gpuVramTotal.FirstOrDefault()?.Value;
        var gTemp = gpuTemp.FirstOrDefault()?.Value;
        var gPower = gpuPower.FirstOrDefault()?.Value;
        if (gUtil.HasValue || gUsed.HasValue || gTotal.HasValue || gTemp.HasValue || gPower.HasValue)
        {
            var gpuInst = gpuUtil.FirstOrDefault()?.Labels.GetValueOrDefault("instance")
                ?? gpuVramUsed.FirstOrDefault()?.Labels.GetValueOrDefault("instance")
                ?? gpuVramTotal.FirstOrDefault()?.Labels.GetValueOrDefault("instance")
                ?? gpuTemp.FirstOrDefault()?.Labels.GetValueOrDefault("instance")
                ?? gpuPower.FirstOrDefault()?.Labels.GetValueOrDefault("instance")
                ?? "unknown";
            data.Gpus.Add(new GpuRow
            {
                Host = HostDisplayName(gpuInst),
                Gpu = "gpu",
                FetchedAt = now,
                Utilization = gUtil,
                VramTotalBytes = gTotal,
                VramUsedBytes = gUsed,
                Temperature = gTemp,
                PowerWatts = gPower,
            });
        }

        // ---- k3s (one row per fetch, not keyed) ----
        var etcdV = Val(etcd, _ => true);
        double? certDays = certs.Count > 0 ? certs.Min(r => r.Value) / 86400.0 : null;
        var nodesReady = nodes.Where(r => r.Labels.GetValueOrDefault("status") == "true" && r.Value == 1)
            .Select(r => r.Labels.GetValueOrDefault("node"))
            .Where(n => !string.IsNullOrEmpty(n)).Distinct().Count();
        var nodesTotal = nodes.Where(r => r.Labels.ContainsKey("node"))
            .Select(r => r.Labels.GetValueOrDefault("node")).Distinct().Count();
        var livePodsVal = Val(livePods, _ => true);

        if (nodes.Count > 0)
        {
            data.K3s = new K3sRow
            {
                FetchedAt = now,
                NodeCount = nodesTotal,
                ReadyNodeCount = nodesReady,
                PodCount = livePodsVal is { } lp ? (int)lp : null,
                EtcdSnapshotSeconds = etcdV,
                CertDays = certDays,
            };

            // k3s node-scale: the node count changed since the previous tick.
            // Stored for future use only — the reader applies no grace/status
            // change from it.
            if (prev.K3s?.NodeCount is { } pNodes && pNodes != nodesTotal)
            {
                data.Events.Add(new EventRow { Kind = "k3s", Entity = "k3s", OccurredAt = now, Type = "scale", Counter = nodesTotal });
            }
        }

        // ---- docker containers (one row per hostname:service name) ----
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
        // Union in the start-time series too, so a container that just restarted
        // still gets a row (its cpu/ram rate may not have a sample this tick yet).
        foreach (var r in contStart)
        {
            var inst = r.Labels.GetValueOrDefault("instance");
            var n = r.Labels.GetValueOrDefault("name");
            if (!string.IsNullOrEmpty(inst) && !string.IsNullOrEmpty(n) && seenPairs.Add((inst!, n!)))
                contPairs.Add((inst!, n!));
        }

        var sortedPairs = contPairs
            .OrderBy(p => p.name, StringComparer.Ordinal)
            .ThenBy(p => p.instance, StringComparer.Ordinal)
            .ToList();

        foreach (var (inst, n) in sortedPairs)
        {
            // Key uses the RAW cAdvisor instance, not the display name — the
            // resolver's DockerKey builds "instance:name" from the id.
            var key = $"{inst}:{n}";
            var cpu = Val(contCpu, r => r.Labels.GetValueOrDefault("name") == n && r.Labels.GetValueOrDefault("instance") == inst);
            var ram = Val(contRam, r => r.Labels.GetValueOrDefault("name") == n && r.Labels.GetValueOrDefault("instance") == inst);
            var startTime = Val(contStart, r => r.Labels.GetValueOrDefault("name") == n && r.Labels.GetValueOrDefault("instance") == inst);
            var fsReads = Val(contFsReads, r => r.Labels.GetValueOrDefault("name") == n && r.Labels.GetValueOrDefault("instance") == inst);
            var fsWrites = Val(contFsWrites, r => r.Labels.GetValueOrDefault("name") == n && r.Labels.GetValueOrDefault("instance") == inst);

            data.DockerServices.Add(new DockerServiceRow
            {
                Host = inst,
                Container = n,
                FetchedAt = now,
                CpuUtilization = cpu,
                RamUtilization = ram,
                FsReadBytes = fsReads,
                FsWriteBytes = fsWrites,
            });

            // docker recreate: the container start time falls between the previous
            // row's fetched_at and now (the container came up since we last saw it).
            if (startTime is { } st && prev.DockerServices.TryGetValue(key, out var pDocker)
                && pDocker.FetchedAt > DateTime.MinValue && st > ToEpochSeconds(pDocker.FetchedAt))
            {
                data.Events.Add(new EventRow { Kind = "docker", Entity = n, Host = inst, OccurredAt = now, Type = "recreate", Counter = 1 });
            }
        }

        // ---- tokens (restart-safe cumulative total, key = supplier name) ----
        // The Prometheus value is a counter that resets to ~0 when the supplier
        // process restarts. We accumulate it into a lifetime total by adding the
        // per-tick delta; on a detected reset (reported dropped below the previous
        // reported value) we add the new counter value in full instead. The name
        // column is the supplier's container name ("llama-server"); the schema
        // supports a future second supplier as another row.
        const string TokenName = "llama-server";
        var tokenVal = Val(llamacppTokens, _ => true);
        if (tokenVal.HasValue)
        {
            var prevRow = prev.Tokens.TryGetValue(TokenName, out var pTok) ? pTok : null;
            var reported = tokenVal.Value;
            double totalNow;
            if (prevRow is null || prevRow.TotalTokens is null)
            {
                totalNow = reported;
            }
            else
            {
                var prevReported = prevRow.ReportedTokens ?? 0;
                var delta = reported >= prevReported ? reported - prevReported : reported; // reset → add full value
                totalNow = prevRow.TotalTokens.Value + delta;
            }
            data.Tokens.Add(new TokenRow
            {
                Name = TokenName,
                FetchedAt = now,
                TotalTokens = totalNow,
                ReportedTokens = reported,
            });
        }

        // ---- health probes (success heartbeats only) ----
        // Probe each labelled container/pod (ProbeTimeout) and persist a heartbeat
        // row per success. "Success" is whatever the target's expectedstatus allows
        // (default 2xx). The Reader decides "down" from a stale/absent heartbeat —
        // nothing is written on failure, but the collector records 'down' and
        // 'recovered' events from the probe results (below).
        var probes = new List<ProbeTarget>();
        // syncwith relationships (health identity → referenced service name),
        // published in-memory after the tick — never persisted.
        var syncs = new Dictionary<string, string>(StringComparer.Ordinal);

        // docker: one probe per labelled container. A sidecar (mtls-sidecar-<name>)
        // fronts <name> and serves both health endpoints, so it yields two
        // heartbeats: one for the sidecar itself and one for the backend it
        // fronts (entity = the name without the sidecar prefix). The fullurl label
        // bypasses this: a sidecar carrying fullurl is probed once, as a normal
        // service (no backend entity).
        const string SidecarPrefix = "mtls-sidecar-";
        foreach (var r in contHealth)
        {
            var inst = r.Labels.GetValueOrDefault("instance");
            var name = r.Labels.GetValueOrDefault("name");
            var url = r.Labels.GetValueOrDefault("container_label_healthcheck_ablstatus_url");
            var fullurl = r.Labels.GetValueOrDefault("container_label_healthcheck_ablstatus_fullurl");
            if (string.IsNullOrEmpty(inst) || string.IsNullOrEmpty(name)) continue;

            // syncwith is mutually exclusive with url/fullurl: when both are
            // present the direct probe wins and the sync relationship is dropped.
            var syncwith = r.Labels.GetValueOrDefault("container_label_healthcheck_ablstatus_syncwith");
            if (!string.IsNullOrEmpty(syncwith))
            {
                if (!string.IsNullOrEmpty(url) || !string.IsNullOrEmpty(fullurl))
                    _logger.LogWarning("healthcheck: container '{Name}' sets both healthcheck.ablstatus.syncwith and healthcheck.ablstatus.url/fullurl; ignoring syncwith", name);
                else
                    syncs[Store.HealthKey(name!, "docker", inst!)] = syncwith!;
            }

            var expectedStatus = ParseExpectedStatus(r.Labels.GetValueOrDefault("container_label_healthcheck_ablstatus_expectedstatus"), name!, _logger);

            if (!string.IsNullOrEmpty(fullurl))
            {
                if (!string.IsNullOrEmpty(url))
                    _logger.LogWarning("healthcheck: container '{Name}' sets both healthcheck.ablstatus.url and healthcheck.ablstatus.fullurl; undefined behavior, probing fullurl only", name);
                if (!TryValidateFullUrl(fullurl!, name!, _logger)) continue;
                probes.Add(new ProbeTarget { Entity = name!, Kind = "docker", Host = inst!, Url = fullurl!, ExpectedStatus = expectedStatus });
                continue;
            }

            if (string.IsNullOrEmpty(url)) continue;

            if (name!.StartsWith(SidecarPrefix, StringComparison.Ordinal))
            {
                probes.Add(new ProbeTarget { Entity = name!, Kind = "docker", Host = inst!, Url = HealthUrl(url!, "/ablstatus-health/sidecar"), ExpectedStatus = expectedStatus });
                probes.Add(new ProbeTarget { Entity = name![SidecarPrefix.Length..], Kind = "docker", Host = inst!, Url = HealthUrl(url!, "/ablstatus-health/backend"), ExpectedStatus = expectedStatus });
            }
            else
            {
                probes.Add(new ProbeTarget { Entity = name!, Kind = "docker", Host = inst!, Url = HealthUrl(url!, "/ablstatus-health/backend"), ExpectedStatus = expectedStatus });
            }
        }

        // k8s: walk every pod carrying a healthcheck annotation (one per pod). All
        // pods of a workload share the same identity (entity = workload, host =
        // ''), so the workload is "up" when at least one replica answered. Join
        // pod → workload via kube_pod_info. The fullurl annotation is probed as-is
        // (no suffix); bare pods without a workload owner are skipped, and a pod
        // carrying only `syncwith` contributes a sync relationship (no probe).
        var k8sProbeSeen = new HashSet<(string, string)>();
        foreach (var r in podHealth)
        {
            var ns = r.Labels.GetValueOrDefault("namespace");
            var pod = r.Labels.GetValueOrDefault("pod");
            if (string.IsNullOrEmpty(ns) || string.IsNullOrEmpty(pod)) continue;
            if (!k8sProbeSeen.Add((ns!, pod!))) continue; // one probe per pod

            string? workload = null;
            if (podWorkload.TryGetValue(pod!, out var w))
            {
                workload = w.kind switch
                {
                    "ReplicaSet" => DeploymentFromReplicaSet(w.name),
                    "StatefulSet" => w.name,
                    _ => null,
                };
            }
            if (workload is null) continue;

            var url = r.Labels.GetValueOrDefault("annotation_healthcheck_ablstatus_url");
            var fullurl = r.Labels.GetValueOrDefault("annotation_healthcheck_ablstatus_fullurl");

            // syncwith is mutually exclusive with url/fullurl: when both are
            // present the direct probe wins and the sync relationship is dropped.
            // A pod carrying only syncwith still contributes a relationship (the
            // probe logic below simply skips it).
            var syncwith = r.Labels.GetValueOrDefault("annotation_healthcheck_ablstatus_syncwith");
            if (!string.IsNullOrEmpty(syncwith))
            {
                if (!string.IsNullOrEmpty(url) || !string.IsNullOrEmpty(fullurl))
                    _logger.LogWarning("healthcheck: pod '{Pod}' sets both healthcheck.ablstatus.syncwith and healthcheck.ablstatus.url/fullurl; ignoring syncwith", pod);
                else
                    syncs[Store.HealthKey(workload, "k8s", "")] = syncwith!;
            }

            var expectedStatus = ParseExpectedStatus(r.Labels.GetValueOrDefault("annotation_healthcheck_ablstatus_expectedstatus"), pod!, _logger);

            string probeUrl;
            if (!string.IsNullOrEmpty(fullurl))
            {
                if (!string.IsNullOrEmpty(url))
                    _logger.LogWarning("healthcheck: pod '{Pod}' sets both healthcheck.ablstatus.url and healthcheck.ablstatus.fullurl; undefined behavior, probing fullurl only", pod);
                if (!TryValidateFullUrl(fullurl!, pod!, _logger)) continue;
                probeUrl = fullurl!;
            }
            else if (!string.IsNullOrEmpty(url))
            {
                probeUrl = HealthUrl(url!, "/ablstatus-health/backend");
            }
            else
            {
                continue; // neither annotation set
            }

            probes.Add(new ProbeTarget { Entity = workload, Kind = "k8s", Host = "", Url = probeUrl, ExpectedStatus = expectedStatus });
        }

        if (probes.Count > 0)
        {
            // Each probe returns its own row (or null); aggregated after WhenAll so
            // the shared list is never mutated from concurrent continuations.
            var probeTasks = probes.Select(async p =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(ProbeTimeout);
                    var sw = Stopwatch.StartNew();
                    using var resp = await _probeHttp.GetAsync(p.Url, cts.Token);
                    sw.Stop();
                    if (IsExpectedStatus((int)resp.StatusCode, p.ExpectedStatus)) // expected status = up
                    {
                        return new HealthRow { Entity = p.Entity, Kind = p.Kind, Host = p.Host, FetchedAt = now, LatencyMs = sw.Elapsed.TotalMilliseconds };
                    }
                }
                catch (Exception)
                {
                    // Timeout / connection error / unexpected status → down (no row written).
                }
                return null;
            }).ToList();
            var results = await Task.WhenAll(probeTasks);
            data.Health.AddRange(results.Where(r => r is not null).Select(r => r!));

            // Health events per identity: a workload is "up" when any of its
            // probes answered (k8s probes run per pod). 'down' fires when every
            // probe failed and the last heartbeat is stale enough that the
            // Reader would mark the service Down (no success within the last
            // two fetches) — and only once per downtime (no 'down' event since
            // that heartbeat). 'recovered' fires when a probe succeeds after a
            // recorded 'down'.
            var staleCutoff = now - 2 * _options.IntervalDuration;
            foreach (var group in probes
                .Select((p, i) => (Probe: p, Ok: results[i] is not null))
                .GroupBy(x => Store.HealthKey(x.Probe.Entity, x.Probe.Kind, x.Probe.Host)))
            {
                var target = group.First().Probe;
                var key = Store.HealthKey(target.Entity, target.Kind, target.Host);
                prev.Health.TryGetValue(key, out var prevHeart);
                var lastDown = _store.ReadLastEventTime(target.Entity, target.Kind, target.Host, "down");

                if (group.All(x => !x.Ok))
                {
                    if (prevHeart is { } ph && ph.FetchedAt < staleCutoff && (lastDown is null || lastDown <= ph.FetchedAt))
                    {
                        data.Events.Add(new EventRow { Kind = target.Kind, Entity = target.Entity, Host = target.Host, OccurredAt = now, Type = "down", Counter = 1 });
                    }
                }
                else if (prevHeart is { } ph && lastDown is { } ld && ld > ph.FetchedAt)
                {
                    data.Events.Add(new EventRow { Kind = target.Kind, Entity = target.Entity, Host = target.Host, OccurredAt = now, Type = "recovered", Counter = 1 });
                }
            }
        }

        // System aggregates are not persisted: the reader derives them from the
        // per-host rows (system:cpu / cpuCores / ram).

        _store.WriteTick(data);

        // The tick is persisted: Prometheus reported exactly these identities
        // this fetch — the reader hides everything else. A failed tick never
        // gets here, so the last good snapshot survives a collector outage.
        _activeServices.Update(data);

        // The sync relationships of this tick are display-time only: published
        // in-memory for the reader, never persisted.
        _syncs.Update(syncs);
    }

    // ------------------------------------------------------------------
    // Internals
    // ------------------------------------------------------------------

    private const string DiskFlt =
        "fstype!~\"tmpfs|overlay|squashfs\", mountpoint!~\"^/var/lib/kubelet/.*\", mountpoint!=\"/boot/efi\", mountpoint!=\"/tank\", mountpoint!=\"/archive\", mountpoint!~\"^/mnt/docker/docker-data/volumes/.*\", mountpoint!~\"^/var/lib/sysboxfs/.*\"";

    private static string HostDisplayName(string host) =>
        host.StartsWith("ableytner-", StringComparison.Ordinal) ? host["ableytner-".Length..] : host;

    /// <summary>Joins the healthcheck label (the service's base URL) with its probe endpoint.</summary>
    private static string HealthUrl(string baseUrl, string endpoint) => baseUrl.TrimEnd('/') + endpoint;

    /// <summary>
    /// Discovery query for health-checked docker containers: those carrying
    /// <c>healthcheck.ablstatus.url</c>, <c>healthcheck.ablstatus.fullurl</c> or
    /// <c>healthcheck.ablstatus.syncwith</c> (cAdvisor exposes container labels
    /// as <c>container_label_*</c>, dots → underscores). Kubernetes pods are
    /// discovered separately via <c>kube_pod_annotations</c>.
    /// </summary>
    private static string HealthDiscoveryQuery(string jobMatcher, string idMatcher) =>
        "container_memory_working_set_bytes{" + jobMatcher + ", " + idMatcher + ", container_label_healthcheck_ablstatus_url!=\"\"}"
        + " or "
        + "container_memory_working_set_bytes{" + jobMatcher + ", " + idMatcher + ", container_label_healthcheck_ablstatus_fullurl!=\"\"}"
        + " or "
        + "container_memory_working_set_bytes{" + jobMatcher + ", " + idMatcher + ", container_label_healthcheck_ablstatus_syncwith!=\"\"}";

    /// <summary>All codes in the <paramref name="prefix"/> hundred (e.g. 2 → 200-299).</summary>
    private static HashSet<int> BuildHundred(int prefix)
    {
        var set = new HashSet<int>(100);
        for (int i = 0; i < 100; i++) set.Add(prefix * 100 + i);
        return set;
    }

    private static readonly HashSet<int> DefaultExpectedStatus = BuildHundred(2);

    /// <summary>
    /// Parses a <c>healthcheck.ablstatus.expectedstatus</c> label value into the set
    /// of status codes that count as "up". Tokens are comma-separated exact codes
    /// (<c>401</c>) or hundred wildcards (<c>2xx</c>). Empty/absent → 2xx. Malformed
    /// tokens are logged and ignored; if nothing valid remains, falls back to 2xx.
    /// </summary>
    private static HashSet<int> ParseExpectedStatus(string? value, string entity, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(value)) return DefaultExpectedStatus;

        var accepted = new HashSet<int>();
        foreach (var token in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.Length == 3 && char.IsAsciiDigit(token[0]) && token[1] == 'x' && token[2] == 'x')
            {
                foreach (var code in BuildHundred(token[0] - '0')) accepted.Add(code);
            }
            else if (token.Length == 3 && char.IsAsciiDigit(token[0]) && char.IsAsciiDigit(token[1]) && char.IsAsciiDigit(token[2]))
            {
                accepted.Add(int.Parse(token, CultureInfo.InvariantCulture));
            }
            else
            {
                logger.LogWarning("healthcheck: entity '{Entity}' expectedstatus token '{Token}' is not a valid code or Nxx wildcard; ignoring it", entity, token);
            }
        }

        if (accepted.Count == 0)
        {
            logger.LogWarning("healthcheck: entity '{Entity}' expectedstatus '{Value}' has no valid codes; falling back to 2xx", entity, value);
            return DefaultExpectedStatus;
        }
        return accepted;
    }

    private static bool IsExpectedStatus(int code, HashSet<int> accepted) => accepted.Contains(code);

    /// <summary>Validates a fullurl label value is an absolute http(s) URL; logs and returns false otherwise.</summary>
    private static bool TryValidateFullUrl(string url, string entity, ILogger logger)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return true;
        }
        logger.LogWarning("healthcheck: entity '{Entity}' fullurl '{Url}' is not a valid absolute http(s) URL; skipping probe", entity, url);
        return false;
    }

    private static double ToEpochSeconds(DateTime t) =>
        (t - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;

    private static string? DeploymentFromPod(string pod)
    {
        var parts = pod.Split('-');
        if (parts.Length < 3) return null;
        return string.Join('-', parts.Take(parts.Length - 2));
    }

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

    private static string K8sFsReadsByWorkload() =>
        "sum by (namespace, created_by_name, created_by_kind) ("
        + K8sWorkloadUid("rate(container_fs_reads_bytes_total{job=\"kubelet-cadvisor\", id=~\".*pod[0-9a-f_]{36}.slice$\"}[5m])")
        + " * on(uid) group_left(namespace, created_by_name, created_by_kind) kube_pod_info)";

    private static string K8sFsWritesByWorkload() =>
        "sum by (namespace, created_by_name, created_by_kind) ("
        + K8sWorkloadUid("rate(container_fs_writes_bytes_total{job=\"kubelet-cadvisor\", id=~\".*pod[0-9a-f_]{36}.slice$\"}[5m])")
        + " * on(uid) group_left(namespace, created_by_name, created_by_kind) kube_pod_info)";

    private static string DeploymentFromReplicaSet(string rs)
    {
        var parts = rs.Split('-');
        if (parts.Length < 2) return rs;
        var last = parts[^1];
        if (last.Length >= 6 && last.All(c => char.IsAsciiHexDigit(c)))
            return string.Join('-', parts.Take(parts.Length - 1));
        return rs;
    }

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
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_options.PrometheusUrl.TrimEnd('/')}/api/v1/query");
        req.Content = new StringContent($"query={Uri.EscapeDataString(promql)}", Encoding.UTF8, "application/x-www-form-urlencoded");
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"prometheus query failed: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync(ct)}");
        }
        var body = await resp.Content.ReadAsStringAsync(ct);
        return ParseVector(body);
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

    private sealed class Sample
    {
        public Dictionary<string, string> Labels { get; init; } = new();
        public DateTime Timestamp { get; init; }
        public double Value { get; init; }
    }

    private sealed class ProbeTarget
    {
        public string Entity { get; init; } = "";
        public string Kind { get; init; } = "";
        public string Host { get; init; } = "";
        public string Url { get; init; } = "";
        public HashSet<int> ExpectedStatus { get; init; } = DefaultExpectedStatus;
    }
}
