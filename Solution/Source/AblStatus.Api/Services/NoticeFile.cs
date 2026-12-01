using System.Text.Json;
using AblStatus.Core.Models;

namespace AblStatus.Api.Services;

/// <summary>
/// Serves the status banner from a mounted JSON file, hot-reloading it when
/// the file changes. Format: {"message": "...", "status": "degraded"} —
/// "status" is optional and defaults to "degraded". A missing or empty file
/// means no banner.
/// </summary>
public sealed class NoticeFile(ILogger<NoticeFile> logger)
{
    private const string Path = "/data/notice.json";

    private readonly ILogger<NoticeFile> _logger = logger;
    private readonly Lock _lock = new();
    private (long Mtime, long Length)? _key;
    private Notice? _last;

    public Notice? Get()
    {
        lock (_lock)
        {
            FileInfo info;
            try
            {
                info = new FileInfo(Path);
                if (!info.Exists)
                {
                    _key = null;
                    _last = null;
                    return null;
                }
            }
            catch
            {
                return _last;
            }

            var key = (info.LastWriteTimeUtc.Ticks, info.Length);
            if (_key == key)
            {
                return _last;
            }

            try
            {
                var text = File.ReadAllText(Path);
                if (string.IsNullOrWhiteSpace(text))
                {
                    _key = key;
                    _last = null;
                    return null;
                }

                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                var message = root.TryGetProperty("message", out var m) ? m.GetString()?.Trim() : null;
                if (string.IsNullOrEmpty(message))
                {
                    _key = key;
                    _last = null;
                    return null;
                }

                var status = Status.Degraded;
                if (root.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String)
                {
                    status = ParseStatus(s.GetString() ?? "");
                }

                _key = key;
                _last = new Notice { Message = message, Status = status };
                return _last;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // Invalid JSON (e.g. a partially written file) — keep serving
                // the last good value.
                _logger.LogWarning(ex, "Failed to read notice file {Path}; keeping previous value", Path);
                return _last;
            }
        }
    }

    private static Status ParseStatus(string s) => s.ToLowerInvariant() switch
    {
        "up" => Status.Up,
        "degraded" => Status.Degraded,
        "down" => Status.Down,
        _ => Status.Unknown,
    };
}
