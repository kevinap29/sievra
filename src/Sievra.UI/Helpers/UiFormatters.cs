using System.Globalization;
using Sievra.Contracts;

namespace Sievra.UI.Helpers;

public static class UiFormatters
{
    public static string FormatBytes(long? bytes)
    {
        if (!bytes.HasValue)
        {
            return "--";
        }

        double value = Math.Max(0L, bytes.Value);
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var unitIndex = 0;

        while (value >= 1024d && unitIndex < units.Length - 1)
        {
            value /= 1024d;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{value:0} {units[unitIndex]}"
            : value >= 100
                ? $"{value:0} {units[unitIndex]}"
                : $"{value:0.#} {units[unitIndex]}";
    }

    public static string FormatGigabytesCompact(long bytes)
    {
        var gb = Math.Max(0d, bytes) / (1024d * 1024d * 1024d);
        if (gb >= 1000d)
        {
            return $"{gb / 1024d:0.#}T";
        }

        return gb >= 10d ? $"{gb:0}G" : $"{gb:0.#}G";
    }

    public static string FormatRelativeTime(DateTime? utc)
    {
        if (!utc.HasValue)
        {
            return "Never";
        }

        var normalized = utc.Value.Kind == DateTimeKind.Utc
            ? utc.Value
            : utc.Value.ToUniversalTime();

        var delta = DateTime.UtcNow - normalized;
        if (delta.TotalSeconds < 45)
        {
            return "Just now";
        }

        if (delta.TotalMinutes < 60)
        {
            var mins = (int)Math.Round(delta.TotalMinutes);
            return mins == 1 ? "1 min ago" : $"{mins} mins ago";
        }

        if (delta.TotalHours < 24)
        {
            var hrs = (int)Math.Round(delta.TotalHours);
            return hrs == 1 ? "1 hour ago" : $"{hrs} hours ago";
        }

        return normalized.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    public static string FormatTimestamp(DateTime? utc)
    {
        if (!utc.HasValue)
        {
            return "--";
        }

        var local = utc.Value.Kind == DateTimeKind.Utc
            ? utc.Value.ToLocalTime()
            : utc.Value;

        return local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    public static string FormatDuration(DateTime startedUtc, DateTime? finishedUtc)
    {
        if (!finishedUtc.HasValue)
        {
            return "Running...";
        }

        var span = finishedUtc.Value - startedUtc;
        if (span.TotalSeconds < 1)
        {
            return "< 1s";
        }

        if (span.TotalMinutes < 1)
        {
            return $"{span.TotalSeconds:0.#}s";
        }

        return $"{(int)span.TotalMinutes}m {span.Seconds}s";
    }

    public static string GetDirectionLabel(string? direction) => direction?.ToLowerInvariant() switch
    {
        SievraConstants.SyncDirections.Bisync => "2-Way Bisync",
        SievraConstants.SyncDirections.UploadCopy => "1-Way Upload (Copy)",
        SievraConstants.SyncDirections.UploadMirror => "1-Way Upload (Mirror)",
        SievraConstants.SyncDirections.DownloadCopy => "1-Way Download (Copy)",
        SievraConstants.SyncDirections.DownloadMirror => "1-Way Download (Mirror)",
        _ => direction ?? "2-Way Bisync"
    };

    public static string GetDirectionArrow(string? direction) => direction?.ToLowerInvariant() switch
    {
        SievraConstants.SyncDirections.UploadCopy or SievraConstants.SyncDirections.UploadMirror => "→",
        SievraConstants.SyncDirections.DownloadCopy or SievraConstants.SyncDirections.DownloadMirror => "←",
        _ => "↔"
    };

    public static bool IsMirrorDirection(string? direction)
        => string.Equals(direction, SievraConstants.SyncDirections.UploadMirror, StringComparison.OrdinalIgnoreCase)
           || string.Equals(direction, SievraConstants.SyncDirections.DownloadMirror, StringComparison.OrdinalIgnoreCase);

    public static string GetProviderIcon(string? providerType) => providerType?.ToLowerInvariant() switch
    {
        SievraConstants.ProviderTypes.Drive => "cloud",
        SievraConstants.ProviderTypes.Smb => "hard-drive",
        SievraConstants.ProviderTypes.Local => "usb",
        _ => "server"
    };

    public static string GetConflictPolicyLabel(string? policy) => policy?.ToLowerInvariant() switch
    {
        SievraConstants.ConflictPolicies.None => "Keep Both (none)",
        SievraConstants.ConflictPolicies.Newer => "Newer Wins",
        SievraConstants.ConflictPolicies.Larger => "Larger Wins",
        SievraConstants.ConflictPolicies.Path1 => "Local Wins",
        _ => policy ?? "Keep Both (none)"
    };

    public static string GetIntervalLabel(int minutes) => minutes switch
    {
        <= 0 => "Manual / Watcher only",
        60 => "Every 1 hour",
        _ => $"Every {minutes} min"
    };

    public static string ExtractFolderName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "Folder";
        }

        var trimmed = path.Trim().TrimEnd('\\', '/');
        if (trimmed.Length == 2 && trimmed[1] == ':')
        {
            return trimmed[..1];
        }

        var idx = trimmed.LastIndexOfAny(['\\', '/']);
        var leaf = idx >= 0 ? trimmed[(idx + 1)..] : trimmed;
        return string.IsNullOrWhiteSpace(leaf) ? "Folder" : leaf;
    }

    public static IReadOnlyList<(string Label, string FullPath)> SplitPathSegments(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return [];
        }

        var trimmed = fullPath.Trim().TrimEnd('\\');
        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return [(trimmed, trimmed + "\\")];
        }

        var parts = trimmed.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var result = new List<(string Label, string FullPath)>(parts.Length);
        var current = string.Empty;

        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (i == 0 && part.EndsWith(':'))
            {
                current = part;
                result.Add((part, part + "\\"));
            }
            else
            {
                current = string.IsNullOrEmpty(current) ? part : $"{current}\\{part}";
                result.Add((part, current));
            }
        }

        return result;
    }

    public static string? GetParentDirectory(string? fullPath)
    {
        var segments = SplitPathSegments(fullPath);
        return segments.Count <= 1 ? null : segments[^2].FullPath;
    }

    public static bool IsIgnoreFileName(string? name)
        => !string.IsNullOrWhiteSpace(name)
           && SievraConstants.SupportedIgnoreFiles.Any(f => f.Equals(name, StringComparison.OrdinalIgnoreCase));

    public static string ShortenHash(string? hash, int length = 12)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return "none";
        }

        return hash.Length <= length ? hash : hash[..length] + "…";
    }
}
