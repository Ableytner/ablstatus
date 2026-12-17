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
    /// in a single transaction (one commit total). Rows are keyed by
    /// (name, fetched_at) so a re-fetch of the same 5-minute window overwrites
    /// the same row instead of appending a duplicate.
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
                "INSERT INTO hosts (name, fetched_at, cpu_utilization, cpu_cores, cpu_total_cores, ram_total_bytes, ram_used_bytes, disk_total_bytes, disk_used_bytes) " +
                "VALUES ($n, $t, $cpu, $cores, $coresTotal, $ramTotal, $ramUsed, $diskTotal, $diskUsed) " +
                "ON CONFLICT(name, fetched_at) DO UPDATE SET " +
                "cpu_utilization = excluded.cpu_utilization, cpu_cores = excluded.cpu_cores, cpu_total_cores = excluded.cpu_total_cores, " +
                "ram_total_bytes = excluded.ram_total_bytes, ram_used_bytes = excluded.ram_used_bytes, " +
                "disk_total_bytes = excluded.disk_total_bytes, disk_used_bytes = excluded.disk_used_bytes;";
            cmd.Parameters.AddWithValue("$n", h.Name);
            cmd.Parameters.AddWithValue("$t", h.FetchedAt.ToUniversalTime().ToString("o"));
            cmd.Parameters.AddWithValue("$cpu", Val(h.CpuUtilization));
            cmd.Parameters.AddWithValue("$cores", Val(h.CpuCores));
            cmd.Parameters.AddWithValue("$coresTotal", Val(h.CpuTotalCores));
            cmd.Parameters.AddWithValue("$ramTotal", Val(h.RamTotalBytes));
            cmd.Parameters.AddWithValue("$ramUsed", Val(h.RamUsedBytes));
            cmd.Parameters.AddWithValue("$diskTotal", Val(h.DiskTotalBytes));
            cmd.Parameters.AddWithValue("$diskUsed", Val(h.DiskUsedBytes));
            cmd.ExecuteNonQuery();
        }

        foreach (var d in data.Disks)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO disks (name, fetched_at, total_bytes, used_bytes) " +
                "VALUES ($n, $t, $total, $used) " +
                "ON CONFLICT(name, fetched_at) DO UPDATE SET total_bytes = excluded.total_bytes, used_bytes = excluded.used_bytes;";
            cmd.Parameters.AddWithValue("$n", d.Name);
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
                "INSERT INTO \"docker-compose-services\" (name, fetched_at, cpu_utilization, ram_utilization) " +
                "VALUES ($n, $t, $cpu, $ram) " +
                "ON CONFLICT(name, fetched_at) DO UPDATE SET cpu_utilization = excluded.cpu_utilization, ram_utilization = excluded.ram_utilization;";
            cmd.Parameters.AddWithValue("$n", d.Name);
            cmd.Parameters.AddWithValue("$t", d.FetchedAt.ToUniversalTime().ToString("o"));
            cmd.Parameters.AddWithValue("$cpu", Val(d.CpuUtilization));
            cmd.Parameters.AddWithValue("$ram", Val(d.RamUtilization));
            cmd.ExecuteNonQuery();
        }

        foreach (var k in data.K8sServices)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO \"kubernetes-services\" (name, fetched_at, replicas_desired, replicas_ready, cpu_utilization, ram_utilization, restarts_total) " +
                "VALUES ($n, $t, $desired, $ready, $cpu, $ram, $restarts) " +
                "ON CONFLICT(name, fetched_at) DO UPDATE SET replicas_desired = excluded.replicas_desired, replicas_ready = excluded.replicas_ready, " +
                "cpu_utilization = excluded.cpu_utilization, ram_utilization = excluded.ram_utilization, restarts_total = excluded.restarts_total;";
            cmd.Parameters.AddWithValue("$n", k.Name);
            cmd.Parameters.AddWithValue("$t", k.FetchedAt.ToUniversalTime().ToString("o"));
            cmd.Parameters.AddWithValue("$desired", Val(k.ReplicasDesired));
            cmd.Parameters.AddWithValue("$ready", Val(k.ReplicasReady));
            cmd.Parameters.AddWithValue("$cpu", Val(k.CpuUtilization));
            cmd.Parameters.AddWithValue("$ram", Val(k.RamUtilization));
            cmd.Parameters.AddWithValue("$restarts", Val(k.RestartsTotal));
            cmd.ExecuteNonQuery();
        }

        foreach (var g in data.Gpus)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO gpus (name, fetched_at, utilization, vram_total_bytes, vram_used_bytes, temperature, power_watts) " +
                "VALUES ($n, $t, $u, $vramTotal, $vramUsed, $temp, $power) " +
                "ON CONFLICT(name, fetched_at) DO UPDATE SET utilization = excluded.utilization, vram_total_bytes = excluded.vram_total_bytes, " +
                "vram_used_bytes = excluded.vram_used_bytes, temperature = excluded.temperature, power_watts = excluded.power_watts;";
            cmd.Parameters.AddWithValue("$n", g.Name);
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
                "VALUES ($n, $t, $total, $reported) " +
                "ON CONFLICT(name, fetched_at) DO UPDATE SET total_tokens = excluded.total_tokens, reported_tokens = excluded.reported_tokens;";
            cmd.Parameters.AddWithValue("$n", t.Name);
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
            // INSERT OR IGNORE: the PK (name, occurred_at, type) makes a
            // re-emitted event a no-op, so ticks are idempotent.
            cmd.CommandText =
                "INSERT OR IGNORE INTO events (name, occurred_at, type, counter) VALUES ($n, $t, $type, $counter);";
            cmd.Parameters.AddWithValue("$n", e.Name);
            cmd.Parameters.AddWithValue("$t", e.OccurredAt.ToUniversalTime().ToString("o"));
            cmd.Parameters.AddWithValue("$type", e.Type);
            cmd.Parameters.AddWithValue("$counter", e.Counter);
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    // ------------------------------------------------------------------
    // Read: latest rows (for the SnapshotReader)
    // ------------------------------------------------------------------

    /// <summary>
    /// Reads the latest tick row per name from every table, plus all events
    /// within the last <paramref name="eventWindow"/> (for the 1h grace and the
    /// restart/scale cells). Returns an empty <see cref="LatestData"/> when
    /// nothing has been persisted yet.
    /// </summary>
    public LatestData ReadLatest(TimeSpan eventWindow)
    {
        var result = new LatestData();
        using var db = Connect();

        // Latest tick row per name (rn = 1), so an entity missing from the
        // newest tick still shows its last known values.
        foreach (var h in QueryRows<HostRow>(db,
                "SELECT name, fetched_at, cpu_utilization, cpu_cores, cpu_total_cores, ram_total_bytes, ram_used_bytes, disk_total_bytes, disk_used_bytes FROM (SELECT *, ROW_NUMBER() OVER (PARTITION BY name ORDER BY fetched_at DESC) rn FROM hosts) WHERE rn = 1;",
                ReadHostRow))
        {
            result.Hosts[h.Name] = h;
        }
        foreach (var d in QueryRows<DiskRow>(db,
                "SELECT name, fetched_at, total_bytes, used_bytes FROM (SELECT *, ROW_NUMBER() OVER (PARTITION BY name ORDER BY fetched_at DESC) rn FROM disks) WHERE rn = 1;",
                ReadDiskRow))
        {
            result.Disks[d.Name] = d;
        }
        foreach (var d in QueryRows<DockerServiceRow>(db,
                "SELECT name, fetched_at, cpu_utilization, ram_utilization FROM (SELECT *, ROW_NUMBER() OVER (PARTITION BY name ORDER BY fetched_at DESC) rn FROM \"docker-compose-services\") WHERE rn = 1;",
                ReadDockerRow))
        {
            result.DockerServices[d.Name] = d;
        }
        foreach (var k in QueryRows<K8sServiceRow>(db,
                "SELECT name, fetched_at, replicas_desired, replicas_ready, cpu_utilization, ram_utilization, restarts_total FROM (SELECT *, ROW_NUMBER() OVER (PARTITION BY name ORDER BY fetched_at DESC) rn FROM \"kubernetes-services\") WHERE rn = 1;",
                ReadK8sRow))
        {
            result.K8sServices[k.Name] = k;
        }
        foreach (var g in QueryRows<GpuRow>(db,
                "SELECT name, fetched_at, utilization, vram_total_bytes, vram_used_bytes, temperature, power_watts FROM (SELECT *, ROW_NUMBER() OVER (PARTITION BY name ORDER BY fetched_at DESC) rn FROM gpus) WHERE rn = 1;",
                ReadGpuRow))
        {
            result.Gpus[g.Name] = g;
        }
        foreach (var t in QueryRows<TokenRow>(db,
                "SELECT name, fetched_at, total_tokens, reported_tokens FROM (SELECT *, ROW_NUMBER() OVER (PARTITION BY name ORDER BY fetched_at DESC) rn FROM tokens) WHERE rn = 1;",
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

        var cutoff = DateTime.UtcNow - eventWindow;
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT name, occurred_at, type, counter FROM events WHERE occurred_at >= $t ORDER BY occurred_at ASC;";
            cmd.Parameters.AddWithValue("$t", cutoff.ToUniversalTime().ToString("o"));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Events.Add(new EventRow
                {
                    Name = reader.GetString(0),
                    OccurredAt = ParseTs(reader, 1),
                    Type = reader.GetString(2),
                    Counter = reader.GetInt32(3),
                });
            }
        }

        return result;
    }

    /// <summary>
    /// Returns the counter of the most recent 'scale' event for the given k8s
    /// name, or null if there is none. The collector uses this as the scale
    /// baseline (§7.2): a new spec differing from the last scale counter emits a
    /// scale event.
    /// </summary>
    public int? ReadLastScaleCounter(string name)
    {
        using var db = Connect();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT counter FROM events WHERE name = $n AND type = 'scale' ORDER BY occurred_at DESC LIMIT 1;";
        cmd.Parameters.AddWithValue("$n", name);
        return cmd.ExecuteScalar() is int c ? c : null;
    }

    // ------------------------------------------------------------------
    // Read: historical series (for /series)
    // ------------------------------------------------------------------

    /// <summary>
    /// Reads the points for the given series names within [since, now], one
    /// <see cref="Series"/> per requested name (in request order). Unknown names
    /// yield an empty series. Ticks are bucketed into 5-minute windows at read
    /// time: gauge columns are averaged across the ticks in a window, cumulative
    /// counters (k8s restarts_total, token totals) take the window's last value.
    /// Each point is one 5-minute bucket, so the caller's Downsample is a no-op
    /// for the default 5m step.
    /// </summary>
    public List<Series> ReadSeries(IReadOnlyList<string> names, DateTime since)
    {
        var result = new List<Series>();
        using var db = Connect();

        foreach (var name in names)
        {
            var series = new Series { Name = name, Points = new List<MetricPoint>() };
            result.Add(series);

            if (!TryResolveSeries(db, name, out var table, out var column, out var key, out var agg, out var eventType))
            {
                continue;
            }

            string sql;
            if (eventType is not null)
            {
                // Cumulative event series (e.g. docker restarts): a step line of
                // the running total of counters for this key. A baseline point at
                // `since` and a hold point at `now` bracket the in-range events.
                // $since limits which event points are shown, not what is summed.
                sql = "SELECT e.occurred_at, " +
                      "(SELECT SUM(e2.counter) FROM events e2 WHERE e2.name = e.name AND e2.type = e.type AND e2.occurred_at <= e.occurred_at) AS v " +
                      "FROM events e WHERE e.name = $key AND e.type = $etype AND e.occurred_at >= $since ORDER BY e.occurred_at ASC;";
            }
            else if (key is null && agg is null)
            {
                // Single un-keyed entity (k3s): one row per tick, no name column.
                // The bucket value is the aggregate over the ticks in the window.
                sql =
                    "SELECT " + BucketExpr + " AS bucket, " + InnerAggExpr(column) + "(" + column + ") AS v " +
                    $"FROM {table} WHERE fetched_at >= $since " +
                    "GROUP BY bucket ORDER BY bucket ASC;";
            }
            else if (key is null)
            {
                // Cross-entity series (system/gpu over hosts/gpus): per-entity
                // bucket value first (gauge average / counter last), then the
                // cross-entity aggregate over those per-entity values — so a SUM
                // is not multiplied by the number of ticks in the window.
                sql =
                    "SELECT bucket, " + AggExpr("v", agg) + " AS v FROM (" +
                    "SELECT bucket, name, " + InnerAggExpr(column) + "(col) AS v FROM (" +
                    $"SELECT {BucketExpr} AS bucket, name, {column} AS col FROM {table} WHERE fetched_at >= $since" +
                    ") GROUP BY bucket, name" +
                    ") GROUP BY bucket ORDER BY bucket ASC;";
            }
            else
            {
                // Per-entity series: one point per 5-minute bucket.
                sql =
                    "SELECT " + BucketExpr + " AS bucket, " + InnerAggExpr(column) + "(" + column + ") AS v " +
                    $"FROM {table} WHERE name = $key AND fetched_at >= $since " +
                    "GROUP BY bucket ORDER BY bucket ASC;";
            }
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            if (key is not null)
            {
                cmd.Parameters.AddWithValue("$key", key);
            }
            if (eventType is not null)
            {
                cmd.Parameters.AddWithValue("$etype", eventType);
            }
            cmd.Parameters.AddWithValue("$since", since.ToUniversalTime().ToString("o"));

            if (eventType is not null)
            {
                // The first event's running total already includes every restart
                // before `since`, so the baseline (the value at `since`) is that
                // total minus the counters of the events at the first timestamp.
                var eventPoints = new List<MetricPoint>();
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (reader.IsDBNull(1)) continue;
                        eventPoints.Add(new MetricPoint { Timestamp = ParseTs(reader, 0), Value = reader.GetDouble(1) });
                    }
                }
                var baseline = eventPoints.Count == 0
                    ? ReadEventCounter(db, key!, eventType!, since, inclusive: false)
                    : eventPoints[0].Value - ReadEventCounter(db, key!, eventType!, eventPoints[0].Timestamp, inclusive: true);
                var now = DateTime.UtcNow;
                series.Points.Add(new MetricPoint { Timestamp = since, Value = baseline });
                series.Points.AddRange(eventPoints);
                series.Points.Add(new MetricPoint { Timestamp = now, Value = eventPoints.Count > 0 ? eventPoints[^1].Value : baseline });
            }
            else
            {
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
    /// The per-tick aggregate for a column: cumulative counters keep the window's
    /// last (MAX) value — averaging a running total is meaningless — while gauges
    /// are averaged across the ticks in the window.
    /// </summary>
    private static string InnerAggExpr(string column) =>
        column is "restarts_total" or "total_tokens" or "reported_tokens" ? "MAX" : "AVG";

    /// <summary>
    /// Parses a bucket-start string (a UTC wall-clock, no offset marker) to a
    /// Utc-kind <see cref="DateTime"/>.
    /// </summary>
    private static DateTime ParseBucketTs(string s) =>
        DateTime.Parse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);

    /// <summary>
    /// The sum of event counters for a key+type, strictly before (or, when
    /// <paramref name="inclusive"/>, up to and including) <paramref name="bound"/>.
    /// Anchors the baseline of a cumulative event series (docker restarts).
    /// </summary>
    private static double ReadEventCounter(SqliteConnection db, string key, string eventType, DateTime bound, bool inclusive)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(SUM(counter), 0) FROM events WHERE name = $key AND type = $etype AND occurred_at " +
                         (inclusive ? "<= $b" : "< $b") + ";";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$etype", eventType);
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
        foreach (var table in new[] { "hosts", "disks", "\"docker-compose-services\"", "\"kubernetes-services\"", "gpus", "tokens", "k3s", "events" })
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
    // Series-name → (table, column, key, aggregate) resolver
    // ------------------------------------------------------------------

    private const string Sum = "sum";
    private const string Avg = "avg";
    private const string Max = "max";

    /// <summary>
    /// Maps a frontend series name to the bucketed table/column that backs it.
    /// The frontend requests series by <em>bare</em> id (host = display name,
    /// k8s = workload name, docker = container name, "gpu", "k3s"), but the DB
    /// keys are prefixed (k8s "namespace:name", docker "hostname:name"); for an
    /// ambiguous service id this resolver probes the DB for the table that holds
    /// a row. <paramref name="key"/> is the row name to filter on (null =
    /// aggregate across all rows). <paramref name="agg"/> is the SQL aggregate
    /// applied per bucket ("sum"/"avg"/"max"), or null for a single column value.
    /// </summary>
    private bool TryResolveSeries(SqliteConnection db, string name, out string table, out string column, out string? key, out string? agg, out string? eventType)
    {
        table = "";
        column = "";
        key = null;
        agg = null;
        eventType = null;

        // ---- system aggregates (cluster-wide, computed from per-host rows) ----
        if (name == "system:cpu")
        {
            // Cluster CPU % = avg of each host's CPU %.
            table = "hosts"; column = "cpu_utilization"; agg = Avg; return true;
        }
        if (name == "system:cpuCores")
        {
            // Cluster cores in use = sum of each host's cores.
            table = "hosts"; column = "cpu_cores"; agg = Sum; return true;
        }
        if (name == "system:ram")
        {
            // Cluster RAM (GiB) = sum of each host's used bytes, converted to
            // GiB — the frontend formats it with FMT.gib.
            table = "hosts"; column = "ram_used_bytes / 1073741824.0"; agg = Sum; return true;
        }
        if (name == "system:gpuUtil")
        {
            table = "gpus"; column = "utilization"; agg = Max; return true;
        }
        if (name == "system:llamacppTokens")
        {
            table = "tokens"; column = "total_tokens"; key = "llamacpp"; return true;
        }
        if (name.StartsWith("system:cpuByHost:", StringComparison.Ordinal))
        {
            table = "hosts"; column = "cpu_cores"; key = name["system:cpuByHost:".Length..]; return true;
        }
        if (name.StartsWith("system:cpuTotalByHost:", StringComparison.Ordinal))
        {
            table = "hosts"; column = "cpu_total_cores"; key = name["system:cpuTotalByHost:".Length..]; return true;
        }
        if (name.StartsWith("system:ramByHost:", StringComparison.Ordinal))
        {
            table = "hosts"; column = "ram_used_bytes"; key = name["system:ramByHost:".Length..]; return true;
        }
        if (name.StartsWith("system:ramTotalByHost:", StringComparison.Ordinal))
        {
            table = "hosts"; column = "ram_total_bytes"; key = name["system:ramTotalByHost:".Length..]; return true;
        }

        // ---- gpu (series names have no host prefix; aggregate across all GPUs) ----
        if (name.StartsWith("gpu:", StringComparison.Ordinal))
        {
            var metric = name["gpu:".Length..];
            switch (metric)
            {
                case "util": table = "gpus"; column = "utilization"; agg = Max; return true;
                // The frontend charts VRAM as a percentage (used/total*100), so the
                // resolver computes it here rather than exposing raw bytes.
                case "vram": table = "gpus"; column = "vram_used_bytes * 100.0 / NULLIF(vram_total_bytes, 0)"; agg = Max; return true;
                case "temp": table = "gpus"; column = "temperature"; agg = Max; return true;
                case "power": table = "gpus"; column = "power_watts"; agg = Max; return true;
            }
        }

        // ---- k3s cluster (not keyed; one row per fetch) ----
        if (name.StartsWith("k3s:", StringComparison.Ordinal))
        {
            var metric = name["k3s:".Length..];
            switch (metric)
            {
                case "nodes": table = "k3s"; column = "ready_node_count"; return true;
                case "pods": table = "k3s"; column = "pod_count"; return true;
                case "etcdSnapshot": table = "k3s"; column = "etcd_snapshot_seconds"; return true;
                case "certDays": table = "k3s"; column = "cert_days"; return true;
            }
        }

        // ---- per-id series: "<id>:<metric>" ----
        var firstColon = name.IndexOf(':');
        if (firstColon > 0)
        {
            var id = name[..firstColon];
            var metric = name[(firstColon + 1)..];

            // Per-mount disk series: "<host>:disk<mp>" / "<host>:diskUsed<mp>" /
            // "<host>:diskTotal<mp>". The disks table is keyed "hostname:mountpath".
            if (metric.StartsWith("disk", StringComparison.Ordinal))
            {
                var prefix = metric.StartsWith("diskUsed", StringComparison.Ordinal) ? "diskUsed"
                    : metric.StartsWith("diskTotal", StringComparison.Ordinal) ? "diskTotal" : "disk";
                var mp = metric.Length == prefix.Length ? "/" : metric[(prefix.Length + 1)..];
                column = prefix == "diskUsed" ? "used_bytes" : prefix == "diskTotal" ? "total_bytes" : "used_bytes * 100.0 / NULLIF(total_bytes, 0)";
                key = $"{id}:{mp}";
                table = "disks";
                return true;
            }

            // Service-shaped series (k8s + docker). The frontend id is the bare
            // name; the DB key is prefixed. Disambiguate by probing the DB:
            // k8s workloads first, then docker containers.
            if (metric is "cpu" or "ram" or "restarts" or "replicas")
            {
                if (metric == "replicas")
                {
                    // k8s only. The k8s key is "namespace:name"; the bare workload
                    // name is the part after the last colon.
                    if (K8sKey(db, id, out var k8sKey))
                    {
                        table = "\"kubernetes-services\""; column = "replicas_ready"; key = k8sKey; return true;
                    }
                    return false;
                }

                // cpu / ram / restarts: prefer k8s, then docker.
                if (K8sKey(db, id, out var sk))
                {
                    table = "\"kubernetes-services\"";
                    column = metric == "cpu" ? "cpu_utilization" : metric == "ram" ? "ram_utilization" : "restarts_total";
                    key = sk;
                    return true;
                }
                if (DockerKey(db, id, out var dk))
                {
                    key = dk;
                    if (metric == "restarts")
                    {
                        // Docker restarts are not stored; the series is the
                        // cumulative sum of 'recreate' events for this container.
                        table = "events"; column = "counter"; eventType = "recreate";
                        return true;
                    }
                    table = "\"docker-compose-services\"";
                    column = metric == "cpu" ? "cpu_utilization" : "ram_utilization";
                    return true;
                }
                // restarts is service-only — no host fallback.
                if (metric == "restarts")
                {
                    return false;
                }
                // cpu / ram fall through to the host branch below.
            }

            // Host cpu/ram (percentage) — only reached when the id is not a known
            // service (above) and the metric is a bare cpu/ram.
            if (metric == "cpu" || metric == "ram")
            {
                table = "hosts";
                column = metric == "cpu" ? "cpu_utilization" : "ram_used_bytes * 100.0 / NULLIF(ram_total_bytes, 0)";
                key = id;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves a bare k8s workload name to the DB key "namespace:name" (the part
    /// after the last colon is the workload name). Returns false when no such row
    /// exists. Workload names are assumed unique across namespaces.
    /// </summary>
    private static bool K8sKey(SqliteConnection db, string bareName, out string key)
    {
        key = "";
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT name FROM \"kubernetes-services\" WHERE name LIKE $p ESCAPE '\\' LIMIT 1;";
        cmd.Parameters.AddWithValue("$p", $"%:{EscapeLike(bareName)}");
        if (cmd.ExecuteScalar() is string s)
        {
            key = s;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Resolves a docker service id to the DB key "hostname:name". The id is the
    /// bare container name when unique, or "instance+name" when the same name runs
    /// on more than one host. The latter maps to the exact key "instance:name";
    /// the former is found by suffix probe. Returns false when no such row exists.
    /// </summary>
    private static bool DockerKey(SqliteConnection db, string id, out string key)
    {
        key = "";
        var plus = id.IndexOf('+');
        if (plus > 0)
        {
            // Disambiguated: "instance+name" → exact key "instance:name".
            var exact = $"{id[..plus]}:{id[(plus + 1)..]}";
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT name FROM \"docker-compose-services\" WHERE name = $p LIMIT 1;";
            cmd.Parameters.AddWithValue("$p", exact);
            if (cmd.ExecuteScalar() is string s)
            {
                key = s;
                return true;
            }
            return false;
        }

        // Unique name: find the single row whose key ends with ":name".
        using var probe = db.CreateCommand();
        probe.CommandText = "SELECT name FROM \"docker-compose-services\" WHERE name LIKE $p ESCAPE '\\' LIMIT 1;";
        probe.Parameters.AddWithValue("$p", $"%:{EscapeLike(id)}");
        if (probe.ExecuteScalar() is string hit)
        {
            key = hit;
            return true;
        }
        return false;
    }

    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static string AggExpr(string column, string? agg) => agg is null ? column : $"{agg}({column})";

    // ---- row readers ----

    /// <summary>Box a nullable value for a parameter: the value, or DBNull.</summary>
    private static object Val<T>(T? v) where T : struct => v.HasValue ? (object)v.Value : DBNull.Value;

    private static string? ReadName(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static DateTime ParseTs(SqliteDataReader r, int i) => DateTime.Parse(r.GetString(i), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
    private static double? ReadD(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
    private static int? ReadI(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);

    private static HostRow ReadHostRow(SqliteDataReader r) => new()
    {
        Name = r.GetString(0),
        FetchedAt = ParseTs(r, 1),
        CpuUtilization = ReadD(r, 2),
        CpuCores = ReadD(r, 3),
        CpuTotalCores = ReadD(r, 4),
        RamTotalBytes = ReadD(r, 5),
        RamUsedBytes = ReadD(r, 6),
        DiskTotalBytes = ReadD(r, 7),
        DiskUsedBytes = ReadD(r, 8),
    };

    private static DiskRow ReadDiskRow(SqliteDataReader r) => new()
    {
        Name = r.GetString(0),
        FetchedAt = ParseTs(r, 1),
        TotalBytes = ReadD(r, 2),
        UsedBytes = ReadD(r, 3),
    };

    private static DockerServiceRow ReadDockerRow(SqliteDataReader r) => new()
    {
        Name = r.GetString(0),
        FetchedAt = ParseTs(r, 1),
        CpuUtilization = ReadD(r, 2),
        RamUtilization = ReadD(r, 3),
    };

    private static K8sServiceRow ReadK8sRow(SqliteDataReader r) => new()
    {
        Name = r.GetString(0),
        FetchedAt = ParseTs(r, 1),
        ReplicasDesired = ReadI(r, 2),
        ReplicasReady = ReadI(r, 3),
        CpuUtilization = ReadD(r, 4),
        RamUtilization = ReadD(r, 5),
        RestartsTotal = ReadD(r, 6),
    };

    private static GpuRow ReadGpuRow(SqliteDataReader r) => new()
    {
        Name = r.GetString(0),
        FetchedAt = ParseTs(r, 1),
        Utilization = ReadD(r, 2),
        VramTotalBytes = ReadD(r, 3),
        VramUsedBytes = ReadD(r, 4),
        Temperature = ReadD(r, 5),
        PowerWatts = ReadD(r, 6),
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

/// <summary>The latest bucketed row per name from every table, plus recent events.</summary>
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
}
