namespace AblStatus.Core.Models;

/// <summary>
/// The health state of a service, group or the whole system.
/// Serialized to/from JSON as a lower-case string (up / degraded / down / unknown / deleted).
/// </summary>
public enum Status
{
    Up,
    Degraded,
    Down,
    Unknown,
    /// <summary>
    /// The service no longer exists (deleted). Never part of group/overall
    /// aggregation — it is only ever rendered on its own detail page, with its
    /// last stored data.
    /// </summary>
    Deleted,
}

public static class StatusExt
{
    /// <summary>Orders statuses from best to worst. Deleted is never aggregated,
    /// so its rank only matters if one ever leaks into a group (it surfaces
    /// rather than hides).</summary>
    public static int Severity(this Status status) => status switch
    {
        Status.Up => 0,
        Status.Degraded => 1,
        Status.Down => 2,
        Status.Unknown => 3,
        _ => 4,
    };

    /// <summary>Returns the worse of two statuses.</summary>
    public static Status Worse(this Status a, Status b) => a.Severity() >= b.Severity() ? a : b;
}
