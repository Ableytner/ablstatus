using Microsoft.Data.Sqlite;
using AblStatus.DataAccess.Models;

namespace AblStatus.DataAccess;

/// <summary>
/// Persists the bucketed wide-table schema in SQLite. The collector writes one
/// <see cref="TickData"/> per fetch (a single transaction); the API reads the
/// latest rows (<see cref="ReadLatest"/>) and historical series
/// (<see cref="ReadSeries"/>). Thread-safe: every operation opens its own
/// (pooled) connection, so readers and the writer never share a connection.
/// </summary>
public sealed class Store : IDisposable
{
    private readonly string _connectionString;

    private Store(string connectionString) => _connectionString = connectionString;

    /// <summary>
    /// Opens (or creates) the SQLite database at <paramref name="path"/> and applies migrations.
    /// </summary>
    public static Store Open(string path)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString();

        var handler = new DbMigrationHandler(connectionString);
        handler.Migrate();

        // WAL mode lets the writer and readers proceed concurrently. The mode is
        // persisted in the database file, so it only needs to be set once; this
        // also doubles as the reachability probe.
        using (var probe = new SqliteConnection(connectionString))
        {
            probe.Open();
            using var cmd = probe.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode = WAL;";
            cmd.ExecuteScalar();
        }

        return new Store(connectionString);
    }

    public void Dispose()
    {
        // No persistent connection to release.
    }

    private SqliteConnection Connect()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        // Wait up to 30s for the collector's in-flight commits.
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "PRAGMA busy_timeout = 30000;";
            cmd.ExecuteNonQuery();
        }
        return db;
    }

    // ------------------------------------------------------------------
    // Write: one tick (all tables + events) in a single transaction
    // ------------------------------------------------------------------

    /// <summary>
    /// Persists one fetch: upserts every bucketed row and appends every event,
    /// in a single transaction (one commit total). Rows are keyed by their
    /// identity + fetched_at, so a re-fetch of the same tick overwrites the same
    /// row instead of appending a duplicate.
    /// </summary>
    public void WriteTick(TickData data)
    {
        using var db = Connect();
        using var tx = db.BeginTransaction();

        foreach (var h in data.Hosts)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO hosts (host, fetched_at, cpu_utilization, cpu_cores, cpu_total_cores, ram_total_bytes, ram_used_bytes) " +
                "VALUES ($host, $t, $cpu, $cores, $coresTotal, $ramTotal, $ramUsed) " +
                "ON CONFLICT(host, fetched_at) DO UPDATE SET " +
                "cpu_utilization = excluded.cpu_utilization, cpu_cores = excluded.cpu_cores, cpu_total_cores = excluded.cpu_total_cores, " +
                "ram_total_bytes = excluded.ram_total_bytes, ram_used_bytes = excluded.ram_used_bytes;";
            cmd.Parameters.AddWithValue("$host", h.Host);
            cmd.Parameters.AddWithValue("$t", h.FetchedAt.ToUniversalTime().ToString("o"));
            cmd.Parameters.AddWithValue("$cpu", Val(h.CpuUtilization));
            cmd.Parameters.AddWithValue("$cores", Val(h.CpuCores));
            cmd.Parameters.AddWithValue("$coresTotal", Val(h.CpuTotalCores));
            cmd.Parameters.AddWithValue("$ramTotal", Val(h.RamTotalBytes));
            cmd.Parameters.AddWithValue("$ramUsed", Val(h.RamUsedBytes));
            cmd.ExecuteNonQuery();
        }

        foreach (var d in data.Disks)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO disks (host, mount, fetched_at, total_bytes, used_bytes) " +
                "VALUES ($host, $mount, $t, $total, $used) " +
                "ON CONFLICT(host, mount, fetched_at) DO UPDATE SET total_bytes = excluded.total_bytes, used_bytes = excluded.used_bytes;";
            cmd.Parameters.AddWithValue("$host", d.Host);
            cmd.Parameters.AddWithValue("$mount", d.Mount);
            cmd.Parameters.AddWithValue("$t", d.FetchedAt.ToUniversalTime().ToString("o"));
            cmd.Parameters.AddWithValue("$total", Val(d.TotalBytes));
            cmd.Parameters.AddWithValue("$used", Val(d.UsedBytes));
            cmd.ExecuteNonQuery();
        }

        foreach (var d in data.DockerServices)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO \"docker-compose-services\" (host, container, fetched_at, cpu_utilization, ram_utilization, fs_read_bytes, fs_write_bytes) " +
                "VALUES ($host, $container, $t, $cpu, $ram, $fsRead, $fsWrite) " +
                "ON CONFLICT(host, container, fetched_at) DO UPDATE SET cpu_utilization = excluded.cpu_utilization, ram_utilization = excluded.ram_utilization, " +
                "fs_read_bytes = excluded.fs_read_bytes, fs_write_bytes = excluded.fs_write_bytes;";
            cmd.Parameters.AddWithValue("$host", d.Host);
            cmd.Parameters.AddWithValue("$container", d.Container);
            cmd.Parameters.AddWithValue("$t", d.FetchedAt.ToUniversalTime().ToString("o"));
            cmd.Parameters.AddWithValue("$cpu", Val(d.CpuUtilization));
            cmd.Parameters.AddWithValue("$ram", Val(d.RamUtilization));
            cmd.Parameters.AddWithValue("$fsRead", Val(d.FsReadBytes));
            cmd.Parameters.AddWithValue("$fsWrite", Val(d.FsWriteBytes));
            cmd.ExecuteNonQuery();
        }

        foreach (var k in data.K8sServices)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO \"kubernetes-services\" (namespace, workload, fetched_at, replicas_desired, replicas_ready, cpu_utilization, ram_utilization, fs_read_bytes, fs_write_bytes) " +
                "VALUES ($ns, $workload, $t, $desired, $ready, $cpu, $ram, $fsRead, $fsWrite) " +
                "ON CONFLICT(namespace, workload, fetched_at) DO UPDATE SET replicas_desired = excluded.replicas_desired, replicas_ready = excluded.replicas_ready, " +
                "cpu_utilization = excluded.cpu_utilization, ram_utilization = excluded.ram_utilization, " +
                "fs_read_bytes = excluded.fs_read_bytes, fs_write_bytes = excluded.fs_write_bytes;";
            cmd.Parameters.AddWithValue("$ns", k.Namespace);
            cmd.Parameters.AddWithValue("$workload", k.Workload);
            cmd.Parameters.AddWithValue("$t", k.FetchedAt.ToUniversalTime().ToString("o"));
            cmd.Parameters.AddWithValue("$desired", Val(k.ReplicasDesired));
            cmd.Parameters.AddWithValue("$ready", Val(k.ReplicasReady));
            cmd.Parameters.AddWithValue("$cpu", Val(k.CpuUtilization));
            cmd.Parameters.AddWithValue("$ram", Val(k.RamUtilization));
            cmd.Parameters.AddWithValue("$fsRead", Val(k.FsReadBytes));
            cmd.Parameters.AddWithValue("$fsWrite", Val(k.FsWriteBytes));
            cmd.ExecuteNonQuery();
        }

        foreach (var g in data.Gpus)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO gpus (host, gpu, fetched_at, utilization, vram_total_bytes, vram_used_bytes, temperature, power_watts) " +
                "VALUES ($host, $gpu, $t, $u, $vramTotal, $vramUsed, $temp, $power) " +
                "ON CONFLICT(host, gpu, fetched_at) DO UPDATE SET utilization = excluded.utilization, vram_total_bytes = excluded.vram_total_bytes, " +
                "vram_used_bytes = excluded.vram_used_bytes, temperature = excluded.temperature, power_watts = excluded.power_watts;";
            cmd.Parameters.AddWithValue("$host", g.Host);
            cmd.Parameters.AddWithValue("$gpu", g.Gpu);
            cmd.Parameters.AddWithValue("$t", g.FetchedAt.ToUniversalTime().ToString("o"));
            cmd.Parameters.AddWithValue("$u", Val(g.Utilization));
            cmd.Parameters.AddWithValue("$vramTotal", Val(g.VramTotalBytes));
            cmd.Parameters.AddWithValue("$vramUsed", Val(g.VramUsedBytes));
            cmd.Parameters.AddWithValue("$temp", Val(g.Temperature));
            cmd.Parameters.AddWithValue("$power", Val(g.PowerWatts));
            cmd.ExecuteNonQuery();
        }

        foreach (var t in data.Tokens)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO tokens (name, fetched_at, total_tokens, reported_tokens) " +
                "VALUES ($name, $t, $total, $reported) " +
                "ON CONFLICT(name, fetched_at) DO UPDATE SET total_tokens = excluded.total_tokens, reported_tokens = excluded.reported_tokens;";
            cmd.Parameters.AddWithValue("$name", t.Name);
            cmd.Parameters.AddWithValue("$t", t.FetchedAt.ToUniversalTime().ToString("o"));
            cmd.Parameters.AddWithValue("$total", Val(t.TotalTokens));
            cmd.Parameters.AddWithValue("$reported", Val(t.ReportedTokens));
            cmd.ExecuteNonQuery();
        }

        if (data.K3s is { } k3s)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO k3s (fetched_at, node_count, ready_node_count, pod_count, etcd_snapshot_seconds, cert_days) " +
                "VALUES ($t, $nodes, $nodesReady, $pods, $etcd, $cert) " +
                "ON CONFLICT(fetched_at) DO UPDATE SET node_count = excluded.node_count, ready_node_count = excluded.ready_node_count, " +
                "pod_count = excluded.pod_count, etcd_snapshot_seconds = excluded.etcd_snapshot_seconds, cert_days = excluded.cert_days;";
            cmd.Parameters.AddWithValue("$t", k3s.FetchedAt.ToUniversalTime().ToString("o"));
            cmd.Parameters.AddWithValue("$nodes", Val(k3s.NodeCount));
            cmd.Parameters.AddWithValue("$nodesReady", Val(k3s.ReadyNodeCount));
            cmd.Parameters.AddWithValue("$pods", Val(k3s.PodCount));
            cmd.Parameters.AddWithValue("$etcd", Val(k3s.EtcdSnapshotSeconds));
            cmd.Parameters.AddWithValue("$cert", Val(k3s.CertDays));
            cmd.ExecuteNonQuery();
        }

        foreach (var e in data.Events)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            // INSERT OR IGNORE: the PK (entity, kind, host, occurred_at, type)
            // makes a re-emitted event a no-op, so ticks are idempotent.
            cmd.CommandText =
                "INSERT OR IGNORE INTO events (entity, kind, host, occurred_at, type, counter) VALUES ($entity, $kind, $host, $t, $type, $counter);";
            cmd.Parameters.AddWithValue("$entity", e.Entity);
            cmd.Parameters.AddWithValue("$kind", e.Kind);
            // Normalize a missing host to '' (not NULL) so the PK stays unique
            // and INSERT OR IGNORE remains idempotent (SQLite treats NULLs in a
            // PK as distinct).
            cmd.Parameters.AddWithValue("$host", e.Host ?? "");
            cmd.Parameters.AddWithValue("$t", e.OccurredAt.ToUniversalTime().ToString("o"));
            cmd.Parameters.AddWithValue("$type", e.Type);
            cmd.Parameters.AddWithValue("$counter", e.Counter);
            cmd.ExecuteNonQuery();
        }

        // Health heartbeats (success only). PK includes fetched_at, so a
        // re-fetch of the same tick upserts rather than duplicates.
        foreach (var h in data.Health)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO health (entity, kind, host, fetched_at, latency_ms) " +
                "VALUES ($entity, $kind, $host, $t, $lat) " +
                "ON CONFLICT(entity, kind, host, fetched_at) DO UPDATE SET latency_ms = excluded.latency_ms;";
            cmd.Parameters.AddWithValue("$entity", h.Entity);
            cmd.Parameters.AddWithValue("$kind", h.Kind);
            cmd.Parameters.AddWithValue("$host", h.Host);
            cmd.Parameters.AddWithValue("$t", h.FetchedAt.ToUniversalTime().ToString("o"));
            cmd.Parameters.AddWithValue("$lat", h.LatencyMs);
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    // ------------------------------------------------------------------
    // Read: latest rows (for the SnapshotReader)
    // ------------------------------------------------------------------

    /// <summary>
    /// Reads the latest tick row per identity from every table, plus all events
    /// within the last <paramref name="eventWindow"/> (for the restart grace and
    /// the restart/scale cells). Returns an empty <see cref="LatestData"/> when
    /// nothing has been persisted yet.
    /// </summary>
    public LatestData ReadLatest(TimeSpan eventWindow)
    {
        var result = new LatestData();
        using var db = Connect();

        // Latest tick row per identity.
        foreach (var h in QueryRows<HostRow>(db,
                "SELECT d.host, d.fetched_at, d.cpu_utilization, d.cpu_cores, d.cpu_total_cores, d.ram_total_bytes, d.ram_used_bytes " +
                "FROM hosts d " +
                "JOIN (SELECT host, MAX(fetched_at) AS m FROM hosts GROUP BY host) x " +
                "ON x.host = d.host AND x.m = d.fetched_at;",
                ReadHostRow))
        {
            result.Hosts[h.Host] = h;
        }
        foreach (var d in QueryRows<DiskRow>(db,
                "SELECT d.host, d.mount, d.fetched_at, d.total_bytes, d.used_bytes " +
                "FROM disks d " +
                "JOIN (SELECT host, mount, MAX(fetched_at) AS m FROM disks GROUP BY host, mount) x " +
                "ON x.host = d.host AND x.mount = d.mount AND x.m = d.fetched_at;",
                ReadDiskRow))
        {
            result.Disks[diskKey(d.Host, d.Mount)] = d;
        }
        foreach (var d in QueryRows<DockerServiceRow>(db,
                "SELECT d.host, d.container, d.fetched_at, d.cpu_utilization, d.ram_utilization, d.fs_read_bytes, d.fs_write_bytes " +
                "FROM \"docker-compose-services\" d " +
                "JOIN (SELECT host, container, MAX(fetched_at) AS m FROM \"docker-compose-services\" GROUP BY host, container) x " +
                "ON x.host = d.host AND x.container = d.container AND x.m = d.fetched_at;",
                ReadDockerRow))
        {
            result.DockerServices[diskKey(d.Host, d.Container)] = d;
        }
        foreach (var k in QueryRows<K8sServiceRow>(db,
                "SELECT d.namespace, d.workload, d.fetched_at, d.replicas_desired, d.replicas_ready, d.cpu_utilization, d.ram_utilization, d.fs_read_bytes, d.fs_write_bytes " +
                "FROM \"kubernetes-services\" d " +
                "JOIN (SELECT namespace, workload, MAX(fetched_at) AS m FROM \"kubernetes-services\" GROUP BY namespace, workload) x " +
                "ON x.namespace = d.namespace AND x.workload = d.workload AND x.m = d.fetched_at;",
                ReadK8sRow))
        {
            result.K8sServices[diskKey(k.Namespace, k.Workload)] = k;
        }
        foreach (var g in QueryRows<GpuRow>(db,
                "SELECT d.host, d.gpu, d.fetched_at, d.utilization, d.vram_total_bytes, d.vram_used_bytes, d.temperature, d.power_watts " +
                "FROM gpus d " +
                "JOIN (SELECT host, gpu, MAX(fetched_at) AS m FROM gpus GROUP BY host, gpu) x " +
                "ON x.host = d.host AND x.gpu = d.gpu AND x.m = d.fetched_at;",
                ReadGpuRow))
        {
            result.Gpus[diskKey(g.Host, g.Gpu)] = g;
        }
        foreach (var t in QueryRows<TokenRow>(db,
                "SELECT d.name, d.fetched_at, d.total_tokens, d.reported_tokens " +
                "FROM tokens d " +
                "JOIN (SELECT name, MAX(fetched_at) AS m FROM tokens GROUP BY name) x " +
                "ON x.name = d.name AND x.m = d.fetched_at;",
                ReadTokenRow))
        {
            result.Tokens[t.Name] = t;
        }

        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT fetched_at, node_count, ready_node_count, pod_count, etcd_snapshot_seconds, cert_days FROM k3s ORDER BY fetched_at DESC LIMIT 1;";
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                result.K3s = new K3sRow
                {
                    FetchedAt = ParseTs(reader, 0),
                    NodeCount = ReadI(reader, 1),
                    ReadyNodeCount = ReadI(reader, 2),
                    PodCount = ReadI(reader, 3),
                    EtcdSnapshotSeconds = ReadD(reader, 4),
                    CertDays = ReadD(reader, 5),
                };
            }
        }

        // Latest successful heartbeat per identity (rn = 1); the Reader
        // decides "down" from staleness. The latest row's latency backs the
        // detail page's latency stat card.
        foreach (var row in QueryRows<HealthRow>(db,
                "SELECT d.entity, d.kind, d.host, d.fetched_at, d.latency_ms " +
                "FROM health d " +
                "JOIN (SELECT entity, kind, host, MAX(fetched_at) AS m FROM health GROUP BY entity, kind, host) x " +
                "ON x.entity = d.entity AND x.kind = d.kind AND x.host = d.host AND x.m = d.fetched_at;",
                r => new HealthRow
                {
                    Entity = r.GetString(0),
                    Kind = r.GetString(1),
                    Host = r.IsDBNull(2) ? "" : r.GetString(2),
                    FetchedAt = ParseTs(r, 3),
                    LatencyMs = r.GetDouble(4),
                }))
        {
            result.Health[HealthKey(row.Entity, row.Kind, row.Host)] = new HealthLatest
            {
                FetchedAt = row.FetchedAt,
                LatencyMs = row.LatencyMs,
            };
        }

        var cutoff = DateTime.UtcNow - eventWindow;
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT entity, kind, host, occurred_at, type, counter FROM events WHERE occurred_at >= $t ORDER BY occurred_at ASC;";
            cmd.Parameters.AddWithValue("$t", cutoff.ToUniversalTime().ToString("o"));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Events.Add(new EventRow
                {
                    Entity = reader.GetString(0),
                    Kind = reader.GetString(1),
                    Host = reader.IsDBNull(2) ? null : reader.GetString(2),
                    OccurredAt = ParseTs(reader, 2 + 1),
                    Type = reader.GetString(4),
                    Counter = reader.GetInt32(5),
                });
            }
        }

        return result;
    }

    /// <summary>
    /// Returns the counter of the most recent k8s 'scale' event for the given
    /// workload, or null if there is none. The collector uses this as the scale
    /// baseline (§7.2): a new spec differing from the last scale counter emits a
    /// scale event.
    /// </summary>
    public int? ReadLastScaleCounter(string workload)
    {
        using var db = Connect();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT counter FROM events WHERE kind = 'k8s' AND entity = $e AND type = 'scale' ORDER BY occurred_at DESC LIMIT 1;";
        cmd.Parameters.AddWithValue("$e", workload);
        return cmd.ExecuteScalar() is int c ? c : null;
    }

    /// <summary>
    /// Returns the running SUM of 'restart' event counters for the given k8s
    /// workload (0 when none). The collector uses this as the restart baseline:
    /// a Prometheus cumulative that has grown past it emits a restart event with
    /// counter = the delta, so the event sum always equals the true cumulative.
    /// </summary>
    public int ReadRestartCounter(string workload)
    {
        using var db = Connect();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(SUM(counter), 0) FROM events WHERE kind = 'k8s' AND entity = $e AND type = 'restart';";
        cmd.Parameters.AddWithValue("$e", workload);
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
    }

    /// <summary>
    /// GPU energy (kWh) integrated over [since, now]. Each stored tick is the
    /// average power draw over its frame, so the integral is a zero-order-hold
    /// (rectangular) sum: watts × frame length, where a frame runs from the tick
    /// to the next one (the last tick's frame runs to now, capped at 5 minutes
    /// so a collector gap does not bill idle power at full duration). Power is
    /// summed across all GPUs per tick. Returns null when no power data exists
    /// in the window.
    /// </summary>
    public double? ReadGpuEnergyKwh(DateTime since)
    {
        using var db = Connect();
        using var cmd = db.CreateCommand();
        cmd.CommandText =
            "SELECT fetched_at, SUM(power_watts) FROM gpus " +
            "WHERE fetched_at >= $since AND power_watts IS NOT NULL " +
            "GROUP BY fetched_at ORDER BY fetched_at ASC;";
        cmd.Parameters.AddWithValue("$since", since.ToUniversalTime().ToString("o"));

        var frames = new List<(DateTime At, double Watts)>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                frames.Add((ParseTs(reader, 0), reader.GetDouble(1)));
            }
        }
        if (frames.Count == 0)
        {
            return null;
        }

        var now = DateTime.UtcNow;
        double joules = 0;
        for (var i = 0; i < frames.Count; i++)
        {
            var end = i + 1 < frames.Count ? frames[i + 1].At : now;
            var dt = (end - frames[i].At).TotalSeconds;
            if (i + 1 == frames.Count)
            {
                // Cap the open (last) frame so a long collector gap does not
                // overstate energy.
                dt = Math.Min(dt, 300);
            }
            joules += frames[i].Watts * dt;
        }
        return joules / 3_600_000.0;
    }

    /// <summary>
    /// Distinct ticks with a successful heartbeat per identity within [since, now]
    /// (key "entity:kind:host" → tick count). The Reader divides by the expected
    /// tick count for the rolling (retention-window) uptime. Identities with no
    /// rows are absent.
    /// </summary>
    public Dictionary<string, int> ReadUptime(DateTime since)
    {
        var result = new Dictionary<string, int>();
        using var db = Connect();
        using var cmd = db.CreateCommand();
        cmd.CommandText =
            "SELECT entity, kind, host, COUNT(DISTINCT fetched_at) FROM health " +
            "WHERE fetched_at >= $since GROUP BY entity, kind, host;";
        cmd.Parameters.AddWithValue("$since", since.ToUniversalTime().ToString("o"));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var key = HealthKey(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? "" : reader.GetString(2));
            result[key] = reader.GetInt32(3);
        }
        return result;
    }

    /// <summary>Composite health identity key: "entity:kind:host".</summary>
    public static string HealthKey(string entity, string kind, string host) => entity + ":" + kind + ":" + host;

    // ------------------------------------------------------------------
    // Read: historical series (for /series)
    // ------------------------------------------------------------------

    /// <summary>
    /// Reads the points for the given series names within [since, now], one
    /// <see cref="Series"/> per requested name (in request order). Unknown names
    /// yield an empty series. Ticks are bucketed into 5-minute windows at read
    /// time: gauge columns are averaged across the ticks in a window, cumulative
    /// counters (token totals) take the window's last value. Event series
    /// (restarts/recreates) are the running SUM of event counters. Each point is
    /// one 5-minute bucket, so the caller's Downsample is a no-op for the
    /// default 5m step.
    /// </summary>
    public List<Series> ReadSeries(IReadOnlyList<string> names, DateTime since)
    {
        var result = new List<Series>();
        using var db = Connect();

        foreach (var name in names)
        {
            var series = new Series { Name = name, Points = new List<MetricPoint>() };
            result.Add(series);

            if (!TryResolveSeries(db, name, out var target))
            {
                continue;
            }

            if (target.EventType is not null)
            {
                // Cumulative event series (k8s restarts, docker recreates): a step
                // line of the running total of counters for this identity. A
                // baseline point at `since` and a hold point at `now` bracket the
                // in-range events. $since limits which event points are shown,
                // not what is summed.
                using var cmd = db.CreateCommand();
                cmd.CommandText =
                    "SELECT e.occurred_at, " +
                    "(SELECT SUM(e2.counter) FROM events e2 WHERE e2.entity = e.entity AND e2.kind = e.kind AND e2.host IS e.host AND e2.type = e.type AND e2.occurred_at <= e.occurred_at) AS v " +
                    "FROM events e WHERE " + target.EventWhere + " AND e.type = $etype AND e.occurred_at >= $since ORDER BY e.occurred_at ASC;";
                AddEventParams(cmd, target);
                cmd.Parameters.AddWithValue("$etype", target.EventType);
                cmd.Parameters.AddWithValue("$since", since.ToUniversalTime().ToString("o"));

                var eventPoints = new List<MetricPoint>();
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (reader.IsDBNull(1)) continue;
                        eventPoints.Add(new MetricPoint { Timestamp = ParseTs(reader, 0), Value = reader.GetDouble(1) });
                    }
                }
                // The first event's running total already includes every event
                // before `since`, so the baseline (the value at `since`) is that
                // total minus the counters of the events at the first timestamp.
                var baseline = eventPoints.Count == 0
                    ? ReadEventCounter(db, target, since, inclusive: false)
                    : eventPoints[0].Value - ReadEventCounter(db, target, eventPoints[0].Timestamp, inclusive: true);
                var now = DateTime.UtcNow;
                series.Points.Add(new MetricPoint { Timestamp = since, Value = baseline });
                series.Points.AddRange(eventPoints);
                series.Points.Add(new MetricPoint { Timestamp = now, Value = eventPoints.Count > 0 ? eventPoints[^1].Value : baseline });
            }
            else
            {
                string sql;
                if (target.Where.Length == 0 && target.Agg is null)
                {
                    // Single un-keyed entity (k3s): one row per tick, no identity.
                    // The bucket value is the aggregate over the ticks in the window.
                    sql =
                        "SELECT " + BucketExpr + " AS bucket, " + InnerAggExpr(target.Column) + "(" + ColumnExpr(target.Column) + ") AS v " +
                        $"FROM {target.Table} WHERE fetched_at >= $since " +
                        "GROUP BY bucket ORDER BY bucket ASC;";
                }
                else if (target.Where.Length == 0)
                {
                    // Cross-entity series (system over hosts, gpu over gpus,
                    // tokens summed over suppliers): per-entity bucket value first
                    // (gauge average / counter last), then the cross-entity
                    // aggregate over those per-entity values — so a SUM is not
                    // multiplied by the number of ticks in the window.
                    sql =
                        "SELECT bucket, " + AggExpr("v", target.Agg) + " AS v FROM (" +
                        "SELECT bucket, " + target.GroupBy + ", " + InnerAggExpr(target.Column) + "(col) AS v FROM (" +
                        $"SELECT {BucketExpr} AS bucket, {target.GroupBy}, {ColumnExpr(target.Column)} AS col FROM {target.Table} WHERE fetched_at >= $since" +
                        $") GROUP BY bucket, {target.GroupBy}" +
                        ") GROUP BY bucket ORDER BY bucket ASC;";
                }
                else
                {
                    // Per-entity series: one point per 5-minute bucket.
                    sql =
                        "SELECT " + BucketExpr + " AS bucket, " + InnerAggExpr(target.Column) + "(" + ColumnExpr(target.Column) + ") AS v " +
                        $"FROM {target.Table} WHERE {target.Where} AND fetched_at >= $since " +
                        "GROUP BY bucket ORDER BY bucket ASC;";
                }
                using var cmd = db.CreateCommand();
                cmd.CommandText = sql;
                AddTargetParams(cmd, target);
                cmd.Parameters.AddWithValue("$since", since.ToUniversalTime().ToString("o"));

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (reader.IsDBNull(1)) continue;
                    series.Points.Add(new MetricPoint
                    {
                        Timestamp = ParseBucketTs(reader.GetString(0)),
                        Value = reader.GetDouble(1),
                    });
                }

                if (target.NullFill)
                {
                    // Grid-fill: one point per 5-minute bucket from the bucket
                    // containing `since` to the current bucket (inclusive).
                    // Buckets the query didn't return are null points — a down
                    // period on a latency series (no success row).
                    var have = new HashSet<DateTime>(series.Points.Select(p => p.Timestamp));
                    var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                    var first = epoch + TimeSpan.FromSeconds(Math.Floor((since.ToUniversalTime() - epoch).TotalSeconds / 300) * 300);
                    var last = epoch + TimeSpan.FromSeconds(Math.Floor((DateTime.UtcNow - epoch).TotalSeconds / 300) * 300);
                    for (var t = first; t <= last; t += TimeSpan.FromMinutes(5))
                    {
                        if (!have.Contains(t))
                        {
                            series.Points.Add(new MetricPoint { Timestamp = t, Value = null });
                        }
                    }
                    series.Points.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// SQL expression that floors a stored tick timestamp to its 5-minute bucket
    /// start, rendered as a UTC string ("YYYY-MM-DD HH:MM:SS").
    /// </summary>
    private const string BucketExpr =
        "strftime('%Y-%m-%d %H:%M:00', fetched_at, '-' || (strftime('%s', fetched_at) % 300) || ' seconds')";

    /// <summary>
    /// Wraps a column expression in parentheses when it is an arithmetic
    /// expression (so "col * 100.0 / NULLIF(...)" aggregates correctly); bare
    /// column names pass through.
    /// </summary>
    private static string ColumnExpr(string column) =>
        column.Contains(' ') ? "(" + column + ")" : column;

    /// <summary>
    /// The per-tick aggregate for a column: cumulative counters keep the window's
    /// last (MAX) value — averaging a running total is meaningless — while gauges
    /// are averaged across the ticks in the window.
    /// </summary>
    private static string InnerAggExpr(string column) =>
        column is "total_tokens" or "reported_tokens" ? "MAX" : "AVG";

    /// <summary>
    /// Parses a bucket-start string (a UTC wall-clock, no offset marker) to a
    /// Utc-kind <see cref="DateTime"/>.
    /// </summary>
    private static DateTime ParseBucketTs(string s) =>
        DateTime.Parse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);

    /// <summary>
    /// The sum of event counters for an identity, strictly before (or, when
    /// <paramref name="inclusive"/>, up to and including) <paramref name="bound"/>.
    /// Anchors the baseline of a cumulative event series.
    /// </summary>
    private static double ReadEventCounter(SqliteConnection db, SeriesTarget target, DateTime bound, bool inclusive)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(SUM(counter), 0) FROM events WHERE " + target.EventWhere + " AND type = $etype AND occurred_at " +
                         (inclusive ? "<= $b" : "< $b") + ";";
        AddEventParams(cmd, target);
        cmd.Parameters.AddWithValue("$etype", target.EventType!);
        cmd.Parameters.AddWithValue("$b", bound.ToUniversalTime().ToString("o"));
        return Convert.ToDouble(cmd.ExecuteScalar() ?? 0d);
    }

    // ------------------------------------------------------------------
    // Prune
    // ------------------------------------------------------------------

    /// <summary>
    /// Removes rows older than <paramref name="cutoff"/> from every table
    /// (hosts, disks, docker-compose-services, kubernetes-services, gpus,
    /// tokens, k3s, events). Returns the total number of rows removed.
    /// </summary>
    public long PruneAll(DateTime cutoff)
    {
        using var db = Connect();
        using var tx = db.BeginTransaction();
        var ts = cutoff.ToUniversalTime().ToString("o");
        long total = 0;
        foreach (var table in new[] { "hosts", "disks", "\"docker-compose-services\"", "\"kubernetes-services\"", "gpus", "tokens", "k3s", "events", "health" })
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"DELETE FROM {table} WHERE fetched_at < $t;";
            if (table == "events")
            {
                cmd.CommandText = "DELETE FROM events WHERE occurred_at < $t;";
            }
            cmd.Parameters.AddWithValue("$t", ts);
            total += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return total;
    }

    // ------------------------------------------------------------------
    // Series-name → target resolver
    // ------------------------------------------------------------------

    private const string Sum = "sum";
    private const string Avg = "avg";
    private const string Max = "max";

    /// <summary>
    /// The resolved backing of a frontend series name: either a bucketed table
    /// query (Table/Column/Where/GroupBy/Agg) or a cumulative event query
    /// (EventWhere/EventType). Frontend ids are bare (host = display name, k8s =
    /// workload name, docker = container name, "gpu", "k3s"); the resolver maps
    /// them onto the normalized identity columns directly.
    /// </summary>
    private struct SeriesTarget
    {
        public string Table;
        public string Column;
        /// <summary>Identity WHERE fragment ("host = $a AND mount = $b") or "" (no identity filter).</summary>
        public string Where;
        /// <summary>Identity parameter names in order of appearance in <see cref="Where"/>.</summary>
        public string[] ParamNames;
        /// <summary>Identity parameter values, parallel to <see cref="ParamNames"/>.</summary>
        public string[] ParamValues;
        /// <summary>Identity column for the cross-entity GROUP BY, or "" for a single entity.</summary>
        public string GroupBy;
        /// <summary>Cross-entity SQL aggregate ("sum"/"avg"/"max"), or null for a plain per-entity value.</summary>
        public string? Agg;
        /// <summary>Event identity WHERE fragment (for cumulative event series), or "" for table series.</summary>
        public string EventWhere;
        /// <summary>Event type filter (for cumulative event series), or null for table series.</summary>
        public string? EventType;
        /// <summary>
        /// Grid-fill the 5-minute buckets between `since` and now with null
        /// points where the table has no row (probe failure / down period).
        /// Set only for latency series — every other series keeps the
        /// connect-across-gaps behavior.
        /// </summary>
        public bool NullFill;
    }

    private static void AddTargetParams(SqliteCommand cmd, SeriesTarget t)
    {
        for (var i = 0; i < t.ParamNames.Length; i++)
        {
            cmd.Parameters.AddWithValue(t.ParamNames[i], t.ParamValues[i]);
        }
    }

    private static void AddEventParams(SqliteCommand cmd, SeriesTarget t)
    {
        for (var i = 0; i < t.ParamNames.Length; i++)
        {
            cmd.Parameters.AddWithValue(t.ParamNames[i], t.ParamValues[i]);
        }
    }

    /// <summary>
    /// Maps a frontend series name to the table/column/identity that backs it.
    /// Returns false when the name is unknown. Service-shaped ids (cpu/ram/
    /// restarts/replicas) are disambiguated by probing the DB on the identity
    /// columns: k8s workloads first, then docker containers, then host fallback.
    /// </summary>
    private bool TryResolveSeries(SqliteConnection db, string name, out SeriesTarget target)
    {
        target = default;

        // ---- system aggregates (cluster-wide, computed from per-host rows) ----
        if (name == "system:cpu")
        {
            // Cluster CPU % = avg of each host's CPU %.
            target = TableTarget("hosts", "cpu_utilization", groupBy: "host", agg: Avg);
            return true;
        }
        if (name == "system:cpuCores")
        {
            // Cluster cores in use = sum of each host's cores.
            target = TableTarget("hosts", "cpu_cores", groupBy: "host", agg: Sum);
            return true;
        }
        if (name == "system:ram")
        {
            // Cluster RAM (GiB) = sum of each host's used bytes, converted to
            // GiB — the frontend formats it with FMT.gib.
            target = TableTarget("hosts", "ram_used_bytes / 1073741824.0", groupBy: "host", agg: Sum);
            return true;
        }
        if (name == "system:cpuTotal")
        {
            // Cluster total cores = sum of each host's total core count.
            target = TableTarget("hosts", "cpu_total_cores", groupBy: "host", agg: Sum);
            return true;
        }
        if (name == "system:ramTotal")
        {
            // Cluster total RAM (GiB) = sum of each host's total bytes, converted
            // to GiB — the frontend formats it with FMT.gib.
            target = TableTarget("hosts", "ram_total_bytes / 1073741824.0", groupBy: "host", agg: Sum);
            return true;
        }
        if (name == "system:gpuUtil")
        {
            target = TableTarget("gpus", "utilization", groupBy: "host, gpu", agg: Max);
            return true;
        }
        if (name == "system:tokens")
        {
            // Total tokens = sum of each supplier's latest cumulative total
            // (per-supplier bucket MAX, then SUM across suppliers).
            target = TableTarget("tokens", "total_tokens", groupBy: "name", agg: Sum);
            return true;
        }
        if (name.StartsWith("system:cpuByHost:", StringComparison.Ordinal))
        {
            target = TableTarget("hosts", "cpu_cores", "host = $a", "$a", name["system:cpuByHost:".Length..]);
            return true;
        }
        if (name.StartsWith("system:cpuTotalByHost:", StringComparison.Ordinal))
        {
            target = TableTarget("hosts", "cpu_total_cores", "host = $a", "$a", name["system:cpuTotalByHost:".Length..]);
            return true;
        }
        if (name.StartsWith("system:ramByHost:", StringComparison.Ordinal))
        {
            target = TableTarget("hosts", "ram_used_bytes", "host = $a", "$a", name["system:ramByHost:".Length..]);
            return true;
        }
        if (name.StartsWith("system:ramTotalByHost:", StringComparison.Ordinal))
        {
            target = TableTarget("hosts", "ram_total_bytes", "host = $a", "$a", name["system:ramTotalByHost:".Length..]);
            return true;
        }

        // ---- gpu (series names have no host prefix; aggregate across all GPUs) ----
        if (name.StartsWith("gpu:", StringComparison.Ordinal))
        {
            var metric = name["gpu:".Length..];
            switch (metric)
            {
                case "util":
                    target = TableTarget("gpus", "utilization", groupBy: "host, gpu", agg: Max);
                    return true;
                // The frontend charts VRAM as a percentage (used/total*100), so the
                // resolver computes it here rather than exposing raw bytes.
                case "vram":
                    target = TableTarget("gpus", "vram_used_bytes * 100.0 / NULLIF(vram_total_bytes, 0)", groupBy: "host, gpu", agg: Max);
                    return true;
                case "temp":
                    target = TableTarget("gpus", "temperature", groupBy: "host, gpu", agg: Max);
                    return true;
                case "power":
                    target = TableTarget("gpus", "power_watts", groupBy: "host, gpu", agg: Max);
                    return true;
            }
        }

        // ---- k3s cluster (not keyed; one row per tick) ----
        if (name.StartsWith("k3s:", StringComparison.Ordinal))
        {
            var metric = name["k3s:".Length..];
            switch (metric)
            {
                case "nodes": target = TableTarget("k3s", "ready_node_count"); return true;
                case "pods": target = TableTarget("k3s", "pod_count"); return true;
                case "etcdSnapshot": target = TableTarget("k3s", "etcd_snapshot_seconds"); return true;
                case "certDays": target = TableTarget("k3s", "cert_days"); return true;
            }
        }

        // ---- per-id series: "<id>:<metric>" ----
        var firstColon = name.IndexOf(':');
        if (firstColon > 0)
        {
            var id = name[..firstColon];
            var metric = name[(firstColon + 1)..];

            // Per-mount disk series: "<host>:disk<mp>" / "<host>:diskUsed<mp>" /
            // "<host>:diskTotal<mp>". The disks table is keyed (host, mount).
            if (metric.StartsWith("disk", StringComparison.Ordinal))
            {
                var prefix = metric.StartsWith("diskUsed", StringComparison.Ordinal) ? "diskUsed"
                    : metric.StartsWith("diskTotal", StringComparison.Ordinal) ? "diskTotal" : "disk";
                var mp = metric.Length == prefix.Length ? "/" : metric[(prefix.Length + 1)..];
                var column = prefix == "diskUsed" ? "used_bytes" : prefix == "diskTotal" ? "total_bytes" : "used_bytes * 100.0 / NULLIF(total_bytes, 0)";
                target = TableTarget("disks", column, "host = $a AND mount = $b", "$a", id, "$b", mp);
                return true;
            }

            // Token suppliers: the tokens table is keyed by the supplier's
            // container name, which is the frontend id. total_tokens is a
            // cumulative counter (bucketed as MAX at read time).
            if (metric == "tokens")
            {
                target = TableTarget("tokens", "total_tokens", "name = $a", "$a", id);
                return true;
            }

            // Latency (health probe round-trip, ms). Lives in the health table
            // keyed by the probe identity — not the service tables — so it gets
            // its own branch. NullFill: a bucket without a success row is a
            // down period; the frontend breaks the line and bands it.
            if (metric == "latency")
            {
                if (K8sExists(db, id))
                {
                    target = TableTarget("health", "latency_ms", "kind = 'k8s' AND entity = $a", "$a", id);
                    target.NullFill = true;
                    return true;
                }
                if (DockerExists(db, id))
                {
                    // Same disambiguation as DockerTarget, but the health
                    // identity columns are (kind, host, entity).
                    var plus = id.IndexOf('+');
                    if (plus > 0)
                    {
                        target = TableTarget("health", "latency_ms", "kind = 'docker' AND host = $a AND entity = $b", "$a", id[..plus], "$b", id[(plus + 1)..]);
                    }
                    else
                    {
                        target = TableTarget("health", "latency_ms", "kind = 'docker' AND entity = $a", "$a", id);
                    }
                    target.NullFill = true;
                    return true;
                }
                return false;
            }

            // Service-shaped series (k8s + docker). The frontend id is the bare
            // name; disambiguate by probing the DB on the identity columns —
            // k8s workloads first, then docker containers, then host fallback.
            if (metric is "cpu" or "ram" or "restarts" or "replicas" or "fsRead" or "fsWrite")
            {
                if (metric == "replicas")
                {
                    // k8s only.
                    if (K8sExists(db, id))
                    {
                        target = TableTarget("\"kubernetes-services\"", "replicas_ready", "workload = $a", "$a", id);
                        return true;
                    }
                    return false;
                }

                // Stored column for cpu / ram / fsRead / fsWrite.
                var column = metric switch
                {
                    "cpu" => "cpu_utilization",
                    "ram" => "ram_utilization",
                    "fsRead" => "fs_read_bytes",
                    _ => "fs_write_bytes",
                };

                // cpu / ram / restarts / fsRead / fsWrite: prefer k8s, then docker.
                if (K8sExists(db, id))
                {
                    if (metric == "restarts")
                    {
                        // k8s restarts are not stored; the series is the
                        // cumulative sum of 'restart' events for this workload.
                        target = EventTarget("kind = 'k8s' AND entity = $a", new[] { "$a", id }, "restart");
                        return true;
                    }
                    target = TableTarget("\"kubernetes-services\"", column, "workload = $a", "$a", id);
                    return true;
                }
                if (DockerExists(db, id))
                {
                    if (metric == "restarts")
                    {
                        // Docker restarts are not stored; the series is the
                        // cumulative sum of 'recreate' events for this container.
                        var (eWhere, eParams) = DockerEventWhere(id);
                        target = EventTarget(eWhere, eParams, "recreate");
                        return true;
                    }
                    var (dWhere, dParams) = DockerTarget(id);
                    target = TableTarget("\"docker-compose-services\"", column, dWhere, dParams);
                    return true;
                }
                // restarts and fsRead / fsWrite are service-only — no host fallback.
                if (metric is "restarts" or "fsRead" or "fsWrite")
                {
                    return false;
                }
                // cpu / ram fall through to the host branch below.
            }

            // Host cpu/ram (percentage) — only reached when the id is not a known
            // service (above) and the metric is a bare cpu/ram.
            if (metric == "cpu" || metric == "ram")
            {
                target = TableTarget("hosts",
                    metric == "cpu" ? "cpu_utilization" : "ram_used_bytes * 100.0 / NULLIF(ram_total_bytes, 0)",
                    "host = $a", "$a", id);
                return true;
            }
        }

        return false;
    }

    // ---- target builders ----

    private static SeriesTarget TableTarget(string table, string column, string where = "", params string[] kv)
    {
        var names = new string[kv.Length / 2];
        var values = new string[kv.Length / 2];
        for (var i = 0; i < kv.Length; i += 2)
        {
            names[i / 2] = kv[i];
            values[i / 2] = kv[i + 1];
        }
        return new SeriesTarget
        {
            Table = table,
            Column = column,
            Where = where,
            ParamNames = names,
            ParamValues = values,
            GroupBy = "",
            Agg = null,
            EventWhere = "",
            EventType = null,
        };
    }

    private static SeriesTarget TableTarget(string table, string column, string groupBy, string agg)
    {
        return new SeriesTarget
        {
            Table = table,
            Column = column,
            Where = "",
            ParamNames = System.Array.Empty<string>(),
            ParamValues = System.Array.Empty<string>(),
            GroupBy = groupBy,
            Agg = agg,
            EventWhere = "",
            EventType = null,
        };
    }

    private static SeriesTarget EventTarget(string where, string[] kv, string eventType)
    {
        var names = new string[kv.Length / 2];
        var values = new string[kv.Length / 2];
        for (var i = 0; i < kv.Length; i += 2)
        {
            names[i / 2] = kv[i];
            values[i / 2] = kv[i + 1];
        }
        return new SeriesTarget
        {
            Table = "",
            Column = "",
            Where = "",
            ParamNames = names,
            ParamValues = values,
            GroupBy = "",
            Agg = null,
            EventWhere = where,
            EventType = eventType,
        };
    }

    // ---- identity lookups (probe the DB for the table that holds an id) ----

    /// <summary>
    /// True when a k8s workload with the given bare name exists. Exact match on
    /// the workload identity column (no LIKE/escape). Workload names are assumed
    /// unique across namespaces (the frontend id is the bare name).
    /// </summary>
    private static bool K8sExists(SqliteConnection db, string bareName)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM \"kubernetes-services\" WHERE workload = $p LIMIT 1;";
        cmd.Parameters.AddWithValue("$p", bareName);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>
    /// True when a docker container with the given id exists. The id is the bare
    /// container name when unique, or "instance+name" when the same name runs on
    /// more than one host. Exact match on the identity columns.
    /// </summary>
    private static bool DockerExists(SqliteConnection db, string id)
    {
        using var cmd = db.CreateCommand();
        var plus = id.IndexOf('+');
        if (plus > 0)
        {
            cmd.CommandText = "SELECT 1 FROM \"docker-compose-services\" WHERE host = $a AND container = $b LIMIT 1;";
            cmd.Parameters.AddWithValue("$a", id[..plus]);
            cmd.Parameters.AddWithValue("$b", id[(plus + 1)..]);
        }
        else
        {
            cmd.CommandText = "SELECT 1 FROM \"docker-compose-services\" WHERE container = $p LIMIT 1;";
            cmd.Parameters.AddWithValue("$p", id);
        }
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>
    /// The WHERE clause + interleaved (name, value) kv pairs selecting a docker
    /// service id's rows. The id is the bare container name when unique, or
    /// "instance+name" when disambiguated by host.
    /// </summary>
    private static (string where, string[] kv) DockerTarget(string id)
    {
        var plus = id.IndexOf('+');
        if (plus > 0)
        {
            // Disambiguated: "instance+name" → exact (host, container).
            return ("host = $a AND container = $b", new[] { "$a", id[..plus], "$b", id[(plus + 1)..] });
        }
        return ("container = $a", new[] { "$a", id });
    }

    /// <summary>
    /// The events-table identity WHERE for a docker service id (parallel to
    /// <see cref="DockerTarget"/>). Returns interleaved (name, value) kv pairs.
    /// </summary>
    private static (string where, string[] kv) DockerEventWhere(string id)
    {
        var plus = id.IndexOf('+');
        if (plus > 0)
        {
            return ("kind = 'docker' AND entity = $a AND host = $b", new[] { "$a", id[(plus + 1)..], "$b", id[..plus] });
        }
        return ("kind = 'docker' AND entity = $a", new[] { "$a", id });
    }

    private static string AggExpr(string column, string? agg) => agg is null ? column : $"{agg}({column})";

    private static string diskKey(string a, string b) => a + ":" + b;

    // ---- row readers ----

    /// <summary>Box a nullable value for a parameter: the value, or DBNull.</summary>
    private static object Val<T>(T? v) where T : struct => v.HasValue ? (object)v.Value : DBNull.Value;

    private static DateTime ParseTs(SqliteDataReader r, int i) => DateTime.Parse(r.GetString(i), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
    private static double? ReadD(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
    private static int? ReadI(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);

    private static HostRow ReadHostRow(SqliteDataReader r) => new()
    {
        Host = r.GetString(0),
        FetchedAt = ParseTs(r, 1),
        CpuUtilization = ReadD(r, 2),
        CpuCores = ReadD(r, 3),
        CpuTotalCores = ReadD(r, 4),
        RamTotalBytes = ReadD(r, 5),
        RamUsedBytes = ReadD(r, 6),
    };

    private static DiskRow ReadDiskRow(SqliteDataReader r) => new()
    {
        Host = r.GetString(0),
        Mount = r.GetString(1),
        FetchedAt = ParseTs(r, 2),
        TotalBytes = ReadD(r, 3),
        UsedBytes = ReadD(r, 4),
    };

    private static DockerServiceRow ReadDockerRow(SqliteDataReader r) => new()
    {
        Host = r.GetString(0),
        Container = r.GetString(1),
        FetchedAt = ParseTs(r, 2),
        CpuUtilization = ReadD(r, 3),
        RamUtilization = ReadD(r, 4),
        FsReadBytes = ReadD(r, 5),
        FsWriteBytes = ReadD(r, 6),
    };

    private static K8sServiceRow ReadK8sRow(SqliteDataReader r) => new()
    {
        Namespace = r.GetString(0),
        Workload = r.GetString(1),
        FetchedAt = ParseTs(r, 2),
        ReplicasDesired = ReadI(r, 3),
        ReplicasReady = ReadI(r, 4),
        CpuUtilization = ReadD(r, 5),
        RamUtilization = ReadD(r, 6),
        FsReadBytes = ReadD(r, 7),
        FsWriteBytes = ReadD(r, 8),
    };

    private static GpuRow ReadGpuRow(SqliteDataReader r) => new()
    {
        Host = r.GetString(0),
        Gpu = r.GetString(1),
        FetchedAt = ParseTs(r, 2),
        Utilization = ReadD(r, 3),
        VramTotalBytes = ReadD(r, 4),
        VramUsedBytes = ReadD(r, 5),
        Temperature = ReadD(r, 6),
        PowerWatts = ReadD(r, 7),
    };

    private static TokenRow ReadTokenRow(SqliteDataReader r) => new()
    {
        Name = r.GetString(0),
        FetchedAt = ParseTs(r, 1),
        TotalTokens = ReadD(r, 2),
        ReportedTokens = ReadD(r, 3),
    };

    private static List<T> QueryRows<T>(SqliteConnection db, string sql, Func<SqliteDataReader, T> map)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var list = new List<T>();
        while (reader.Read())
        {
            list.Add(map(reader));
        }
        return list;
    }
}

/// <summary>
/// The latest bucketed row per identity from every table, plus recent events.
/// Dictionary keys are "a:b" identity strings (host:mount, host:container,
/// namespace:workload, host:gpu).
/// </summary>
public sealed class LatestData
{
    public Dictionary<string, HostRow> Hosts { get; set; } = new();
    public Dictionary<string, DiskRow> Disks { get; set; } = new();
    public Dictionary<string, DockerServiceRow> DockerServices { get; set; } = new();
    public Dictionary<string, K8sServiceRow> K8sServices { get; set; } = new();
    public Dictionary<string, GpuRow> Gpus { get; set; } = new();
    public Dictionary<string, TokenRow> Tokens { get; set; } = new();
    public K3sRow? K3s { get; set; }
    /// <summary>Events within the request window (grace + restart/scale cells).</summary>
    public List<EventRow> Events { get; set; } = new();
    /// <summary>
    /// Latest successful health probe per identity (key "entity:kind:host" →
    /// latest row: timestamp + latency). The Reader decides "down" from a
    /// stale/absent heartbeat.
    /// </summary>
    public Dictionary<string, HealthLatest> Health { get; set; } = new();
}
