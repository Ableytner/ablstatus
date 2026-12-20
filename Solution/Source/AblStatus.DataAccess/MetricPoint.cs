using System.Text.Json.Serialization;

namespace AblStatus.DataAccess;

/// <summary>One sample in a time series.</summary>
public class MetricPoint
{
    [JsonPropertyName("t")]
    public DateTime Timestamp { get; set; }

    [JsonPropertyName("v")]
    public double? Value { get; set; }
}

/// <summary>A named time series.</summary>
public class Series
{
    public string Name { get; set; } = "";
    public string? Unit { get; set; }
    public List<MetricPoint> Points { get; set; } = new();
}
