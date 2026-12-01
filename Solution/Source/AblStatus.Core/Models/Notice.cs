namespace AblStatus.Core.Models;

/// <summary>A banner message supplied by a mounted file.</summary>
public class Notice
{
    public string Message { get; set; } = "";
    /// <summary>The status this notice implies.</summary>
    public Status Status { get; set; }
}
