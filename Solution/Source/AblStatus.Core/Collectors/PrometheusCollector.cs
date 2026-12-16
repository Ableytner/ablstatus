using System.Globalization;
using System.Text;
using System.Text.Json;
using AblStatus.DataAccess;
using AblStatus.DataAccess.Models;

namespace AblStatus.Core.Collectors;

/// <summary>
/// Reads homelab metrics from a Prometheus-compatible HTTP API and persists
/// raw entities + datapoints to the <see cref="Store"/>. It knows nothing about
/// display shaping (labels, formats, units, status, grouping) — that is the
/// Reader's job. <see cref="IBackfillable"/> seeds chart history straight from
/// Prometheus on first run.
/// </summary>
public sealed class PrometheusCollector(HttpClient http, string baseUrl, Store store) : ICollector, IBackfillable
{
    private readonly HttpClient _http = http;
    private readonly string _baseUrl = baseUrl.TrimEnd('/');
    private readonly Store _store = store;

    public string Name => "prometheus";

    // ------------------------------------------------------------------
    // Live collection: fetch raw → build entities + datapoints → persist
    // ------------------------------------------------------------------

    public async Task CollectAsync(CancellationToken ct = default)
    {
        // Read previous entities from the DB for grace-period state (last_problem_at, restarts).
        var (_, prevK8s, _, _, _) = _store.ReadEntities();
        var prevK8sMap = prevK8s.ToDictionary(k => (k.Namespace, k.Id));

        // Fire every instant query in parallel: each query is independent, so
        // the tick's Prometheus latency is the slowest query, not the sum.
        var hostsQ = QueryAsync("up{job=~\"node-exporter.*\"}", ct);
        var hostCpuQ = QueryAsync("100 - avg(rate(node_cpu_seconds_total{mode=\"idle\"}[5m])) by (instance) * 100", ct);
        var hostRamQ = QueryAsync("(1 - node_memory_MemAvailable_bytes / node_memory_MemTotal_bytes) * 100", ct);
        var hostDiskQ = QueryAsync($"(1 - node_filesystem_avail_bytes{{{DiskFlt}}} / node_filesystem_size_bytes{{{DiskFlt}}}) * 100", ct);
        // Current cores in use per host (the live value behind the CPU %),
        // mirroring ramByHost = used bytes. The total core count is the upper
        // bound, like ramTotalByHost.
        var hostCpuCoresQ = QueryAsync("sum(rate(node_cpu_seconds_total{mode!=\"idle\"}[5m])) by (instance)", ct);
        var hostCpuTotalQ = QueryAsync("count(node_cpu_seconds_total{mode=\"idle\"}) by (instance)", ct);
        var hostRamTotalQ = QueryAsync("node_memory_MemTotal_bytes", ct);
        var hostRamUsedQ = QueryAsync("node_memory_MemTotal_bytes - node_memory_MemAvailable_bytes", ct);
        var hostDiskTotalQ = QueryAsync($"node_filesystem_size_bytes{{{DiskFlt}}}", ct);
        var hostDiskUsedQ = QueryAsync($"node_filesystem_size_bytes{{{DiskFlt}}} - node_filesystem_avail_bytes{{{DiskFlt}}}", ct);

        var depSpecQ = QueryAsync("kube_deployment_spec_replicas", ct);
        var depAvailQ = QueryAsync("kube_deployment_status_replicas_available", ct);
        var stsSpecQ = QueryAsync("kube_statefulset_replicas", ct);
        var stsAvailQ = QueryAsync("kube_statefulset_status_replicas_ready", ct);
        var depRestartsQ = QueryAsync("sum by (namespace, pod) (kube_pod_container_status_restarts_total)", ct);
        var podInfoQ = QueryAsync("kube_pod_info", ct);
        var k8sCpuQ = QueryAsync(K8sCpuByWorkload(), ct);
        var k8sRamQ = QueryAsync(K8sRamByWorkload(), ct);

        var gpuUtilQ = QueryAsync("amd_gpu_gfx_activity", ct);
        var gpuVramUsedQ = QueryAsync("amd_gpu_used_vram", ct);
        var gpuVramTotalQ = QueryAsync("amd_gpu_total_vram", ct);
        var gpuTempQ = QueryAsync("amd_gpu_junction_temperature", ct);
        var gpuPowerQ = QueryAsync("amd_gpu_average_package_power", ct);

        var etcdQ = QueryAsync("sum(increase(k3s_etcd_snapshot_reconcile_duration_seconds_sum[24h])) / sum(increase(k3s_etcd_snapshot_reconcile_duration_seconds_count[24h]))", ct);
        var certsQ = QueryAsync("k3s_certificate_expiration_seconds", ct);
        var nodesQ = QueryAsync("kube_node_status_condition{condition=\"Ready\"}", ct);

        var clusterCpuCoresQ = QueryAsync("sum(rate(node_cpu_seconds_total{job=~\"node-exporter.*\", mode!=\"idle\"}[5m]))", ct);
        var clusterRamQ = QueryAsync("sum(node_memory_MemTotal_bytes{job=~\"node-exporter.*\"}) - sum(node_memory_MemAvailable_bytes{job=~\"node-exporter.*\"})", ct);
        var livePodsQ = QueryAsync("count(kube_pod_info)", ct);

        var llamacppTokensQ = QueryAsync("sum(llamacpp:tokens_predicted_total)", ct);

        var contCpuQ = QueryAsync("sum by (instance, name) (rate(container_cpu_usage_seconds_total{job=~\"cadvisor-docker(-fith)?\", id=~\".system.slice.docker-.*\"}[5m]))", ct);
        var contRamQ = QueryAsync("container_memory_working_set_bytes{job=~\"cadvisor-docker(-fith)?\", id=~\".system.slice.docker-.*\"}", ct);

        await Task.WhenAll(
            hostsQ, hostCpuQ, hostRamQ, hostDiskQ, hostCpuCoresQ, hostCpuTotalQ, hostRamTotalQ, hostRamUsedQ, hostDiskTotalQ, hostDiskUsedQ,
            depSpecQ, depAvailQ, stsSpecQ, stsAvailQ, depRestartsQ, podInfoQ, k8sCpuQ, k8sRamQ,
            gpuUtilQ, gpuVramUsedQ, gpuVramTotalQ, gpuTempQ, gpuPowerQ,
            etcdQ, certsQ, nodesQ,
            clusterCpuCoresQ, clusterRamQ, livePodsQ,
            llamacppTokensQ,
            contCpuQ, contRamQ);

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
        var depSpec = await depSpecQ;
        var depAvail = await depAvailQ;
        var stsSpec = await stsSpecQ;
        var stsAvail = await stsAvailQ;
        var depRestarts = await depRestartsQ;
        var podInfo = await podInfoQ;
        var k8sCpu = await k8sCpuQ;
        var k8sRam = await k8sRamQ;
        var gpuUtil = await gpuUtilQ;
        var gpuVramUsed = await gpuVramUsedQ;
        var gpuVramTotal = await gpuVramTotalQ;
        var gpuTemp = await gpuTempQ;
        var gpuPower = await gpuPowerQ;
        var etcd = await etcdQ;
        var certs = await certsQ;
        var nodes = await nodesQ;
        var clusterCpuCores = await clusterCpuCoresQ;
        var clusterRam = await clusterRamQ;
        var livePods = await livePodsQ;
        var llamacppTokens = await llamacppTokensQ;
        var contCpu = await contCpuQ;
        var contRam = await contRamQ;

        var now = DateTime.UtcNow;
        var datapoints = new List<Datapoint>();

        // ---- hosts ----
        var hostNames = hosts
            .Where(r => r.Value == 1)
            .Select(r => r.Labels.GetValueOrDefault("instance"))
            .Where(h => !string.IsNullOrEmpty(h))
            .Select(h => h!)
            .Distinct()
            .OrderBy(h => h, StringComparer.Ordinal)
            .ToList();

        var hostEntities = new List<Host>();
        foreach (var host in hostNames)
        {
            var id = HostDisplayName(host);
            hostEntities.Add(new Host { Id = id, Instance = host, UpdatedAt = now });

            var cpu = Val(hostCpu, r => r.Labels.GetValueOrDefault("instance") == host);
            var ram = Val(hostRam, r => r.Labels.GetValueOrDefault("instance") == host);
            var cpuCores = Val(hostCpuCores, r => r.Labels.GetValueOrDefault("instance") == host);
            var cpuTotal = Val(hostCpuTotal, r => r.Labels.GetValueOrDefault("instance") == host);
            var ramTotal = Val(hostRamTotal, r => r.Labels.GetValueOrDefault("instance") == host);
            var ramUsed = Val(hostRamUsed, r => r.Labels.GetValueOrDefault("instance") == host);

            if (cpu.HasValue) AddDp(datapoints, $"{id}:cpu", now, cpu.Value);
            if (ram.HasValue) AddDp(datapoints, $"{id}:ram", now, ram.Value);
            if (cpuCores.HasValue) AddDp(datapoints, $"system:cpuByHost:{id}", now, cpuCores.Value);
            if (cpuTotal.HasValue) AddDp(datapoints, $"system:cpuTotalByHost:{id}", now, cpuTotal.Value);
            if (ramUsed.HasValue) AddDp(datapoints, $"system:ramByHost:{id}", now, ramUsed.Value);
            if (ramTotal.HasValue) AddDp(datapoints, $"system:ramTotalByHost:{id}", now, ramTotal.Value);

            // Per-disk datapoints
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
                var d = Val(hostDisk, r => r.Labels.GetValueOrDefault("instance") == host && r.Labels.GetValueOrDefault("mountpoint") == mp);
                var dTotal = Val(hostDiskTotal, r => r.Labels.GetValueOrDefault("instance") == host && r.Labels.GetValueOrDefault("mountpoint") == mp);
                var dUsed = Val(hostDiskUsed, r => r.Labels.GetValueOrDefault("instance") == host && r.Labels.GetValueOrDefault("mountpoint") == mp);
                var b = mp == "/" ? "" : $":{mp}";
                if (d.HasValue) AddDp(datapoints, $"{id}:disk{b}", now, d.Value);
                if (dUsed.HasValue) AddDp(datapoints, $"{id}:diskUsed{b}", now, dUsed.Value);
                if (dTotal.HasValue) AddDp(datapoints, $"{id}:diskTotal{b}", now, dTotal.Value);
            }
        }

