using System.Text.RegularExpressions;
using Sievra.Contracts;
using Sievra.Contracts.SyncExecution;
using Sievra.Shared.Kernel.Abstractions;

namespace Sievra.Infrastructure.Sync;

public interface IDaemonLogBuffer
{
    void Add(string level, string message);
    IReadOnlyList<DaemonLogEntryDto> GetLogs(string? levelFilter = null, string? search = null);
    void Clear();
}

public sealed partial class DaemonLogBuffer(
    ISystemClock clock,
    IRollingFileLogWriter? fileLogWriter = null) : IDaemonLogBuffer
{
    private readonly Lock _syncRoot = new();
    private readonly Queue<DaemonLogEntryDto> _entries = new(SievraConstants.MaxDaemonLogEntries);

    public void Add(string level, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var stripped = StripAnsiEscapeCodes(message).Trim();
        if (string.IsNullOrWhiteSpace(stripped))
        {
            return;
        }

        var normalizedLevel = NormalizeLevel(level);
        var sanitized = ScrubSecrets(stripped);
        var entry = new DaemonLogEntryDto(clock.Now, normalizedLevel, sanitized);

        lock (_syncRoot)
        {
            while (_entries.Count >= SievraConstants.MaxDaemonLogEntries)
            {
                _entries.Dequeue();
            }

            _entries.Enqueue(entry);
        }

        fileLogWriter?.Write(entry.TimestampLocal, entry.Level, entry.Message);
    }

    public IReadOnlyList<DaemonLogEntryDto> GetLogs(string? levelFilter = null, string? search = null)
    {
        DaemonLogEntryDto[] snapshot;
        lock (_syncRoot)
        {
            snapshot = [.. _entries];
        }

        IEnumerable<DaemonLogEntryDto> query = snapshot;

        if (!string.IsNullOrWhiteSpace(levelFilter)
            && !levelFilter.Equals("All", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(e => e.Level.Equals(levelFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(e =>
                e.Message.Contains(term, StringComparison.OrdinalIgnoreCase)
                || e.Level.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        return query.ToList();
    }

    public void Clear()
    {
        lock (_syncRoot)
        {
            _entries.Clear();
        }
    }

    private static string NormalizeLevel(string level) => level?.ToLowerInvariant() switch
    {
        "warn" or "warning" => SievraConstants.LogLevels.Warn,
        "error" or "err" or "fatal" => SievraConstants.LogLevels.Error,
        _ => SievraConstants.LogLevels.Info
    };

    public static string StripAnsiEscapeCodes(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        return AnsiEscapeRegex().Replace(input, string.Empty);
    }

    public static string ScrubSecrets(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input ?? string.Empty;
        }

        var scrubbed = JsonSecretRegex().Replace(input, "\"$1\":\"[REDACTED]\"");
        scrubbed = EnvOrAuthSecretRegex().Replace(scrubbed, "$1=[REDACTED]");
        return scrubbed;
    }

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscapeRegex();

    [GeneratedRegex("\"(access_token|refresh_token|client_secret|pass|password|token)\"\\s*:\\s*\"[^\"]*\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JsonSecretRegex();

    [GeneratedRegex("(RCLONE_CONFIG_PASS|RCLONE_RC_PASS|RCLONE_DRIVE_CLIENT_SECRET|Authorization)\\s*[=:]\\s*(?:(?:Basic|Bearer)[ \\t]+)?\\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EnvOrAuthSecretRegex();
}
