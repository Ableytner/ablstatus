using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using AblStatus.Api.Services;
using AblStatus.Core.Configuration;
using Microsoft.AspNetCore.Mvc;

namespace AblStatus.Api.Controllers;

/// <summary>
/// Log queries proxied to Loki (all Loki traffic stays server-side). The
/// selector per service type:
///  - docker: container_name (+ instance when the id is host-disambiguated)
///  - kubernetes: all containers of the workload's pods (pod-name patterns,
///    so sidecars like mtls-sidecar show up too)
///  - hosts: the host journal
/// </summary>
[ApiController]
[Route("api/v1")]
public partial class LogsController(SnapshotReader reader, LokiClient loki, AblStatusOptions options, ILogger<LogsController> logger) : ControllerBase
{
    private readonly SnapshotReader _reader = reader;
    private readonly LokiClient _loki = loki;
    private readonly AblStatusOptions _options = options;
    private readonly ILogger<LogsController> _logger = logger;

    [GeneratedRegex(@"^[A-Za-z0-9._-]+$")]
    private static partial Regex SafeName();

    /// <summary>
    /// Recent log lines for one service, newest first. Query params: limit
    /// (default 50, the frontend fetches one extra to detect more pages),
    /// before (the pagination cursor: a millisecond timestamp as returned in
    /// `ts`, or an RFC3339 value; older lines are returned below it), q (the
    /// search term), the search modes regex (`|~` instead of `|=`, RE2) and
    /// ci (case-insensitive via `(?i)`), and container (one container of the
    /// service; the detail page pages each container separately).
    /// </summary>
    [HttpGet("services/{id}/logs")]
    public async Task<IActionResult> Logs(string id, [FromQuery] int? limit, [FromQuery] string? before, [FromQuery] string? q, [FromQuery] bool regex, [FromQuery] bool ci, [FromQuery] string? container, CancellationToken ct)
    {
        if (_options.LokiUrl.Length == 0) return LokiNotConfigured();
        var selector = SelectorFor(id, out var error);
        if (selector is null) return error!;
        selector = WithContainer(selector, container, out var containerError);
        if (selector is null) return containerError!;

        var take = limit is > 0 ? Math.Min(limit.Value, 200) : 50;
        DateTime end = DateTime.UtcNow;
        if (!string.IsNullOrEmpty(before))
        {
            if (long.TryParse(before, out var ms))
            {
                end = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
            }
            else if (DateTime.TryParse(before, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var t))
            {
                end = t.ToUniversalTime();
            }
            else
            {
                return BadRequest(new { error = "invalid before" });
            }
        }

        try
        {
            var lines = await _loki.QueryLogsAsync(selector, end, take + 1, q, regex, ci, ct);
            var hasMore = lines.Count > take;
            if (hasMore) lines = lines.Take(take).ToList();
            return Ok(new
            {
                lines = lines.Select(l => new { ts = l.TsNs / 1_000_000, line = l.Line, container = l.Container, level = l.Level }),
                hasMore,
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Loki query failed for {Id}", id);
            if (ex is HttpRequestException hx && hx.StatusCode == System.Net.HttpStatusCode.BadRequest)
                return BadRequest(new { error = "loki rejected the query" });
            return StatusCode(502, new { error = "loki unreachable" });
        }
    }

    /// <summary>
    /// Log frequency over a window (the detail page's log chart + total/rate
    /// card). Query params: since (relative duration or RFC3339, default 24h)
    /// and step (bucket size, default 5m). Returns { points, total }.
    /// </summary>
    [HttpGet("services/{id}/logs/stats")]
    public async Task<IActionResult> LogStats(string id, [FromQuery] string? since, [FromQuery] string? step, CancellationToken ct)
    {
        if (_options.LokiUrl.Length == 0) return LokiNotConfigured();
        var selector = SelectorFor(id, out var error);
        if (selector is null) return error!;

        var sinceTime = OverviewController.ParseSince(since, out var err);
        if (err is not null || sinceTime is null)
        {
            return BadRequest(new { error = $"invalid since: {err ?? "missing"}" });
        }
        var stepSpan = TimeSpan.FromMinutes(5);
        if (!string.IsNullOrEmpty(step) && AblStatusOptions.TryParseDuration(step, out var sd) && sd > TimeSpan.Zero)
        {
            stepSpan = sd;
        }

        var end = DateTime.UtcNow;
        try
        {
            var points = await _loki.QueryFrequencyAsync(selector, sinceTime.Value, end, stepSpan, ct);
            var total = await _loki.QueryTotalAsync(selector, sinceTime.Value, end, ct);
            return Ok(new
            {
                points = points.Select(p => new { t = (long)((DateTimeOffset)p.Time).ToUnixTimeMilliseconds(), v = p.Count }),
                total,
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Loki stats query failed for {Id}", id);
            return StatusCode(502, new { error = "loki unreachable" });
        }
    }

    /// <summary>
    /// Live log tail as Server-Sent Events: relays Loki's /loki/api/v1/tail
    /// WebSocket frames ({"streams":[...]}) verbatim, reconnecting with
    /// exponential backoff while the browser keeps the connection open.
    /// </summary>
    [HttpGet("services/{id}/logs/tail")]
    public async Task Tail(string id, [FromQuery] string? q, [FromQuery] bool regex, [FromQuery] bool ci, CancellationToken ct)
    {
        if (_options.LokiUrl.Length == 0)
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await Response.WriteAsync("loki is not configured\n");
            return;
        }
        var selector = SelectorFor(id, out var error);
        if (selector is null)
        {
            Response.StatusCode = error is ObjectResult o ? o.StatusCode ?? 400 : 400;
            await Response.WriteAsync("logs are not available for this service\n");
            return;
        }

        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Accel-Buffering"] = "no";

        var backoffSeconds = 1;
        while (!ct.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            try
            {
                await ws.ConnectAsync(_loki.TailUri(selector, q, regex, ci), ct);
                backoffSeconds = 1;
                await Response.WriteAsync(": connected\n\n", ct);
                await Response.Body.FlushAsync(ct);

                var buffer = new byte[16 * 1024];
                using var payload = new MemoryStream();
                while (!ct.IsCancellationRequested)
                {
                    payload.SetLength(0);
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                        if (result.MessageType == WebSocketMessageType.Close) break;
                        payload.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);
                    if (result.MessageType == WebSocketMessageType.Close) break;

                    await Response.WriteAsync("data: ", ct);
                    await Response.WriteAsync(Encoding.UTF8.GetString(payload.GetBuffer(), 0, (int)payload.Length), ct);
                    await Response.WriteAsync("\n\n", ct);
                    await Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Loki tail connection lost for {Id}; reconnecting", id);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            backoffSeconds = Math.Min(backoffSeconds * 2, 15);
        }
    }

    /// <summary>
    /// The containers whose logs the service matches: the distinct
    /// container_name values across the service's Loki streams.
    /// </summary>
    [HttpGet("services/{id}/logs/containers")]
    public async Task<IActionResult> LogContainers(string id, CancellationToken ct)
    {
        if (_options.LokiUrl.Length == 0) return LokiNotConfigured();
        var selector = SelectorFor(id, out var error);
        if (selector is null) return error!;

        try
        {
            var containers = await _loki.QueryContainerNamesAsync(selector, ct);
            return Ok(new { containers });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Loki container lookup failed for {Id}", id);
            return StatusCode(502, new { error = "loki unreachable" });
        }
    }

    // ---- helpers ----

    /// <summary>Builds the Loki stream selector for a service id, or null with
    /// an error result when the service is unknown or has no logs.</summary>
    private string? SelectorFor(string id, out IActionResult? error)
    {
        error = null;
        var svc = _reader.ReadService(id);
        if (svc is null)
        {
            error = NotFound(new { error = "service not found" });
            return null;
        }

        switch (svc.Group)
        {
            case "containers":
                var plus = id.IndexOf('+');
                if (plus > 0)
                {
                    var host = id[..plus];
                    var name = id[(plus + 1)..];
                    if (!SafeName().IsMatch(host) || !SafeName().IsMatch(name)) break;
                    return $"container_name=\"{name}\", instance=\"{host}\"";
                }
                if (!SafeName().IsMatch(id)) break;
                return $"container_name=\"{id}\", source=~\".+-docker\"";
            case "kubernetes":
                // Pod names are "<workload>-<hash>-<suffix>" (Deployment) or
                // "<workload>-<ordinal>" (StatefulSet); the anchored pattern
                // keeps sibling workloads sharing a prefix out (ablapi does
                // not match ablapi-web's pods).
                if (!SafeName().IsMatch(id)) break;
                return $"job=\"loki.source.kubernetes.pods\", pod=~\"{id}-[a-z0-9]+-[a-z0-9]+|{id}-[0-9]+\"";
            case "hosts":
                if (!SafeName().IsMatch(id)) break;
                return $"job=\"loki.source.journal.journal\", instance=\"{id}\"";
            default:
                error = BadRequest(new { error = "logs are not available for this service" });
                return null;
        }

        error = BadRequest(new { error = "invalid service id for logs" });
        return null;
    }

    /// <summary>Narrows a selector to one container (`container_name=&lt;name&gt;`
    /// appended), or returns it unchanged when no container is given. Null with
    /// an error result for names the selector syntax can't carry.</summary>
    private string? WithContainer(string? selector, string? container, out IActionResult? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(container)) return selector;
        if (!SafeName().IsMatch(container))
        {
            error = BadRequest(new { error = "invalid container name" });
            return null;
        }
        return selector + ", container_name=\"" + container + "\"";
    }

    private IActionResult LokiNotConfigured() =>
        StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "loki is not configured" });
}
