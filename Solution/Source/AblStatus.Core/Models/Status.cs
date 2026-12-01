namespace AblStatus.Core.Models;

/// <summary>
/// The health state of a service, group or the whole system.
/// Serialized to/from JSON as a lower-case string (up / degraded / down / unknown).
/// </summary>
public enum Status
{
    Up,
    Degraded,
    Down,
    Unknown,
}

public static class StatusExt
{
    /// <summary>Orders statuses from best to worst.</summary>
    public static int Severity(this Status status) => status switch
    {
        Status.Up => 0,
        Status.Degraded => 1,
        Status.Down => 2,
        _ => 3,
    };

    /// <summary>Returns the worse of two statuses.</summary>
    public static Status Worse(this Status a, Status b) => a.Severity() >= b.Severity() ? a : b;
}
