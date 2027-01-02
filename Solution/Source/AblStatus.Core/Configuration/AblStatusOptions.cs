using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace AblStatus.Core.Configuration;

/// <summary>
/// Runtime configuration for the status service. Bound from the "AblStatus"
/// configuration section (appsettings.json + environment variables). Durations
/// are single-segment strings ("30s", "24h", "7d").
/// </summary>
public sealed class AblStatusOptions
{
    public const string SectionName = "AblStatus";

    /// <summary>Prometheus-compatible API base URL.</summary>
    public string PrometheusUrl { get; set; } = "";

    /// <summary>Loki API base URL; empty disables the logs features.</summary>
    public string LokiUrl { get; set; } = "";

    /// <summary>Collection interval, e.g. "30s".</summary>
    public string Interval { get; set; } = "30s";

    /// <summary>Retention for metric history, e.g. "7d".</summary>
    public string PruneAfter { get; set; } = "7d";

    /// <summary>Grace period after a restart/scale/recreate event during which the service stays degraded, e.g. "1h".</summary>
    public string RestartGrace { get; set; } = "1h";

    public TimeSpan IntervalDuration => ParseDuration(Interval, TimeSpan.FromSeconds(30));
    public TimeSpan PruneAfterDuration => ParseDuration(PruneAfter, TimeSpan.FromDays(7));
    public TimeSpan RestartGraceDuration => ParseDuration(RestartGrace, TimeSpan.FromHours(1));

    /// <summary>
    /// Fails fast on invalid configuration: the dashboard renders a fixed 24h
    /// range, so the retention window must cover at least a full day.
    /// </summary>
    public void Validate()
    {
        if (PruneAfterDuration < TimeSpan.FromHours(24))
        {
            throw new InvalidOperationException(
                $"AblStatus:PruneAfter ('{PruneAfter}') must be at least 24h — the dashboard " +
                "renders a fixed 24h range and needs a full day of retained data. " +
                "Set ABLSTATUS_PRUNE_AFTER to 24h or more.");
        }
    }

    /// <summary>Binds options from configuration, applying ABLSTATUS_* env overrides.</summary>
    public static AblStatusOptions Load(IConfiguration config)
    {
        var o = new AblStatusOptions();
        config.GetSection(SectionName).Bind(o);

        o.PrometheusUrl = Env("ABLSTATUS_PROMETHEUS_URL") ?? o.PrometheusUrl;
        o.LokiUrl = Env("ABLSTATUS_LOKI_URL") ?? o.LokiUrl;
        o.Interval = Env("ABLSTATUS_INTERVAL") ?? o.Interval;
        o.PruneAfter = Env("ABLSTATUS_PRUNE_AFTER") ?? o.PruneAfter;
        o.RestartGrace = Env("ABLSTATUS_RESTART_GRACE") ?? o.RestartGrace;

        return o;
    }

    private static string? Env(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(v) ? null : v;
    }

    /// <summary>
    /// Parses a duration string, returning <paramref name="fallback"/> when the
    /// input is missing or invalid.
    /// </summary>
    public static TimeSpan ParseDuration(string s, TimeSpan fallback) =>
        TryParseDuration(s, out var d) ? d : fallback;

    /// <summary>
    /// Strictly parses a single-segment duration: a number followed by a unit,
    /// e.g. "30s", "1.5h", "24h", "7d". Returns false for anything that is not a valid
    /// duration. Compound durations ("1h30m") are not supported and return false.
    /// </summary>
    public static bool TryParseDuration(string s, out TimeSpan result)
    {
        result = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(s))
        {
            return false;
        }

        s = s.Trim();

        // Split into a leading numeric part and a trailing unit part.
        var i = 0;
        if (s[i] == '-')
        {
            i++;
        }
        var numStart = i;
        while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.'))
        {
            i++;
        }

        var numText = s[numStart..i];
        var unitText = s[i..];

        if (numText.Length == 0 || numText == "." || unitText.Length == 0)
        {
            return false;
        }

        if (!double.TryParse(numText, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return false;
        }

        TimeSpan magnitude;
        switch (unitText)
        {
            case "ns": magnitude = TimeSpan.FromTicks((long)(value * 100)); break;
            case "us" or "µs": magnitude = TimeSpan.FromTicks((long)(value * 10)); break;
            case "ms": magnitude = TimeSpan.FromMilliseconds(value); break;
            case "s": magnitude = TimeSpan.FromSeconds(value); break;
            case "m": magnitude = TimeSpan.FromMinutes(value); break;
            case "h": magnitude = TimeSpan.FromHours(value); break;
            case "d": magnitude = TimeSpan.FromDays(value); break;
            default: return false; // unknown unit
        }

        result = s[0] == '-' ? -magnitude : magnitude;
        return true;
    }
}
