using System.Text.Json;

namespace AblStatus.Api.Services;

/// <summary>One log line with its stream metadata (container name, level).</summary>
/// <param name="TsNs">Epoch timestamp in nanoseconds, as returned by Loki.</param>
public sealed record LokiLogLine(long TsNs, string Line, string Container, string Level);

/// <summary>
/// Client for the Loki HTTP API. All queries go through here so the Loki URL
/// stays server-side; the tail endpoint relays Loki's WebSocket frames.
/// </summary>
public sealed class LokiClient(HttpClient http)
{
    private readonly HttpClient _http = http;

    // Loki rejects query windows older/longer than its max query range
    // (30d on this instance); clamp every window to the most recent 30 days.
    private static readonly TimeSpan MaxQueryWindow = TimeSpan.FromDays(30);

    /// <summary>
    /// Log frequency over a window: sum(count_over_time({selector}[step])) as
    /// (timestamp, count) pairs. Empty when the selector matches no streams.
    /// </summary>
    public async Task<List<(DateTime Time, double Count)>> QueryFrequencyAsync(
        string selector, DateTime start, DateTime end, TimeSpan step, CancellationToken ct)
    {
        start = ClampStart(start);
        var logql = $"sum(count_over_time({{{selector}}}[{FormatDuration(step)}]))";
        var url = $"loki/api/v1/query_range?query={Uri.EscapeDataString(logql)}" +
                  $"&start={ToNs(start)}&end={ToNs(end)}";
        using var res = await GetAsync(url, ct);
        var points = new List<(DateTime, double)>();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.TryGetProperty("data", out var data) &&
            data.TryGetProperty("result", out var result) &&
            result.GetArrayLength() > 0)
        {
            foreach (var v in result[0].GetProperty("values").EnumerateArray())
            {
                // Loki returns matrix values as ["<seconds>", "<count>"] strings.
                var seconds = Num(v[0]);
                var count = Num(v[1]);
                points.Add((DateTimeOffset.FromUnixTimeSeconds((long)seconds).UtcDateTime, count));
            }
        }
        return points;
    }

    /// <summary>Total log lines matching the selector within [start, end].</summary>
    public async Task<double> QueryTotalAsync(string selector, DateTime start, DateTime end, CancellationToken ct)
    {
        start = ClampStart(start);
        var logql = $"sum(count_over_time({{{selector}}}[{FormatDuration(end - start)}]))";
        var url = $"loki/api/v1/query?query={Uri.EscapeDataString(logql)}" +
                  $"&time={ToNs(end)}";
        using var res = await GetAsync(url, ct);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.TryGetProperty("data", out var data) &&
            data.TryGetProperty("result", out var result) &&
            result.GetArrayLength() > 0)
        {
            var value = result[0].GetProperty("value");
            if (value.GetArrayLength() == 2)
            {
                return Num(value[1]);
            }
        }
        return 0;
    }

    /// <summary>
    /// Log lines, newest first, from <paramref name="end"/> backwards (the
    /// "load older" pagination cursor). <paramref name="limit"/> caps the
    /// returned entries; the caller fetches limit+1 to detect more pages.
    /// </summary>
    public async Task<List<LokiLogLine>> QueryLogsAsync(
        string selector, DateTime end, int limit, string? search, bool regex, bool ci, CancellationToken ct)
    {
        // Backwards from `end`, bounded by the most recent MaxQueryWindow;
        // cursors older than that window have no queryable data.
        var earliest = DateTime.UtcNow - MaxQueryWindow;
        if (end <= earliest) return new List<LokiLogLine>();
        var logql = "{" + selector + "}" + SearchFilter(search, regex, ci);
        var url = $"loki/api/v1/query_range?query={Uri.EscapeDataString(logql)}" +
                  $"&start={ToNs(earliest)}&end={ToNs(end)}&limit={limit}&direction=backward";
        using var res = await GetAsync(url, ct);
        var lines = new List<LokiLogLine>();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.TryGetProperty("data", out var data) &&
            data.TryGetProperty("result", out var result))
        {
            foreach (var stream in result.EnumerateArray())
            {
                var labels = stream.GetProperty("stream");
                var container = labels.TryGetProperty("container_name", out var c) ? c.GetString() ?? "" : "";
                var level = labels.TryGetProperty("detected_level", out var l) ? l.GetString() ?? "unknown" : "unknown";
                foreach (var v in stream.GetProperty("values").EnumerateArray())
                {
                    lines.Add(new LokiLogLine(
                        long.TryParse(v[0].GetString(), out var ns) ? ns : 0,
                        v[1].GetString() ?? "",
                        container,
                        level));
                }
            }
        }
        // Loki returns streams newest-first within direction=backward; sort
        // across streams so the caller sees one globally newest-first list.
        lines.Sort((a, b) => b.TsNs.CompareTo(a.TsNs));
        return lines;
    }

    /// <summary>
    /// Distinct container_name values across the streams matching the
    /// selector (Loki's label-values API) — the containers the service's log
    /// lines carry, empty when no matching stream has the label.
    /// </summary>
    public async Task<List<string>> QueryContainerNamesAsync(string selector, CancellationToken ct)
    {
        var url = $"loki/api/v1/label/container_name/values?query={Uri.EscapeDataString("{" + selector + "}")}";
        using var res = await GetAsync(url, ct);
        var names = new List<string>();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in data.EnumerateArray())
            {
                if (v.GetString() is { } s && s.Length > 0) names.Add(s);
            }
        }
        names.Sort(StringComparer.Ordinal);
        return names;
    }

    /// <summary>Builds the WebSocket URL for the live tail of a selector.</summary>
    public Uri TailUri(string selector, string? search, bool regex, bool ci)
    {
        var baseUri = _http.BaseAddress ?? throw new InvalidOperationException("LokiClient has no BaseAddress");
        var builder = new UriBuilder(baseUri)
        {
            Scheme = baseUri.Scheme == "https" ? "wss" : "ws",
            Path = "/loki/api/v1/tail",
            Query = "query=" + Uri.EscapeDataString("{" + selector + "}" + SearchFilter(search, regex, ci)),
        };
        return builder.Uri;
    }

    // Loki line filter for the search term. The default is `|= "term"` (a
    // literal, case-sensitive substring); regex mode switches to `|~`. Loki
    // has no case-insensitive substring operator, so case-insensitive searches
    // go through the `(?i)` regex flag — the term is then RE2-escaped to stay
    // literal unless regex mode is on. The term is always LogQL-string-escaped
    // so quotes and backslashes can't break out of it; an empty/blank term
    // filters nothing.
    private static string SearchFilter(string? search, bool regex, bool ci)
    {
        if (string.IsNullOrWhiteSpace(search)) return "";
        if (ci)
        {
            var pattern = "(?i)" + (regex ? search : RegexEscape(search));
            return " |~ \"" + EscapeLogqlString(pattern) + "\"";
        }
        return (regex ? " |~ \"" : " |= \"") + EscapeLogqlString(search) + "\"";
    }

    // Escapes RE2 metacharacters so a term matches literally as a regex.
    private static string RegexEscape(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            if (@"\^$.|?*+()[]{}".Contains(c)) sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string EscapeLogqlString(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Reads a Loki JSON number that may arrive as a string, number, or empty ("no data").</summary>
    private static double Num(JsonElement e) =>
        e.ValueKind == JsonValueKind.Number
            ? e.GetDouble()
            : double.TryParse(e.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;

    /// <summary>GETs a Loki endpoint, failing with the response body included.</summary>
    private async Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct)
    {
        var res = await _http.GetAsync(url, ct);
        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Loki responded {(int)res.StatusCode}: {body}", null, res.StatusCode);
        }
        return res;
    }

    /// <summary>Epoch nanoseconds, as the Loki API expects.</summary>
    private static long ToNs(DateTime t) =>
        ((DateTimeOffset)t).ToUnixTimeMilliseconds() * 1_000_000L;

    /// <summary>Clamps a window start to the most recent MaxQueryWindow.</summary>
    private static DateTime ClampStart(DateTime start)
    {
        var earliest = DateTime.UtcNow - MaxQueryWindow;
        return start < earliest ? earliest : start;
    }

    /// <summary>Loki duration format for count_over_time windows: "5m", "1h", "24h".</summary>
    private static string FormatDuration(TimeSpan d)
    {
        if (d.TotalMinutes < 60) return $"{(int)Math.Round(d.TotalMinutes)}m";
        if (d.TotalHours < 24) return $"{(int)Math.Round(d.TotalHours)}h";
        return $"{(int)Math.Round(d.TotalDays)}d";
    }
}