        // ---- kubernetes workloads (deployments + statefulsets) ----
        // Pod → workload join from kube_pod_info: attributes restarts to the
        // owning deployment/statefulset by workload kind instead of parsing
        // pod names (which fails for statefulset pods like "open-webui-0").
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

        var k8sEntities = new List<KubernetesService>();
        foreach (var (ns, name, kind) in workloadKeys)
        {
            var spec = kind == "Deployment"
                ? depSpec.FirstOrDefault(r => r.Labels.GetValueOrDefault("namespace") == ns && r.Labels.GetValueOrDefault("deployment") == name)?.Value ?? 0
                : stsSpec.FirstOrDefault(r => r.Labels.GetValueOrDefault("namespace") == ns && r.Labels.GetValueOrDefault("statefulset") == name)?.Value ?? 0;
            var avail = kind == "Deployment"
                ? depAvail.FirstOrDefault(r => r.Labels.GetValueOrDefault("namespace") == ns && r.Labels.GetValueOrDefault("deployment") == name)?.Value ?? 0
                : stsAvail.FirstOrDefault(r => r.Labels.GetValueOrDefault("namespace") == ns && r.Labels.GetValueOrDefault("statefulset") == name)?.Value ?? 0;
            var restarts = podsByDep.GetValueOrDefault((ns, name));
            var cpu = k8sCpuByDep.GetValueOrDefault((ns, name));
            var ram = k8sRamByDep.GetValueOrDefault((ns, name));

            // Grace-period state: carried forward from the previous DB row.
            var prev = prevK8sMap.GetValueOrDefault((ns, name));
            var replicasDown = avail < spec;
            var newRestart = prev is not null && restarts > prev.Restarts;
            DateTime? lastProblemAt;
            if (replicasDown || newRestart)
                lastProblemAt = now;
            else
                lastProblemAt = prev?.LastProblemAt;

            k8sEntities.Add(new KubernetesService
            {
                Id = name,
                Namespace = ns,
                Spec = (int)spec,
                Available = (int)avail,
                Restarts = restarts,
                Cpu = cpu,
                Ram = ram,
                LastProblemAt = lastProblemAt,
                UpdatedAt = now,
            });

            AddDp(datapoints, $"{name}:replicas", now, avail, spec);
            AddDp(datapoints, $"{name}:cpu", now, cpu);
            AddDp(datapoints, $"{name}:ram", now, ram);
            AddDp(datapoints, $"{name}:restarts", now, restarts);
        }

