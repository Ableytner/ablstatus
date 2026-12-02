using Microsoft.Data.Sqlite;
using AblStatus.DataAccess.Models;

namespace AblStatus.DataAccess;

/// <summary>
/// Persists metric series, entities, and datapoints in SQLite.
/// Thread-safe: every operation opens its own (pooled) connection, so
/// concurrent reads and writes from multiple threads never share a single
/// connection — and its single transaction slot — at the same time.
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

        // WAL lets the collector's writer and page-load readers proceed
        // concurrently instead of serializing on a single database lock (the
        // default "delete" journal mode blocks readers for the duration of a
        // write transaction). The mode is persisted in the database file, so it
        // only needs to be set once; this also doubles as the reachability probe.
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
        // Wait up to 30s for the collector's in-flight commits instead of
        // failing fast, so a page load never errors just because a tick is
        // mid-commit.
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "PRAGMA busy_timeout = 30000;";
            cmd.ExecuteNonQuery();
        }
        return db;
    }

    // ---- Metrics (history) ----

    /// <summary>
    /// Appends points for many series in a single transaction (one commit total).
    /// Use this for per-tick history writes: each commit is a journal write and
    /// fsync, so batching is the difference between hundreds of disk round-trips
    /// and one.
    /// </summary>
    public void WriteMetricsBatch(IEnumerable<(string Series, MetricPoint Point)> points)
    {
        using var db = Connect();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR REPLACE INTO metrics (series, ts, value) VALUES ($s, $t, $v);";
        var pSeries = cmd.Parameters.AddWithValue("$s", "");
        var pTs = cmd.Parameters.AddWithValue("$t", "");
        var pValue = cmd.Parameters.AddWithValue("$v", 0.0);

        foreach (var (series, p) in points)
        {
            pSeries.Value = series;
            pTs.Value = p.Timestamp.ToUniversalTime().ToString("o");
            pValue.Value = p.Value;
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    /// <summary>Returns the points for a series within [since, now].</summary>
    public List<MetricPoint> ReadMetrics(string series, DateTime since)
    {
        using var db = Connect();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT ts, value FROM metrics WHERE series = $s AND ts >= $t ORDER BY ts ASC;";
        cmd.Parameters.AddWithValue("$s", series);
        cmd.Parameters.AddWithValue("$t", since.ToUniversalTime().ToString("o"));
        using var reader = cmd.ExecuteReader();
        var outList = new List<MetricPoint>();
        while (reader.Read())
        {
            outList.Add(new MetricPoint
            {
                Timestamp = DateTime.Parse(reader.GetString(0), System.Globalization.CultureInfo.InvariantCulture),
                Value = reader.GetDouble(1),
            });
        }

        return outList;
    }

    /// <summary>Removes points older than the cutoff for all series. Returns the number removed.</summary>
    public long PruneMetrics(DateTime cutoff)
    {
        using var db = Connect();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM metrics WHERE ts < $t;";
        cmd.Parameters.AddWithValue("$t", cutoff.ToUniversalTime().ToString("o"));
        return cmd.ExecuteNonQuery();
    }

    // ---- Counters ----

    /// <summary>Reads a named counter, or null when it has never been written.</summary>
    public double? ReadCounter(string key)
    {
        using var db = Connect();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT value FROM counters WHERE key = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        var r = cmd.ExecuteScalar();
        return r is null or DBNull ? null : Convert.ToDouble(r, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Upserts a named counter (creates it if absent, else updates it).</summary>
    public void WriteCounter(string key, double value, DateTime ts)
    {
        using var db = Connect();
        using var cmd = db.CreateCommand();
        cmd.CommandText =
            "INSERT INTO counters (key, value, updated_at) VALUES ($k, $v, $t) " +
            "ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.Parameters.AddWithValue("$t", ts.ToUniversalTime().ToString("o"));
        cmd.ExecuteNonQuery();
    }

    // ---- Entities ----

    /// <summary>
    /// Replaces all entity rows in a single transaction. The caller provides the
    /// full current set; stale rows are removed and new/updated rows are upserted.
    /// </summary>
    public void WriteEntities(
        IReadOnlyList<Host> hosts,
        IReadOnlyList<KubernetesService> kubernetesServices,
        IReadOnlyList<DockerService> dockerServices,
        GpuService? gpuService,
        K3sService? k3sService)
    {
        using var db = Connect();
        using var tx = db.BeginTransaction();

        // hosts
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM hosts;";
            cmd.ExecuteNonQuery();
        }
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO hosts (id, instance, updated_at) VALUES ($id, $inst, $ts);";
            var pId = cmd.Parameters.AddWithValue("$id", "");
            var pInst = cmd.Parameters.AddWithValue("$inst", "");
            var pTs = cmd.Parameters.AddWithValue("$ts", "");
            foreach (var h in hosts)
            {
                pId.Value = h.Id;
                pInst.Value = h.Instance;
                pTs.Value = h.UpdatedAt.ToUniversalTime().ToString("o");
                cmd.ExecuteNonQuery();
            }
        }

        // kubernetes_services
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM kubernetes_services;";
            cmd.ExecuteNonQuery();
        }
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO kubernetes_services (id, namespace, spec, available, restarts, cpu, ram, last_problem_at, updated_at) " +
                "VALUES ($id, $ns, $spec, $avail, $restarts, $cpu, $ram, $lpa, $ts);";
            var pId = cmd.Parameters.AddWithValue("$id", "");
            var pNs = cmd.Parameters.AddWithValue("$ns", "");
            var pSpec = cmd.Parameters.AddWithValue("$spec", 0);
            var pAvail = cmd.Parameters.AddWithValue("$avail", 0);
            var pRestarts = cmd.Parameters.AddWithValue("$restarts", 0.0);
            var pCpu = cmd.Parameters.AddWithValue("$cpu", DBNull.Value);
            var pRam = cmd.Parameters.AddWithValue("$ram", DBNull.Value);
            var pLpa = cmd.Parameters.AddWithValue("$lpa", DBNull.Value);
            var pTs = cmd.Parameters.AddWithValue("$ts", "");
            foreach (var k in kubernetesServices)
            {
                pId.Value = k.Id;
                pNs.Value = k.Namespace;
                pSpec.Value = k.Spec;
                pAvail.Value = k.Available;
                pRestarts.Value = k.Restarts;
                pCpu.Value = k.Cpu is { } c ? (object)c : DBNull.Value;
                pRam.Value = k.Ram is { } r ? (object)r : DBNull.Value;
                pLpa.Value = k.LastProblemAt is { } l ? (object)l.ToUniversalTime().ToString("o") : DBNull.Value;
                pTs.Value = k.UpdatedAt.ToUniversalTime().ToString("o");
                cmd.ExecuteNonQuery();
            }
        }

        // docker_services
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM docker_services;";
            cmd.ExecuteNonQuery();
        }
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO docker_services (id, instance, name, project, cpu, ram, updated_at) " +
                "VALUES ($id, $inst, $name, $proj, $cpu, $ram, $ts);";
            var pId = cmd.Parameters.AddWithValue("$id", "");
            var pInst = cmd.Parameters.AddWithValue("$inst", "");
            var pName = cmd.Parameters.AddWithValue("$name", "");
            var pProj = cmd.Parameters.AddWithValue("$proj", DBNull.Value);
            var pCpu = cmd.Parameters.AddWithValue("$cpu", DBNull.Value);
            var pRam = cmd.Parameters.AddWithValue("$ram", DBNull.Value);
            var pTs = cmd.Parameters.AddWithValue("$ts", "");
            foreach (var d in dockerServices)
            {
                pId.Value = d.Id;
                pInst.Value = d.Instance;
                pName.Value = d.Name;
                pProj.Value = d.Project ?? (object)DBNull.Value;
                pCpu.Value = d.Cpu is { } c ? (object)c : DBNull.Value;
                pRam.Value = d.Ram is { } r ? (object)r : DBNull.Value;
                pTs.Value = d.UpdatedAt.ToUniversalTime().ToString("o");
                cmd.ExecuteNonQuery();
            }
        }

        // gpu_service
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM gpu_service;";
            cmd.ExecuteNonQuery();
        }
        if (gpuService is not null)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO gpu_service (id, util, vram_used, vram_total, temp, power, updated_at) " +
                "VALUES ($id, $util, $vu, $vt, $temp, $power, $ts);";
            cmd.Parameters.AddWithValue("$id", gpuService.Id);
            cmd.Parameters.AddWithValue("$util", gpuService.Util is { } u ? (object)u : DBNull.Value);
            cmd.Parameters.AddWithValue("$vu", gpuService.VramUsed is { } vu ? (object)vu : DBNull.Value);
            cmd.Parameters.AddWithValue("$vt", gpuService.VramTotal is { } vt ? (object)vt : DBNull.Value);
            cmd.Parameters.AddWithValue("$temp", gpuService.Temp is { } t ? (object)t : DBNull.Value);
            cmd.Parameters.AddWithValue("$power", gpuService.Power is { } p ? (object)p : DBNull.Value);
            cmd.Parameters.AddWithValue("$ts", gpuService.UpdatedAt.ToUniversalTime().ToString("o"));
            cmd.ExecuteNonQuery();
        }

        // k3s_service
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM k3s_service;";
            cmd.ExecuteNonQuery();
        }
        if (k3sService is not null)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO k3s_service (id, nodes_ready, nodes_total, pods, etcd_snapshot, cert_days, updated_at) " +
                "VALUES ($id, $nr, $nt, $pods, $etcd, $cert, $ts);";
            cmd.Parameters.AddWithValue("$id", k3sService.Id);
            cmd.Parameters.AddWithValue("$nr", k3sService.NodesReady);
            cmd.Parameters.AddWithValue("$nt", k3sService.NodesTotal);
            cmd.Parameters.AddWithValue("$pods", k3sService.Pods is { } p ? (object)p : DBNull.Value);
            cmd.Parameters.AddWithValue("$etcd", k3sService.EtcdSnapshot is { } e ? (object)e : DBNull.Value);
            cmd.Parameters.AddWithValue("$cert", k3sService.CertDays is { } c ? (object)c : DBNull.Value);
            cmd.Parameters.AddWithValue("$ts", k3sService.UpdatedAt.ToUniversalTime().ToString("o"));
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    /// <summary>Reads all entities, or nulls/empty when the tables are empty.</summary>
    public (IReadOnlyList<Host> hosts, IReadOnlyList<KubernetesService> k8s, IReadOnlyList<DockerService> docker, GpuService? gpu, K3sService? k3s) ReadEntities()
    {
        using var db = Connect();

        // hosts
        var hosts = new List<Host>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT id, instance, updated_at FROM hosts ORDER BY id;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                hosts.Add(new Host
                {
                    Id = reader.GetString(0),
                    Instance = reader.GetString(1),
                    UpdatedAt = DateTime.Parse(reader.GetString(2), System.Globalization.CultureInfo.InvariantCulture),
                });
            }
        }

        // kubernetes_services
        var k8s = new List<KubernetesService>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT id, namespace, spec, available, restarts, cpu, ram, last_problem_at, updated_at FROM kubernetes_services ORDER BY namespace, id;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                k8s.Add(new KubernetesService
                {
                    Id = reader.GetString(0),
                    Namespace = reader.GetString(1),
                    Spec = reader.GetInt32(2),
                    Available = reader.GetInt32(3),
                    Restarts = reader.GetDouble(4),
                    Cpu = reader.IsDBNull(5) ? null : reader.GetDouble(5),
                    Ram = reader.IsDBNull(6) ? null : reader.GetDouble(6),
                    LastProblemAt = reader.IsDBNull(7) ? null : DateTime.Parse(reader.GetString(7), System.Globalization.CultureInfo.InvariantCulture),
                    UpdatedAt = DateTime.Parse(reader.GetString(8), System.Globalization.CultureInfo.InvariantCulture),
                });
            }
        }

        // docker_services
        var docker = new List<DockerService>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT id, instance, name, project, cpu, ram, updated_at FROM docker_services ORDER BY id;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                docker.Add(new DockerService
                {
                    Id = reader.GetString(0),
                    Instance = reader.GetString(1),
                    Name = reader.GetString(2),
                    Project = reader.IsDBNull(3) ? null : reader.GetString(3),
                    Cpu = reader.IsDBNull(4) ? null : reader.GetDouble(4),
                    Ram = reader.IsDBNull(5) ? null : reader.GetDouble(5),
                    UpdatedAt = DateTime.Parse(reader.GetString(6), System.Globalization.CultureInfo.InvariantCulture),
                });
            }
        }

        // gpu_service
        GpuService? gpu = null;
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT id, util, vram_used, vram_total, temp, power, updated_at FROM gpu_service LIMIT 1;";
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                gpu = new GpuService
                {
                    Id = reader.GetString(0),
                    Util = reader.IsDBNull(1) ? null : reader.GetDouble(1),
                    VramUsed = reader.IsDBNull(2) ? null : reader.GetDouble(2),
                    VramTotal = reader.IsDBNull(3) ? null : reader.GetDouble(3),
                    Temp = reader.IsDBNull(4) ? null : reader.GetDouble(4),
                    Power = reader.IsDBNull(5) ? null : reader.GetDouble(5),
                    UpdatedAt = DateTime.Parse(reader.GetString(6), System.Globalization.CultureInfo.InvariantCulture),
                };
            }
        }

        // k3s_service
        K3sService? k3s = null;
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT id, nodes_ready, nodes_total, pods, etcd_snapshot, cert_days, updated_at FROM k3s_service LIMIT 1;";
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                k3s = new K3sService
                {
                    Id = reader.GetString(0),
                    NodesReady = reader.GetInt32(1),
                    NodesTotal = reader.GetInt32(2),
                    Pods = reader.IsDBNull(3) ? null : reader.GetDouble(3),
                    EtcdSnapshot = reader.IsDBNull(4) ? null : reader.GetDouble(4),
                    CertDays = reader.IsDBNull(5) ? null : reader.GetDouble(5),
                    UpdatedAt = DateTime.Parse(reader.GetString(6), System.Globalization.CultureInfo.InvariantCulture),
                };
            }
        }

        return (hosts, k8s, docker, gpu, k3s);
    }

    // ---- Datapoints (current values) ----

    /// <summary>
    /// Replaces all datapoint rows in a single transaction. The caller provides
    /// the full current set; stale rows are removed and new rows are upserted.
    /// </summary>
    public void WriteDatapoints(IReadOnlyList<Datapoint> datapoints)
    {
        using var db = Connect();
        using var tx = db.BeginTransaction();

        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM datapoints;";
            cmd.ExecuteNonQuery();
        }

        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO datapoints (series, ts, value, value2, detail) VALUES ($s, $t, $v, $v2, $det);";
            var pSeries = cmd.Parameters.AddWithValue("$s", "");
            var pTs = cmd.Parameters.AddWithValue("$t", "");
            var pValue = cmd.Parameters.AddWithValue("$v", 0.0);
            var pValue2 = cmd.Parameters.AddWithValue("$v2", DBNull.Value);
            var pDetail = cmd.Parameters.AddWithValue("$det", DBNull.Value);

            foreach (var dp in datapoints)
            {
                pSeries.Value = dp.Series;
                pTs.Value = dp.Ts.ToUniversalTime().ToString("o");
                pValue.Value = dp.Value;
                pValue2.Value = dp.Value2 is { } v2 ? (object)v2 : DBNull.Value;
                pDetail.Value = dp.Detail ?? (object)DBNull.Value;
                cmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    /// <summary>Reads all current datapoints.</summary>
    public List<Datapoint> ReadDatapoints()
    {
        using var db = Connect();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT series, ts, value, value2, detail FROM datapoints ORDER BY series;";
        using var reader = cmd.ExecuteReader();
        var list = new List<Datapoint>();
        while (reader.Read())
        {
            list.Add(new Datapoint
            {
                Series = reader.GetString(0),
                Ts = DateTime.Parse(reader.GetString(1), System.Globalization.CultureInfo.InvariantCulture),
                Value = reader.GetDouble(2),
                Value2 = reader.IsDBNull(3) ? null : reader.GetDouble(3),
                Detail = reader.IsDBNull(4) ? null : reader.GetString(4),
            });
        }
        return list;
    }
}
