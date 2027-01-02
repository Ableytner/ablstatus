using AblStatus.Api.Services;
using AblStatus.Core.Collectors;
using AblStatus.Core.Configuration;
using AblStatus.Core.Models;
using AblStatus.DataAccess;
using Microsoft.AspNetCore.Mvc;

namespace AblStatus.Api.Controllers;

/// <summary>
/// Public (unauthenticated) read-only API.
/// </summary>
[ApiController]
[Route("api/v1")]
public class OverviewController(SnapshotReader reader, Store store, CollectorStatus status, AblStatusOptions options, ICollector collector, NoticeFile noticeFile) : ControllerBase
{
    private readonly SnapshotReader _reader = reader;
    private readonly Store _store = store;
    private readonly CollectorStatus _status = status;
    private readonly AblStatusOptions _options = options;
    private readonly ICollector _collector = collector;
    private readonly NoticeFile _noticeFile = noticeFile;

    /// <summary>
    /// Current overview snapshot (read from DB on every request) plus the
    /// data-source health, so the UI can show a "cached data" banner when the
    /// source is unreachable. Shape: { overview: Overview|null, services:
    /// [Service], source: SourceStatus }.
    /// </summary>
    [HttpGet("overview")]
    public IActionResult Overview()
    {
        Response.Headers.CacheControl = "no-store";
        var snap = _reader.Read();
        return Ok(new
        {
            overview = snap?.Overview,
            services = snap?.Services ?? new List<Service>(),
            source = BuildSourceStatus(),
        });
    }