        // ---- gpu ----
        var gUtil = gpuUtil.FirstOrDefault()?.Value;
        var gUsed = gpuVramUsed.FirstOrDefault()?.Value;
        var gTotal = gpuVramTotal.FirstOrDefault()?.Value;
        var gTemp = gpuTemp.FirstOrDefault()?.Value;
        var gPower = gpuPower.FirstOrDefault()?.Value;

        GpuService? gpuEntity = null;
        if (gUtil.HasValue || gUsed.HasValue || gTotal.HasValue || gTemp.HasValue || gPower.HasValue)
        {
            gpuEntity = new GpuService
            {
                Id = "gpu",
                Util = gUtil,
                VramUsed = gUsed,
                VramTotal = gTotal,
                Temp = gTemp,
                Power = gPower,
                UpdatedAt = now,
            };
            if (gUtil.HasValue) AddDp(datapoints, "gpu:util", now, gUtil.Value);
            double? gVramPct = gUsed.HasValue && gTotal.HasValue && gTotal.Value > 0 ? gUsed.Value / gTotal.Value * 100 : null;
            if (gVramPct.HasValue) AddDp(datapoints, "gpu:vram", now, gVramPct.Value);
            if (gTemp.HasValue) AddDp(datapoints, "gpu:temp", now, gTemp.Value);
            if (gPower.HasValue) AddDp(datapoints, "gpu:power", now, gPower.Value);
        }

