using System.Globalization;
using System.Text;
using Sievra.Contracts;
using Sievra.Shared.Kernel.Paths;

namespace Sievra.Infrastructure.Sync;

public interface IRollingFileLogWriter
{
    void Write(DateTime timestampLocal, string level, string message);
}

public sealed class RollingFileLogWriter : IRollingFileLogWriter
{
    public const long DefaultMaxFileSizeBytes = 2L * 1024L * 1024L;
    public const int DefaultMaxRetainedFiles = 5;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly AppPaths _appPaths;
    private readonly long _maxFileSizeBytes;
    private readonly int _maxRetainedFiles;
    private readonly Lock _syncRoot = new();
    private long _rotationSequence;

    public RollingFileLogWriter(
        AppPaths appPaths,
        long maxFileSizeBytes = DefaultMaxFileSizeBytes,
        int maxRetainedFiles = DefaultMaxRetainedFiles)
    {
        ArgumentNullException.ThrowIfNull(appPaths);
        _appPaths = appPaths;
        _maxFileSizeBytes = Math.Max(128L, maxFileSizeBytes);
        _maxRetainedFiles = Math.Max(1, maxRetainedFiles);
    }

    public void Write(DateTime timestampLocal, string level, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var stripped = DaemonLogBuffer.StripAnsiEscapeCodes(message).Trim();
        if (string.IsNullOrWhiteSpace(stripped))
        {
            return;
        }

        var normalizedLevel = NormalizeLevel(level);
        var sanitized = DaemonLogBuffer.ScrubSecrets(stripped)
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');

        var formattedLine = string.Create(
            CultureInfo.InvariantCulture,
            $"[{timestampLocal:yyyy-MM-dd HH:mm:ss}] [{normalizedLevel.ToUpperInvariant()}] {sanitized}{Environment.NewLine}");

        var lineBytes = Utf8NoBom.GetBytes(formattedLine);

        lock (_syncRoot)
        {
            try
            {
                var logsDir = _appPaths.LogsDir;
                Directory.CreateDirectory(logsDir);

                var dateStamp = timestampLocal.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                var activePath = Path.Combine(logsDir, $"sievra-{dateStamp}.log");
                var rotated = false;
                var createdNewActiveFile = !File.Exists(activePath);

                if (!createdNewActiveFile)
                {
                    var currentLength = new FileInfo(activePath).Length;
                    if (currentLength >= _maxFileSizeBytes
                        || (currentLength > 0 && currentLength + lineBytes.Length > _maxFileSizeBytes))
                    {
                        var archivePath = AllocateUniqueArchivePath(logsDir, dateStamp, timestampLocal);
                        File.Move(activePath, archivePath, overwrite: false);
                        rotated = true;
                        createdNewActiveFile = true;
                    }
                }

                using (var stream = new FileStream(activePath, FileMode.Append, FileAccess.Write, FileShare.Read))
                {
                    stream.Write(lineBytes, 0, lineBytes.Length);
                    stream.Flush();
                }

                if (rotated || createdNewActiveFile)
                {
                    PruneOldLogFiles(logsDir, activePath);
                }
            }
            catch
            {
                // Strictly best-effort non-throwing file logging.
            }
        }
    }

    private string AllocateUniqueArchivePath(string logsDir, string dateStamp, DateTime timestampLocal)
    {
        var timeStamp = timestampLocal.ToString("HHmmss-fff", CultureInfo.InvariantCulture);
        while (true)
        {
            var seq = ++_rotationSequence;
            var candidate = Path.Combine(logsDir, $"sievra-{dateStamp}-{timeStamp}-{seq:D4}.log");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private void PruneOldLogFiles(string logsDir, string activePath)
    {
        var logFiles = Directory.GetFiles(logsDir, "sievra-*.log");
        if (logFiles.Length <= _maxRetainedFiles)
        {
            return;
        }

        var maxArchivesToKeep = Math.Max(0, _maxRetainedFiles - 1);
        var archives = new List<FileInfo>(logFiles.Length);

        foreach (var path in logFiles)
        {
            if (string.Equals(path, activePath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                archives.Add(new FileInfo(path));
            }
            catch
            {
                // Ignore transient filesystem errors during pruning.
            }
        }

        if (archives.Count <= maxArchivesToKeep)
        {
            return;
        }

        archives.Sort(static (a, b) =>
        {
            var timeCmp = a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc);
            return timeCmp != 0
                ? timeCmp
                : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        var excess = archives.Count - maxArchivesToKeep;
        for (var i = 0; i < excess; i++)
        {
            try
            {
                archives[i].Delete();
            }
            catch
            {
                // Best-effort pruning; ignore locked files.
            }
        }
    }

    private static string NormalizeLevel(string? level) => level?.ToLowerInvariant() switch
    {
        "warn" or "warning" => SievraConstants.LogLevels.Warn,
        "error" or "err" or "fatal" => SievraConstants.LogLevels.Error,
        _ => SievraConstants.LogLevels.Info
    };
}