    /// <summary>
    /// Health of the data source. Lets the UI distinguish "live data" from
    /// "cached data that is no longer being updated" (e.g. Prometheus down).
    /// </summary>
    [HttpGet("source")]
    public IActionResult Source()
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(BuildSourceStatus());
    }

    /// <summary>
    /// Static configuration the frontend needs to render dynamic labels and
    /// range buttons. <c>retention</c> is the raw duration string (usable as
    /// a <c>since=</c> query value); <c>retentionDays</c> is the same value
    /// in days for label formatting.
    /// </summary>
    [HttpGet("config")]
    public IActionResult Config()
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(new
        {
            retention = _options.PruneAfter,
            retentionDays = _options.PruneAfterDuration.TotalDays,
            loki = !string.IsNullOrEmpty(_options.LokiUrl),
        });
    }

    /// <summary>Flat list of services.</summary>
    [HttpGet("services")]
    public IActionResult Services()
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(_reader.Read()?.Services ?? new List<Service>());
    }

    /// <summary>One service by id. Deleted services are returned with their
    /// last stored data and status "deleted" (the detail page stays reachable
    /// by direct link); ids never seen return 404.</summary>
    [HttpGet("services/{id}")]
    public IActionResult Service(string id)
    {
        Response.Headers.CacheControl = "no-store";
        var svc = _reader.ReadService(id);
        if (svc is null)
        {
            return NotFound(new { error = "service not found" });
        }

        return Ok(svc);
    }

    /// <summary>
    /// Events for one service, newest first (the detail page's event list).
    /// Query params: limit (rows to return; the frontend fetches one extra row
    /// to detect whether more events exist). Events are keyed by entity: k8s
    /// workloads, hosts and the k3s cluster match on the id alone; docker ids
    /// of the form "instance+name" also carry their host. Ids with no events
    /// (e.g. the gpu) return an empty list.
    /// </summary>
    [HttpGet("services/{id}/events")]
    public IActionResult ServiceEvents(string id, [FromQuery] int? limit)
    {
        Response.Headers.CacheControl = "no-store";
        var plus = id.IndexOf('+');
        var entity = plus > 0 ? id[(plus + 1)..] : id;
        string? host = plus > 0 ? id[..plus] : null;
        var take = limit is > 0 ? Math.Min(limit.Value, 1000) : 50;
        var events = _store.ReadEvents(entity, host, take)
            .Select(e => new { type = e.Type, occurredAt = e.OccurredAt, counter = e.Counter })
            .ToList();
        return Ok(new { events });
    }

    /// <summary>
    /// Historical points for one or more named series.
    /// Query params: series (required, comma-separated names), since (RFC3339 or
    /// relative "24h"/"7d", default 24h), step (bucket size "5m", default 5m).
    /// Returns { series: [ { name, points }, ... ] } — one entry per requested
    /// name, in the order given.
    /// </summary>
    [HttpGet("series")]
    public IActionResult Series([FromQuery] string? series, [FromQuery] string? since, [FromQuery] string? step)
    {
        if (string.IsNullOrEmpty(series))
        {
            return BadRequest(new { error = "series is required" });
        }

        var sinceTime = ParseSince(since, out var err);
        if (err is not null || sinceTime is null)
        {
            return BadRequest(new { error = $"invalid since: {err ?? "missing"}" });
        }

        // Default 5m; use the parsed value only when valid and positive.
        var stepSpan = TimeSpan.FromMinutes(5);
        if (!string.IsNullOrEmpty(step) && AblStatusOptions.TryParseDuration(step, out var sd) && sd > TimeSpan.Zero)
        {
            stepSpan = sd;
        }

        Response.Headers.CacheControl = "no-store";
        var names = series
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(n => n.Length > 0)
            .ToList();

        // A synced service has no heartbeats of its own, so its latency history
        // is the target's: redirect the latency series to the target. The
        // response keeps the requested name (the frontend looks points up by
        // the name it asked for).
        var syncTargets = _reader.SyncTargets();
        var effective = names.Select(n => RedirectSyncedLatency(n, syncTargets)).ToList();

        var result = _store.ReadSeries(effective, sinceTime.Value)
            .Select((s, i) => new Series
            {
                Name = names[i],
                Points = Downsample(s.Points, stepSpan),
            })
            .ToList();
        return Ok(new { series = result });
    }

    /// <summary>The banner from the mounted notice file, if any (null when none).</summary>
    [HttpGet("notice")]
    public IActionResult GetNotice()
    {
        Response.Headers.CacheControl = "no-store";
        var notice = _noticeFile.Get();
        // Ok(null) would yield 204; return 200 with a JSON null body instead.
        return notice is null ? Content("null", "application/json") : Ok(notice);
    }

    // ---- helpers ----

    /// <summary>Builds the source-health view from the collector status tracker.</summary>
    private SourceStatus BuildSourceStatus()
    {
        var (lastSuccessAt, lastAttemptAt, lastError, everSucceeded) = _status.Get();
        var interval = _options.IntervalDuration;
        // Stale when we have never succeeded, or the last success is older than
        // two collection intervals (gives one tick of grace before the banner).
        var threshold = interval > TimeSpan.Zero ? interval * 2 : TimeSpan.FromSeconds(90);
        var stale = !everSucceeded
            || lastSuccessAt is null
            || DateTime.UtcNow - lastSuccessAt.Value > threshold;

        return new SourceStatus
        {
            Collector = _collector.Name,
            Reachable = !stale,
            Stale = stale,
            LastSuccessAt = lastSuccessAt,
            LastAttemptAt = lastAttemptAt,
            LastError = lastError,
            IntervalSeconds = interval.TotalSeconds,
        };
    }

    /// <summary>Parses RFC3339 timestamps or relative durations like "24h".</summary>
    internal static DateTime? ParseSince(string? s, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(s))
        {
            return DateTime.UtcNow.AddHours(-24);
        }

        // Looks like a duration (contains a time unit letter and no colon).
        if (s.Any(c => "Tdhms".Contains(c)) && !s.Contains(':'))
        {
            if (AblStatusOptions.TryParseDuration(s, out var d))
            {
                return DateTime.UtcNow - d;
            }
            // not a valid duration; fall through to timestamp parsing
        }

        if (DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var t))
        {
            return t.ToUniversalTime();
        }

        error = "unparseable value";
        return null;
    }

    /// <summary>Buckets points into fixed steps (last value per bucket) to keep chart payloads small.</summary>
    private static List<MetricPoint> Downsample(List<MetricPoint> points, TimeSpan step)
    {
        if (points.Count == 0 || step <= TimeSpan.Zero)
        {
            return points;
        }

        var buckets = new Dictionary<long, MetricPoint>();
        var order = new List<long>();
        foreach (var p in points)
        {
            var key = (long)(p.Timestamp - DateTime.UnixEpoch).TotalSeconds / (long)step.TotalSeconds;
            if (!buckets.ContainsKey(key))
            {
                order.Add(key);
            }

            buckets[key] = p;
        }

        return order.Select(k => buckets[k]).ToList();
    }

    /// <summary>
    /// Redirects a synced service's latency series to the target's
    /// ("<c>synced:latency</c>" → "<c>target:latency</c>"). Any other series —
    /// including the synced service's own infrastructure metrics — is untouched.
    /// </summary>
    private static string RedirectSyncedLatency(string name, IReadOnlyDictionary<string, string> syncTargets)
    {
        if (syncTargets.Count == 0) return name;
        var firstColon = name.IndexOf(':');
        if (firstColon <= 0 || name[(firstColon + 1)..] != "latency") return name;
        var id = name[..firstColon];
        return syncTargets.TryGetValue(id, out var target) && !string.IsNullOrEmpty(target)
            ? target + ":latency"
            : name;
    }
}
