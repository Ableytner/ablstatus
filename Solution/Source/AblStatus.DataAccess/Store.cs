using Microsoft.Data.Sqlite;
using AblStatus.Core.Models;

namespace AblStatus.DataAccess;

/// <summary>
/// Persists metric series in SQLite.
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
            Cache = SqliteCacheMode.Shared,
        }.ToString();

        var handler = new DbMigrationHandler(connectionString);
        handler.Migrate();

        // Verify the database is reachable.
        using (var probe = new SqliteConnection(connectionString))
        {
            probe.Open();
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
        return db;
    }

    // ---- Metrics ----

    /// <summary>Appends points to a named series (series key includes service + metric).</summary>
    public void WriteMetrics(string series, IEnumerable<MetricPoint> points)
    {
        using var db = Connect();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR REPLACE INTO metrics (series, ts, value) VALUES ($s, $t, $v);";
        var pSeries = cmd.Parameters.AddWithValue("$s", series);
        var pTs = cmd.Parameters.AddWithValue("$t", "");
        var pValue = cmd.Parameters.AddWithValue("$v", 0.0);

        foreach (var p in points)
        {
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
    // Persistent running values (e.g. a restart-safe cumulative total) that are
    // NOT subject to PruneMetrics. Unlike the `metrics` time series, a counter
    // is a single always-current value keyed by name.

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
}