        // ---- k3s ----
        var etcdV = Val(etcd, _ => true);
        double? certDays = certs.Count > 0 ? certs.Min(r => r.Value) / 86400.0 : null;
        var nodesReady = nodes.Where(r => r.Labels.GetValueOrDefault("status") == "true" && r.Value == 1)
            .Select(r => r.Labels.GetValueOrDefault("node"))
            .Where(n => !string.IsNullOrEmpty(n)).Distinct().Count();
        var nodesTotal = nodes.Where(r => r.Labels.ContainsKey("node"))
            .Select(r => r.Labels.GetValueOrDefault("node")).Distinct().Count();
        var livePodsVal = Val(livePods, _ => true);

        K3sService? k3sEntity = null;
        if (nodes.Count > 0)
        {
            k3sEntity = new K3sService
            {
                Id = "k3s",
                NodesReady = nodesReady,
                NodesTotal = nodesTotal,
                Pods = livePodsVal,
                EtcdSnapshot = etcdV,
                CertDays = certDays,
                UpdatedAt = now,
            };
            AddDp(datapoints, "k3s:nodes", now, nodesReady);
            if (livePodsVal.HasValue) AddDp(datapoints, "k3s:pods", now, livePodsVal.Value);
            if (etcdV.HasValue) AddDp(datapoints, "k3s:etcdSnapshot", now, etcdV.Value);
            if (certDays.HasValue) AddDp(datapoints, "k3s:certDays", now, certDays.Value);
        }

        // ---- docker containers (cAdvisor) ----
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

        var nameCounts = new Dictionary<string, int>();
        foreach (var (_, n) in contPairs)
            nameCounts[n] = nameCounts.GetValueOrDefault(n) + 1;

