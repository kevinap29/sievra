using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sievra.Contracts;
using Sievra.Contracts.SyncExecution;
using Sievra.Infrastructure.Security;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Paths;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Infrastructure.Rclone;

public sealed record DryRunParseResult(
    int TotalCopies,
    int TotalUpdates,
    int TotalDeletes,
    int TotalOther,
    long TotalBytes,
    bool ItemsTruncated,
    IReadOnlyList<DryRunChangeItemDto> Items,
    IReadOnlyList<string> Warnings);

public interface IRcloneDryRunService
{
    Task<Result<DryRunPreviewDto>> RunDryRunAsync(
        string pairName,
        SyncPayloadOptions options,
        CancellationToken ct = default);
}

public sealed partial class RcloneDryRunService(
    AppPaths appPaths,
    IDpapiKeyStore dpapiKeyStore,
    IDaemonLogBuffer logBuffer) : IRcloneDryRunService
{
    public const int DefaultMaxItems = 500;
    private const int MaxRetainedWarnings = 50;
    private const int MaxDiagnosticTailLines = 12;

    private static readonly TimeSpan DefaultDryRunTimeout = TimeSpan.FromMinutes(2);

    public async Task<Result<DryRunPreviewDto>> RunDryRunAsync(
        string pairName,
        SyncPayloadOptions options,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pairName);
        ArgumentNullException.ThrowIfNull(options);

        if (!File.Exists(appPaths.BundledRclonePath))
        {
            return Result<DryRunPreviewDto>.Failure(
                SievraConstants.ErrorCodes.DaemonOffline,
                $"Bundled rclone.exe not found at '{appPaths.BundledRclonePath}'. Run scripts/fetch-rclone.ps1 first.");
        }

        appPaths.EnsureDirectoriesExist();

        string masterKey;
        try
        {
            masterKey = await dpapiKeyStore.GetOrCreateMasterKeyAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var errMsg = $"Failed to initialize DPAPI master key for dry-run: {ex.Message}";
            logBuffer.Add(SievraConstants.LogLevels.Error, errMsg);
            return Result<DryRunPreviewDto>.Failure(SievraConstants.ErrorCodes.RcloneError, errMsg);
        }

        IReadOnlyList<string> cliArgs;
        try
        {
            cliArgs = RclonePayloadBuilder.BuildDryRunCliArguments(options, appPaths.RcloneConfigPath);
        }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException)
        {
            return Result<DryRunPreviewDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, ex.Message);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = appPaths.BundledRclonePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = appPaths.DataRoot
        };

        foreach (var arg in cliArgs)
        {
            startInfo.ArgumentList.Add(arg);
        }

        // Strip conflicting inherited rclone password env vars before injecting Sievra's DPAPI master key.
        RcloneEncryptionPromptDriver.SanitizeEncryptionProcessEnvironment(
            startInfo.Environment,
            includeConfigPass: false);
        startInfo.Environment["RCLONE_CONFIG_PASS"] = masterKey;

        logBuffer.Add(
            SievraConstants.LogLevels.Info,
            $"Starting rclone dry-run preview for [{pairName}] ({options.Direction}, resync={options.IsResync})...");

        var stopwatch = Stopwatch.StartNew();
        using var proc = new Process { StartInfo = startInfo };
        if (!proc.Start())
        {
            return Result<DryRunPreviewDto>.Failure(
                SievraConstants.ErrorCodes.RcloneError,
                "Failed to launch rclone dry-run process.");
        }

        using var jobObject = OperatingSystem.IsWindows()
            ? TryBindDryRunProcessToJobObject(proc, logBuffer)
            : null;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DefaultDryRunTimeout);
        using var killReg = timeoutCts.Token.Register(() => KillSafely(proc));

        var accumulator = new DryRunLogAccumulator(DefaultMaxItems);
        var diagnosticTail = new Queue<string>(MaxDiagnosticTailLines);
        var syncGate = new Lock();

        async Task PumpStreamAsync(StreamReader reader, bool recordDiagnosticTail)
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                lock (syncGate)
                {
                    accumulator.ProcessLine(line);
                    if (recordDiagnosticTail && !string.IsNullOrWhiteSpace(line))
                    {
                        if (diagnosticTail.Count >= MaxDiagnosticTailLines)
                        {
                            diagnosticTail.Dequeue();
                        }

                        diagnosticTail.Enqueue(line);
                    }
                }
            }
        }

        var stdoutTask = PumpStreamAsync(proc.StandardOutput, recordDiagnosticTail: false);
        var stderrTask = PumpStreamAsync(proc.StandardError, recordDiagnosticTail: true);

        try
        {
            await Task.WhenAll(stdoutTask, stderrTask, proc.WaitForExitAsync(timeoutCts.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            KillSafely(proc);
            var msg = ct.IsCancellationRequested
                ? $"Dry-run preview for [{pairName}] was cancelled."
                : $"Dry-run preview for [{pairName}] timed out after {(int)DefaultDryRunTimeout.TotalMinutes} minutes.";
            logBuffer.Add(SievraConstants.LogLevels.Warn, msg);
            return Result<DryRunPreviewDto>.Failure(SievraConstants.ErrorCodes.RcloneError, msg);
        }
        finally
        {
            KillSafely(proc);
        }

        stopwatch.Stop();
        var parsed = accumulator.Build();

        if (proc.ExitCode != 0)
        {
            var rawErr = ExtractFailureDiagnostic(diagnosticTail, parsed.Warnings, proc.ExitCode);
            var safeErr = RcloneEncryptionPromptDriver.SanitizeDiagnosticOutput(rawErr, masterKey).Trim();
            if (string.IsNullOrWhiteSpace(safeErr))
            {
                safeErr = $"rclone dry-run exited with code {proc.ExitCode}.";
            }

            logBuffer.Add(SievraConstants.LogLevels.Error, $"Dry-run preview failed for [{pairName}]: {safeErr}");
            return Result<DryRunPreviewDto>.Failure(SievraConstants.ErrorCodes.RcloneError, safeErr);
        }

        var durationSeconds = Math.Round(stopwatch.Elapsed.TotalSeconds, 2);
        logBuffer.Add(
            SievraConstants.LogLevels.Info,
            $"Dry-run preview for [{pairName}] completed in {durationSeconds.ToString("0.##", CultureInfo.InvariantCulture)}s " +
            $"({parsed.TotalCopies} copy, {parsed.TotalUpdates} update, {parsed.TotalDeletes} delete, {parsed.TotalOther} other).");

        var preview = new DryRunPreviewDto(
            SyncPairId: options.SyncPairId,
            PairName: pairName,
            Direction: options.Direction,
            IsResync: options.IsResync,
            TotalCopies: parsed.TotalCopies,
            TotalUpdates: parsed.TotalUpdates,
            TotalDeletes: parsed.TotalDeletes,
            TotalOther: parsed.TotalOther,
            TotalBytes: parsed.TotalBytes,
            ItemsTruncated: parsed.ItemsTruncated,
            Items: parsed.Items,
            Warnings: parsed.Warnings,
            DurationSeconds: durationSeconds);

        return Result<DryRunPreviewDto>.Success(preview);
    }

    public static DryRunParseResult ParseDryRunJsonLines(
        IEnumerable<string> lines,
        int maxItems = DefaultMaxItems)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var accumulator = new DryRunLogAccumulator(Math.Max(0, maxItems));
        foreach (var line in lines)
        {
            accumulator.ProcessLine(line);
        }

        return accumulator.Build();
    }

    private static string ExtractFailureDiagnostic(
        Queue<string> diagnosticTail,
        IReadOnlyList<string> warnings,
        int exitCode)
    {
        if (warnings.Count > 0)
        {
            return warnings[^1];
        }

        var tail = diagnosticTail.ToArray();
        for (var i = tail.Length - 1; i >= 0; i--)
        {
            var trimmed = tail[i].Trim();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object
                        && doc.RootElement.TryGetProperty("msg", out var msgProp)
                        && msgProp.ValueKind == JsonValueKind.String)
                    {
                        var msg = DaemonLogBuffer.StripAnsiEscapeCodes(msgProp.GetString()).Trim();
                        if (!string.IsNullOrWhiteSpace(msg))
                        {
                            return msg;
                        }
                    }
                }
                catch
                {
                    // Fall through to raw line text.
                }
            }

            var cleanedLine = DaemonLogBuffer.StripAnsiEscapeCodes(trimmed).Trim();
            if (!string.IsNullOrWhiteSpace(cleanedLine))
            {
                return cleanedLine;
            }
        }

        return $"rclone dry-run exited with code {exitCode}.";
    }

    [SupportedOSPlatform("windows")]
    private static WindowsJobObject? TryBindDryRunProcessToJobObject(Process proc, IDaemonLogBuffer logBuffer)
    {
        WindowsJobObject? jobObject = null;
        try
        {
            jobObject = new WindowsJobObject();
            jobObject.AssignProcess(proc);
            return jobObject;
        }
        catch (Exception ex)
        {
            jobObject?.Dispose();
            logBuffer.Add(SievraConstants.LogLevels.Warn, $"Windows Job Object warning (Dry-Run): {ex.Message}");
            return null;
        }
    }

    private static void KillSafely(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore errors if process already exited.
        }
    }

    private static long? TryExtractSizeBytes(JsonElement root, string msg)
    {
        if (root.TryGetProperty("size", out var sizeProp))
        {
            if (sizeProp.ValueKind == JsonValueKind.Number)
            {
                if (sizeProp.TryGetInt64(out var intSize) && intSize >= 0)
                {
                    return intSize;
                }

                if (sizeProp.TryGetDouble(out var dblSize) && dblSize >= 0 && !double.IsNaN(dblSize) && !double.IsInfinity(dblSize))
                {
                    return (long)Math.Round(dblSize);
                }
            }
            else if (sizeProp.ValueKind == JsonValueKind.String
                     && long.TryParse(sizeProp.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedStrSize)
                     && parsedStrSize >= 0)
            {
                return parsedStrSize;
            }
        }

        if (!string.IsNullOrWhiteSpace(msg))
        {
            var match = InlineSizeRegex().Match(msg);
            if (match.Success
                && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                && value >= 0)
            {
                var unit = match.Groups[2].Value.Trim().ToLowerInvariant();
                var multiplier = unit switch
                {
                    "" or "b" => 1d,
                    "ki" or "kib" => 1024d,
                    "mi" or "mib" => 1024d * 1024d,
                    "gi" or "gib" => 1024d * 1024d * 1024d,
                    "ti" or "tib" => 1024d * 1024d * 1024d * 1024d,
                    "k" or "kb" => 1000d,
                    "m" or "mb" => 1_000_000d,
                    "g" or "gb" => 1_000_000_000d,
                    "t" or "tb" => 1_000_000_000_000d,
                    _ => -1d
                };

                if (multiplier > 0)
                {
                    var scaled = value * multiplier;
                    if (scaled <= long.MaxValue)
                    {
                        return (long)Math.Round(scaled);
                    }
                }
            }
        }

        return null;
    }

    private static string? ClassifyDryRunAction(string msg, string? objectType)
    {
        if (string.IsNullOrWhiteSpace(msg))
        {
            return null;
        }

        var lower = msg.ToLowerInvariant();
        if (lower.Contains("unchanged", StringComparison.Ordinal)
            || lower.Contains("excluded", StringComparison.Ordinal))
        {
            return null;
        }

        if (lower.Contains("directory", StringComparison.Ordinal)
            || lower.Contains("mkdir", StringComparison.Ordinal)
            || lower.Contains("rmdir", StringComparison.Ordinal))
        {
            return SievraConstants.DryRunActions.Directory;
        }

        if (lower.Contains("delete", StringComparison.Ordinal)
            || lower.Contains("remove", StringComparison.Ordinal)
            || lower.Contains("purge", StringComparison.Ordinal))
        {
            return SievraConstants.DryRunActions.Delete;
        }

        if (lower.Contains("move", StringComparison.Ordinal)
            || lower.Contains("rename", StringComparison.Ordinal))
        {
            return SievraConstants.DryRunActions.Move;
        }

        if (lower.Contains("update", StringComparison.Ordinal)
            || lower.Contains("replace", StringComparison.Ordinal)
            || lower.Contains("modtime", StringComparison.Ordinal)
            || lower.Contains("modification time", StringComparison.Ordinal)
            || lower.Contains("overwrite", StringComparison.Ordinal))
        {
            return SievraConstants.DryRunActions.Update;
        }

        if (lower.Contains("copy", StringComparison.Ordinal)
            || lower.Contains("copied", StringComparison.Ordinal)
            || lower.Contains("upload", StringComparison.Ordinal)
            || lower.Contains("download", StringComparison.Ordinal)
            || lower.Contains("transfer", StringComparison.Ordinal))
        {
            return SievraConstants.DryRunActions.Copy;
        }

        if (objectType is not null
            && objectType.EndsWith("Dir", StringComparison.OrdinalIgnoreCase)
            && (lower.Contains("skipped", StringComparison.Ordinal) || lower.Contains("dry-run", StringComparison.Ordinal)))
        {
            return SievraConstants.DryRunActions.Directory;
        }

        if (lower.Contains("dry-run", StringComparison.Ordinal)
            || lower.Contains("dry run", StringComparison.Ordinal)
            || lower.Contains("skipped", StringComparison.Ordinal))
        {
            return SievraConstants.DryRunActions.Other;
        }

        return null;
    }

    [GeneratedRegex(@"\(size\s+([0-9]+(?:\.[0-9]+)?)\s*([KMGTPE]?i?B?)?\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InlineSizeRegex();

    private sealed class DryRunLogAccumulator(int maxItems)
    {
        private readonly List<DryRunChangeItemDto> _items = new(Math.Min(maxItems, 64));
        private readonly List<string> _warnings = [];
        private readonly HashSet<string> _seenWarnings = new(StringComparer.Ordinal);

        private int _totalCopies;
        private int _totalUpdates;
        private int _totalDeletes;
        private int _totalOther;
        private long _totalBytes;
        private bool _itemsTruncated;

        public void ProcessLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            var trimmed = line.Trim();
            if (!trimmed.StartsWith('{'))
            {
                return;
            }

            JsonDocument? doc = null;
            try
            {
                doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return;
                }

                var level = TryGetString(root, "level")?.Trim().ToLowerInvariant() ?? "notice";
                var msg = DaemonLogBuffer.StripAnsiEscapeCodes(TryGetString(root, "msg")).Trim();
                var obj = TryGetString(root, "object")?.Trim();
                var objectType = TryGetString(root, "objectType")?.Trim();

                if (level is "warning" or "warn" or "error" or "fatal" or "critical")
                {
                    if (!string.IsNullOrWhiteSpace(msg))
                    {
                        var warningText = string.IsNullOrWhiteSpace(obj)
                            ? msg
                            : $"{obj.Replace('\\', '/')}: {msg}";
                        var safeWarning = DaemonLogBuffer.ScrubSecrets(warningText);
                        if (_warnings.Count < MaxRetainedWarnings && _seenWarnings.Add(safeWarning))
                        {
                            _warnings.Add(safeWarning);
                        }
                    }

                    return;
                }

                if (string.IsNullOrWhiteSpace(obj))
                {
                    return;
                }

                var action = ClassifyDryRunAction(msg, objectType);
                if (action is null)
                {
                    return;
                }

                var relativePath = obj.Replace('\\', '/').Trim('/');
                if (string.IsNullOrWhiteSpace(relativePath))
                {
                    return;
                }

                var sizeBytes = TryExtractSizeBytes(root, msg);
                if (sizeBytes.HasValue && sizeBytes.Value > 0)
                {
                    _totalBytes += sizeBytes.Value;
                }

                switch (action)
                {
                    case SievraConstants.DryRunActions.Copy:
                        _totalCopies++;
                        break;
                    case SievraConstants.DryRunActions.Update:
                        _totalUpdates++;
                        break;
                    case SievraConstants.DryRunActions.Delete:
                        _totalDeletes++;
                        break;
                    default:
                        _totalOther++;
                        break;
                }

                if (_items.Count < maxItems)
                {
                    _items.Add(new DryRunChangeItemDto(
                        RelativePath: relativePath,
                        Action: action,
                        SizeBytes: sizeBytes,
                        Detail: DaemonLogBuffer.ScrubSecrets(msg)));
                }
                else
                {
                    _itemsTruncated = true;
                }
            }
            catch (JsonException)
            {
                // Ignore malformed or non-JSON log lines safely.
            }
            finally
            {
                doc?.Dispose();
            }
        }

        public DryRunParseResult Build() => new(
            TotalCopies: _totalCopies,
            TotalUpdates: _totalUpdates,
            TotalDeletes: _totalDeletes,
            TotalOther: _totalOther,
            TotalBytes: _totalBytes,
            ItemsTruncated: _itemsTruncated,
            Items: _items.ToArray(),
            Warnings: _warnings.ToArray());

        private static string? TryGetString(JsonElement root, string propertyName)
            => root.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;
    }
}
