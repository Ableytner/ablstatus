namespace AblStatus.Core.Models;

/// <summary>
/// A single named measurement for a service or the whole system.
/// <see cref="Name"/> is the machine key (used to build the series key and to
/// look the metric up in the frontend). <see cref="Label"/> is the human label
/// shown in column headers / chart titles, and <see cref="Format"/> tells the
/// frontend how to render the value ("pct", "num", "ms", "s", "w", "c", "d",
/// "reqs").
/// </summary>
public class Metric
{
    public string Name { get; set; } = "";
    public double Value { get; set; }
    /// <summary>
    /// Optional second value, used by composite formats such as "frac"
    /// (rendered as <c>Value/Value2</c>, e.g. "3/3" replicas/wanted).
    /// </summary>
    public double? Value2 { get; set; }
    public string? Unit { get; set; }
    public string? Label { get; set; }
    public string? Format { get; set; }
    /// <summary>
    /// Optional human-readable detail shown on hover (the cell's `title`).
    /// E.g. a host RAM cell shows "42.3 GB / 64.0 GB" while the value is "66%".
    /// </summary>
    public string? Detail { get; set; }
    /// <summary>
    /// Persisted for chart tooltips but not rendered as a stat card / column /
    /// chart panel (e.g. the byte actuals behind a percentage series).
    /// </summary>
    public bool Hidden { get; set; }
    /// <summary>
    /// Rendered as a stat card only — no chart panel on the service detail
    /// page (e.g. a retention-window aggregate with no meaningful per-range history).
    /// </summary>
    public bool CardOnly { get; set; }
}