        var sortedPairs = contPairs
            .OrderBy(p => p.name, StringComparer.Ordinal)
            .ThenBy(p => p.instance, StringComparer.Ordinal)
            .ToList();

        var dockerEntities = new List<DockerService>();
        foreach (var (inst, n) in sortedPairs)
        {
            var id = nameCounts[n] > 1 ? $"{inst}+{n}" : n;
            var cpu = Val(contCpu, r => r.Labels.GetValueOrDefault("name") == n && r.Labels.GetValueOrDefault("instance") == inst);
            var ram = Val(contRam, r => r.Labels.GetValueOrDefault("name") == n && r.Labels.GetValueOrDefault("instance") == inst);
            var ramSample = contRam.FirstOrDefault(r => r.Labels.GetValueOrDefault("name") == n && r.Labels.GetValueOrDefault("instance") == inst);
            var project = ramSample?.Labels.GetValueOrDefault("container_label_com_docker_compose_project");

            dockerEntities.Add(new DockerService
            {
                Id = id,
                Instance = inst,
                Name = n,
                Project = project,
                Cpu = cpu,
                Ram = ram,
                UpdatedAt = now,
            });

            if (cpu.HasValue) AddDp(datapoints, $"{id}:cpu", now, cpu.Value);
            if (ram.HasValue) AddDp(datapoints, $"{id}:ram", now, ram.Value);
        }

        // ---- system aggregates ----
        var hostCpuVals = hostCpu.Where(r => r.Labels.ContainsKey("instance")).Select(r => r.Value).ToList();
        double? avgHostCpu = hostCpuVals.Count > 0 ? hostCpuVals.Average() : null;
        var clusterCpuCoresVal = Val(clusterCpuCores, _ => true);
        var clusterRamVal = Val(clusterRam, _ => true);

        if (avgHostCpu.HasValue) AddDp(datapoints, "system:cpu", now, avgHostCpu.Value);
        if (clusterCpuCoresVal.HasValue) AddDp(datapoints, "system:cpuCores", now, clusterCpuCoresVal.Value);
        if (clusterRamVal.HasValue) AddDp(datapoints, "system:ram", now, clusterRamVal.Value / 1073741824.0);
        if (gUtil.HasValue) AddDp(datapoints, "system:gpuUtil", now, gUtil.Value);

        // ---- llamacppTokens: restart-safe cumulative total ----
        var llamacppTokensVal = Val(llamacppTokens, _ => true);
        var (tokenTotal, tokenDetail) = UpdateTokenTotal(llamacppTokensVal, now);
        if (tokenTotal.HasValue) AddDp(datapoints, "system:llamacppTokens", now, tokenTotal.Value, detail: tokenDetail);

        // ---- persist ----
        _store.WriteEntities(hostEntities, k8sEntities, dockerEntities, gpuEntity, k3sEntity);
        _store.WriteDatapoints(datapoints);

        // Write history points (5-minute bucketing) so charts accumulate over time.
        // The timestamp must be the exact window start (seconds and ticks zeroed):
        // ticks within the same 5-minute window then overwrite the same row via
        // INSERT OR REPLACE instead of appending a new one per tick.
        var bucketTs = now
            .AddMinutes(-now.Minute % 5)
            .AddSeconds(-now.Second)
            .AddTicks(-now.Ticks % TimeSpan.TicksPerSecond);
        _store.WriteMetricsBatch(datapoints
            .Where(dp => double.IsFinite(dp.Value))
            .Select(dp => (dp.Series, new MetricPoint { Timestamp = bucketTs, Value = dp.Value })));
    }

    // ------------------------------------------------------------------
    // llamacpp cumulative total (data processing, not display)
    // ------------------------------------------------------------------

    /// <summary>
    /// Computes the restart-safe cumulative llamacpp token total.
    /// Returns (total, detail) where detail is the session counter string.
    /// </summary>
    private (double? total, string? detail) UpdateTokenTotal(double? rawSessionVal, DateTime now)
    {
        const string rawKey = "llamacpp:tokens:last";
        const string totalKey = "llamacpp:tokens:total";

        if (rawSessionVal is not { } cNow)
        {
            // llamacpp not reporting this tick. Keep the last cumulative total (frozen).
            var frozen = _store.ReadCounter(totalKey);
            return (frozen, null);
        }

        var cLast = _store.ReadCounter(rawKey);
        var tLast = _store.ReadCounter(totalKey);

        double tNow;
        if (cLast is null || tLast is null)
        {
            tNow = cNow;
        }
        else if (cNow >= cLast.Value)
        {
            tNow = tLast.Value + (cNow - cLast.Value);
        }
        else
        {
            tNow = tLast.Value + cNow;
        }

        _store.WriteCounter(rawKey, cNow, now);
        _store.WriteCounter(totalKey, tNow, now);

        return (tNow, $"session counter: {cNow:0}");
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
            foreach (var h in DefaultHosts())
            {
                keys.Add($"system:ramByHost:{h}");
                keys.Add($"system:cpuByHost:{h}");
                keys.Add($"system:ramTotalByHost:{h}");
                keys.Add($"system:cpuTotalByHost:{h}");
            }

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
                        keys.Add($"{dep}:restarts");
                    }
                }
            }
            catch { }

            try
            {
                foreach (var r in QueryAsync("kube_statefulset_replicas", CancellationToken.None).GetAwaiter().GetResult())
                {
                    var sts = r.Labels.GetValueOrDefault("statefulset");
                    if (!string.IsNullOrEmpty(sts))
                    {
                        keys.Add($"{sts}:replicas");
                        keys.Add($"{sts}:cpu");
                        keys.Add($"{sts}:ram");
                        keys.Add($"{sts}:restarts");
                    }
                }
            }
            catch { }

            try
            {
                foreach (var (id, _, _) in ContainerIds())
                {
                    keys.Add($"{id}:cpu");
                    keys.Add($"{id}:ram");
                }
            }
            catch { }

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
            catch { }
            return keys;
        }
    }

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

    public IReadOnlyList<MetricPoint> SystemSeries(string key, DateTime since, DateTime until, TimeSpan step)
        => Backfill(key, since, until, step);

    // ------------------------------------------------------------------
    // Internals
    // ------------------------------------------------------------------

    private static void AddDp(List<Datapoint> list, string series, DateTime ts, double value, double? value2 = null, string? detail = null)
    {
        list.Add(new Datapoint
        {
            Series = series,
            Ts = ts,
            Value = value,
            Value2 = value2,
        });
    }

    private static string[] DefaultHosts() =>
        new[] { "ainz", "aura", "mare", "fith" };

    private static string HostDisplayName(string host) =>
        host.StartsWith("ableytner-", StringComparison.Ordinal) ? host["ableytner-".Length..] : host;

    private (string? Promql, Func<double, double> Transform) ResolveSeries(string series)
    {
        var idx = series.IndexOf(':');
        if (idx < 0) return (null, v => v);
        var id = series[..idx];
        var metric = series[(idx + 1)..];

        if (id == "system")
        {
            if (metric.StartsWith("ramByHost:", StringComparison.Ordinal))
                return (HostRamUsed(metric["ramByHost:".Length..]), v => v);
            if (metric.StartsWith("cpuByHost:", StringComparison.Ordinal))
                return (HostCpuCores(metric["cpuByHost:".Length..]), v => v);
            if (metric.StartsWith("cpuTotalByHost:", StringComparison.Ordinal))
                return (HostCpuTotal(metric["cpuTotalByHost:".Length..]), v => v);
            if (metric.StartsWith("ramTotalByHost:", StringComparison.Ordinal))
                return (HostRamTotal(metric["ramTotalByHost:".Length..]), v => v);
            switch (metric)
            {
                case "cpu": return (HostCpuAll(), Clamp0100);
                case "cpuCores": return (ClusterCpuCores(), v => v);
                case "ram": return (ClusterRam(), v => v / 1073741824.0);
                case "gpuUtil": return ("amd_gpu_gfx_activity", Clamp0100);
            }
        }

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

        if (id == "k3s")
        {
            switch (metric)
            {
                case "etcdSnapshot": return (EtcdSnapshot(), v => v);
                case "certDays": return ("min(k3s_certificate_expiration_seconds)", v => v / 86400.0);
                case "pods": return ("count(kube_pod_info)", v => v);
                case "nodes": return ("count(kube_node_status_condition{condition=\"Ready\", status=\"true\"} == 1)", v => v);
            }
        }

        if (DefaultHosts().Contains(id))
        {
            switch (metric)
            {
                case "cpu": return (HostCpu(id), Clamp0100);
                case "ram": return (HostRam(id), Clamp0100);
                case "disk": return (HostDisk(id), Clamp0100);
            }
            if (metric.StartsWith("disk:", StringComparison.Ordinal))
                return (HostDisk(id, metric["disk:".Length..]), Clamp0100);
            if (metric.StartsWith("diskUsed", StringComparison.Ordinal) || metric.StartsWith("diskTotal", StringComparison.Ordinal))
            {
                var isUsed = metric.StartsWith("diskUsed", StringComparison.Ordinal);
                var prefix = isUsed ? "diskUsed" : "diskTotal";
                var mp = metric.Length == prefix.Length ? "/" : metric[(prefix.Length + 1)..];
                return (isUsed ? HostDiskUsed(id, mp) : HostDiskTotal(id, mp), v => v);
            }
        }

        if (metric is "replicas" or "restarts" or "cpu" or "ram")
        {
            var kind = K8sWorkloadKinds().GetValueOrDefault(id);
            if (kind == "Deployment")
            {
                switch (metric)
                {
                    case "replicas": return ($"sum(kube_deployment_status_replicas_available{{deployment=\"{id}\"}})", v => v);
                    case "restarts": return (K8sDepRestarts(id), v => v);
                    case "cpu": return (K8sDepCpu(id), v => v);
                    case "ram": return (K8sDepRam(id), v => v);
                }
            }
            if (kind == "StatefulSet")
            {
                switch (metric)
                {
                    case "replicas": return ($"sum(kube_statefulset_status_replicas_ready{{statefulset=\"{id}\"}})", v => v);
                    case "restarts": return (K8sStsRestarts(id), v => v);
                    case "cpu": return (K8sStsCpu(id), v => v);
                    case "ram": return (K8sStsRam(id), v => v);
                }
            }
        }

        switch (metric)
        {
            case "cpu": return ($"sum by (instance, name) (rate(container_cpu_usage_seconds_total{{{ContSelector(id)}}}[5m]))", v => v);
            case "ram": return ($"container_memory_working_set_bytes{{{ContSelector(id)}}}", v => v);
        }

        return (null, v => v);
    }

    private Dictionary<string, string>? _k8sWorkloadKinds;
    private Dictionary<string, string> K8sWorkloadKinds()
    {
        if (_k8sWorkloadKinds is not null) return _k8sWorkloadKinds;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var r in QueryAsync("kube_deployment_spec_replicas", CancellationToken.None).GetAwaiter().GetResult())
            {
                var dep = r.Labels.GetValueOrDefault("deployment");
                if (!string.IsNullOrEmpty(dep)) map.TryAdd(dep!, "Deployment");
            }
            foreach (var r in QueryAsync("kube_statefulset_replicas", CancellationToken.None).GetAwaiter().GetResult())
            {
                var sts = r.Labels.GetValueOrDefault("statefulset");
                if (!string.IsNullOrEmpty(sts)) map.TryAdd(sts!, "StatefulSet");
            }
        }
        catch { }
        _k8sWorkloadKinds = map;
        return map;
    }

    private static string K8sDepCpu(string dep) =>
        $"sum(({K8sCpuByWorkload()} and on(created_by_name) (kube_pod_info{{created_by_name=~\"{dep}-[0-9a-f]{{6,}}\"}})))";

    private static string K8sDepRam(string dep) =>
        $"sum(({K8sRamByWorkload()} and on(created_by_name) (kube_pod_info{{created_by_name=~\"{dep}-[0-9a-f]{{6,}}\"}})))";

    // The restarts counter is per (pod, container) and carries no workload
    // label, so it is joined to kube_pod_info on (namespace, pod). The join
    // uses multiplication rather than "and": set operations only allow
    // one-to-one matching (no group_left), while * permits many-to-one.
    // kube_pod_info values are 1, so the product filters without scaling.
    private static string K8sDepRestarts(string dep) =>
        $"sum(kube_pod_container_status_restarts_total * on(namespace, pod) group_left() (kube_pod_info{{created_by_kind=\"ReplicaSet\", created_by_name=~\"^{dep}-[0-9a-f]{{6,}}$\"}}))";

    private static string K8sStsRestarts(string sts) =>
        $"sum(kube_pod_container_status_restarts_total * on(namespace, pod) group_left() (kube_pod_info{{created_by_kind=\"StatefulSet\", created_by_name=\"{sts}\"}}))";

    private static string K8sStsCpu(string sts) =>
        $"sum(({K8sCpuByWorkload()} and on(created_by_name) (kube_pod_info{{created_by_name=\"{sts}\"}})))";

    private static string K8sStsRam(string sts) =>
        $"sum(({K8sRamByWorkload()} and on(created_by_name) (kube_pod_info{{created_by_name=\"{sts}\"}})))";

    private static string ContSelector(string id)
    {
        var plus = id.IndexOf('+');
        if (plus < 0)
            return $"job=~\"cadvisor-docker(-fith)?\", name=\"{id}\"";
        var inst = id[..plus];
        var name = id[(plus + 1)..];
        return $"job=~\"cadvisor-docker(-fith)?\", instance=\"{inst}\", name=\"{name}\"";
    }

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

    private const string DiskFlt =
        "fstype!~\"tmpfs|overlay|squashfs\", mountpoint!~\"^/var/lib/kubelet/.*\", mountpoint!=\"/boot/efi\", mountpoint!=\"/tank\"";

    private static string HostInstance(string host) => $"(.+-)?{host}";

    private static string HostCpu(string host) =>
        $"100 - avg(rate(node_cpu_seconds_total{{mode=\"idle\",instance=~\"{HostInstance(host)}\"}}[5m])) by (instance) * 100";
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
    private static string MpEsc(string mp) => mp.Replace("\\", "\\\\").Replace("\"", "\\\"");
    private static string HostDisk(string host, string mountpoint)
    {
        var mp = MpEsc(mountpoint);
        return $"(1 - node_filesystem_avail_bytes{{instance=~\"{HostInstance(host)}\",mountpoint=\"{mp}\"}} / node_filesystem_size_bytes{{instance=~\"{HostInstance(host)}\",mountpoint=\"{mp}\"}}) * 100";
    }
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
    private static string HostRamUsed(string host) =>
        $"node_memory_MemTotal_bytes{{instance=~\"{HostInstance(host)}\"}} - node_memory_MemAvailable_bytes{{instance=~\"{HostInstance(host)}\"}}";
    private static string HostRamTotal(string host) =>
        $"node_memory_MemTotal_bytes{{instance=~\"{HostInstance(host)}\"}}";
    private static string HostCpuCores(string host) =>
        $"sum(rate(node_cpu_seconds_total{{mode!=\"idle\",instance=~\"{HostInstance(host)}\"}}[5m]))";
    private static string HostCpuTotal(string host) =>
        $"count(node_cpu_seconds_total{{mode=\"idle\",instance=~\"{HostInstance(host)}\"}})";
    private static string GpuVramPct() =>
        "amd_gpu_used_vram / amd_gpu_total_vram * 100";
    private static string EtcdSnapshot() =>
        "sum(increase(k3s_etcd_snapshot_reconcile_duration_seconds_sum[24h])) / sum(increase(k3s_etcd_snapshot_reconcile_duration_seconds_count[24h]))";

    private static double Clamp0100(double v) => Math.Clamp(v, 0, 100);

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
