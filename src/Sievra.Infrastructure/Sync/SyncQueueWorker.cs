using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Contracts.SyncExecution;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Shared.Kernel.Abstractions;
using Sievra.Shared.Kernel.Paths;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Infrastructure.Sync;

public sealed record SyncWorkItem(Guid SyncPairId, bool ForceResync);

public sealed record PairSyncStateChangedEventArgs(
    Guid SyncPairId,
    bool RequiresResync,
    string? SavedFilterHash);

public interface ISyncOrchestrator : IDisposable, IAsyncDisposable
{
    int QueueCount { get; }
    ActiveTransferDto? ActiveTransfer { get; }
    IReadOnlyList<ActiveTransferDto> ActiveTransfers { get; }

    event Action<PairSyncStateChangedEventArgs>? PairSyncStateChanged;

    bool IsPairActivelySyncing(Guid syncPairId);
    bool IsPairQueuedOrRunning(Guid syncPairId);
    Task<Result> EnqueueAsync(Guid syncPairId, bool forceResync = false, CancellationToken ct = default);
    Task<Result> StopPairJobAsync(Guid syncPairId, CancellationToken ct = default);
    Task StartAsync(CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
}

public sealed class SyncQueueWorker(
    IDbContextFactory<AppDbContext> dbContextFactory,
    AppPaths appPaths,
    ISystemClock clock,
    IGitignoreToRcloneCompiler filterCompiler,
    IRcloneDaemonService daemonService,
    IRcloneRcClient rcClient,
    IDirtyPathTracker dirtyPathTracker,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier,
    ILogger<SyncQueueWorker> logger,
    ITrayNotificationService? trayNotificationService = null) : ISyncOrchestrator
{
    private const string RcloneCheckAccessMarkerFile = "RCLONE_TEST";
    private const int MaxConflictScanDepth = 8;
    public const int MaxConcurrentJobs = 2;

    private static readonly TimeSpan PostSyncWatcherCooldown = TimeSpan.FromSeconds(2);
    private static readonly Regex BisyncConflictFileRegex = new(
        @"\.conflict\d+(?:\.|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex BisyncPriorLockRegex = new(
        @"prior lock file found:\s*""?(?<path>.+?\.lck)""?(?:\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex RcloneLogPrefixRegex = new(
        @"^\[rclone\]\s*(?:\d{4}[/-]\d{2}[/-]\d{2}\s+\d{2}:\d{2}:\d{2}(?:\.\d+)?\s+)?(?:(?:ERROR|CRITICAL|FATAL|NOTICE|WARNING|WARN)\s*:\s*)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static bool IsBisyncConflictFileName(string? fileName)
        => !string.IsNullOrEmpty(fileName) && BisyncConflictFileRegex.IsMatch(fileName);

    public static (string EnrichedMessage, bool RequiresResync) EnrichBisyncFailure(
        string? errMsg,
        IReadOnlyList<DaemonLogEntryDto>? recentErrorLogs,
        DateTime attemptStartedLocal)
    {
        var cleanErr = DaemonLogBuffer.StripAnsiEscapeCodes(errMsg).Trim();
        if (string.IsNullOrWhiteSpace(cleanErr))
        {
            cleanErr = "Unknown rclone sync error.";
        }

        var requiresResync = IndicatesResyncRequired(cleanErr);
        if (!IsGenericBisyncError(cleanErr) || recentErrorLogs is null || recentErrorLogs.Count == 0)
        {
            return (cleanErr, requiresResync);
        }

        var windowStartLocal = attemptStartedLocal.AddSeconds(-2);
        string? highSignalSpecific = null;
        string? generalSpecific = null;
        string? informativeGeneric = null;

        for (var i = recentErrorLogs.Count - 1; i >= 0; i--)
        {
            var entry = recentErrorLogs[i];
            if (entry.TimestampLocal < windowStartLocal)
            {
                continue;
            }

            if (!string.Equals(entry.Level, SievraConstants.LogLevels.Error, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rawMessage = DaemonLogBuffer.StripAnsiEscapeCodes(entry.Message).Trim();
            if (!rawMessage.StartsWith("[rclone]", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var stripped = StripRcloneErrorPrefix(rawMessage);
            if (string.IsNullOrWhiteSpace(stripped))
            {
                continue;
            }

            if (IsGenericBisyncAbortedLine(stripped))
            {
                if (informativeGeneric is null
                    && !stripped.Equals("bisync aborted", StringComparison.OrdinalIgnoreCase)
                    && !stripped.EndsWith(": bisync aborted", StringComparison.OrdinalIgnoreCase)
                    && !stripped.Contains("Error is retryable", StringComparison.OrdinalIgnoreCase))
                {
                    informativeGeneric = stripped;
                }

                continue;
            }

            if (highSignalSpecific is null && IsHighSignalBisyncRootCause(stripped))
            {
                highSignalSpecific = stripped;
            }
            else if (generalSpecific is null)
            {
                generalSpecific = stripped;
            }
        }

        var enrichedMessage = highSignalSpecific ?? generalSpecific ?? informativeGeneric ?? cleanErr;
        requiresResync |= IndicatesResyncRequired(enrichedMessage);
        return (enrichedMessage, requiresResync);
    }

    private static string StripRcloneErrorPrefix(string message)
    {
        var stripped = RcloneLogPrefixRegex.Replace(message, string.Empty).Trim();
        if (stripped.StartsWith(": ", StringComparison.Ordinal))
        {
            stripped = stripped[2..].TrimStart();
        }

        return stripped;
    }

    private static bool IsGenericBisyncError(string message)
        => message.Equals("bisync aborted", StringComparison.OrdinalIgnoreCase)
           || message.Contains("bisync aborted", StringComparison.OrdinalIgnoreCase)
           || message.Contains("too many deletes", StringComparison.OrdinalIgnoreCase);

    private static bool IsGenericBisyncAbortedLine(string message)
        => message.Equals("bisync aborted", StringComparison.OrdinalIgnoreCase)
           || message.StartsWith("bisync aborted.", StringComparison.OrdinalIgnoreCase)
           || message.StartsWith("bisync aborted:", StringComparison.OrdinalIgnoreCase)
           || message.EndsWith(": bisync aborted", StringComparison.OrdinalIgnoreCase);

    private static bool IsHighSignalBisyncRootCause(string message)
        => message.Contains("Bisync critical error", StringComparison.OrdinalIgnoreCase)
           || message.Contains("Safety abort", StringComparison.OrdinalIgnoreCase)
           || message.Contains("too many deletes", StringComparison.OrdinalIgnoreCase)
           || message.Contains("cannot find prior", StringComparison.OrdinalIgnoreCase)
           || message.Contains("prior path1 or path2 listings", StringComparison.OrdinalIgnoreCase)
           || message.Contains("prior listing", StringComparison.OrdinalIgnoreCase)
           || message.Contains("Empty current", StringComparison.OrdinalIgnoreCase)
           || message.Contains("prior lock file found", StringComparison.OrdinalIgnoreCase);

    private static bool IndicatesResyncRequired(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        if (message.Contains("without --resync", StringComparison.OrdinalIgnoreCase)
            || message.Contains("without resync", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return message.Contains("resync", StringComparison.OrdinalIgnoreCase)
            || message.Contains("cannot find prior", StringComparison.OrdinalIgnoreCase)
            || message.Contains("prior path1 or path2 listings", StringComparison.OrdinalIgnoreCase)
            || message.Contains("prior listing", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryExtractSafeBisyncLockFilePath(
        string? errorMessage,
        string bisyncWorkDir,
        out string lockFilePath)
    {
        lockFilePath = string.Empty;
        if (string.IsNullOrWhiteSpace(errorMessage) || string.IsNullOrWhiteSpace(bisyncWorkDir))
        {
            return false;
        }

        var cleanError = DaemonLogBuffer.StripAnsiEscapeCodes(errorMessage);
        if (!cleanError.Contains("prior lock file found", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var match = BisyncPriorLockRegex.Match(cleanError);
        if (!match.Success)
        {
            return false;
        }

        var candidate = match.Groups["path"].Value.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(candidate)
            || candidate.IndexOfAny(['\0', '\r', '\n', '*', '?', '<', '>', '|']) >= 0)
        {
            return false;
        }

        string fullWorkDir;
        string fullCandidate;
        try
        {
            fullWorkDir = Path.GetFullPath(bisyncWorkDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            fullCandidate = Path.GetFullPath(candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!fullCandidate.EndsWith(".lck", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var candidateDir = Path.GetDirectoryName(fullCandidate)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(candidateDir)
            || !string.Equals(candidateDir, fullWorkDir, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!File.Exists(fullCandidate))
        {
            return false;
        }

        try
        {
            var attrs = File.GetAttributes(fullCandidate);
            if ((attrs & FileAttributes.ReparsePoint) != 0 || (attrs & FileAttributes.Directory) != 0)
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        lockFilePath = fullCandidate;
        return true;
    }

    private readonly Channel<SyncWorkItem> _channel = Channel.CreateUnbounded<SyncWorkItem>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });

    private readonly ConcurrentDictionary<Guid, bool> _queuedPairs = new();
    private readonly ConcurrentDictionary<Guid, bool> _pendingRequeuePairs = new();
    private readonly ConcurrentDictionary<Guid, byte> _runningPairs = new();
    private readonly ConcurrentDictionary<Guid, ActiveJobState> _activeJobs = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _startingPairCts = new();
    private readonly ConcurrentDictionary<Guid, byte> _mutatingLocalSyncPairs = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _suppressWatcherUntilUtc = new();
    private readonly Lock _lifecycleLock = new();
    private readonly SemaphoreSlim _bisyncExecutionLock = new(1, 1);

    private int _bisyncLockDisposed;
    private CancellationTokenSource? _workerCts;
    private Task[]? _workerTasks;

    public event Action<PairSyncStateChangedEventArgs>? PairSyncStateChanged;

    public int QueueCount => _queuedPairs.Count + _pendingRequeuePairs.Count;

    public ActiveTransferDto? ActiveTransfer =>
        _activeJobs.Values
            .OrderBy(j => j.StartedUtc)
            .FirstOrDefault()?.Transfer;

    public IReadOnlyList<ActiveTransferDto> ActiveTransfers =>
        _activeJobs.Values
            .OrderBy(j => j.StartedUtc)
            .Select(j => j.Transfer)
            .ToList();

    public bool IsPairQueuedOrRunning(Guid syncPairId) =>
        _runningPairs.ContainsKey(syncPairId)
        || _queuedPairs.ContainsKey(syncPairId)
        || _pendingRequeuePairs.ContainsKey(syncPairId);

    public bool IsPairActivelySyncing(Guid syncPairId)
    {
        if (_mutatingLocalSyncPairs.ContainsKey(syncPairId))
        {
            return true;
        }

        if (_suppressWatcherUntilUtc.TryGetValue(syncPairId, out var suppressUntilUtc))
        {
            if (clock.UtcNow < suppressUntilUtc)
            {
                return true;
            }

            _suppressWatcherUntilUtc.TryRemove(syncPairId, out _);
        }

        return false;
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        lock (_lifecycleLock)
        {
            if (_workerTasks is not null && _workerTasks.Any(t => !t.IsCompleted))
            {
                return Task.CompletedTask;
            }

            _workerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = _workerCts.Token;
            _workerTasks = Enumerable.Range(0, MaxConcurrentJobs)
                .Select(_ => Task.Run(() => ProcessQueueLoopAsync(token), CancellationToken.None))
                .ToArray();
            return Task.CompletedTask;
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        foreach (var startingCts in _startingPairCts.Values)
        {
            try
            {
                await startingCts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore disposal race.
            }
        }

        var activeSnapshot = _activeJobs.Values.ToList();
        foreach (var job in activeSnapshot)
        {
            try
            {
                await rcClient.StopJobAsync(job.JobId, ct).ConfigureAwait(false);
            }
            catch
            {
                // Ignore stop errors during shutdown.
            }

            try
            {
                await job.JobCts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore disposal race.
            }
        }

        CancellationTokenSource? workerCts;
        Task[]? workerTasks;
        lock (_lifecycleLock)
        {
            workerCts = _workerCts;
            workerTasks = _workerTasks;
            _workerCts = null;
            _workerTasks = null;
        }

        if (workerCts is not null)
        {
            await workerCts.CancelAsync().ConfigureAwait(false);
            if (workerTasks is not null && workerTasks.Length > 0)
            {
                try
                {
                    await Task.WhenAll(workerTasks).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected on shutdown.
                }
            }

            workerCts.Dispose();
        }

        _activeJobs.Clear();
        _startingPairCts.Clear();
        _runningPairs.Clear();
        while (_channel.Reader.TryRead(out _))
        {
            // Drain stale queued items on explicit worker stop.
        }

        _queuedPairs.Clear();
        _pendingRequeuePairs.Clear();
        _mutatingLocalSyncPairs.Clear();
        _suppressWatcherUntilUtc.Clear();
        stateNotifier.NotifyStateChanged();
    }

    public Task<Result> EnqueueAsync(Guid syncPairId, bool forceResync = false, CancellationToken ct = default)
    {
        if (_runningPairs.ContainsKey(syncPairId))
        {
            _pendingRequeuePairs.AddOrUpdate(
                syncPairId,
                _ => forceResync,
                (_, existingForce) => existingForce || forceResync);

            if (!_runningPairs.ContainsKey(syncPairId)
                && _pendingRequeuePairs.TryRemove(syncPairId, out var missedForce))
            {
                forceResync |= missedForce;
            }
            else
            {
                stateNotifier.NotifyStateChanged();
                return Task.FromResult(Result.Success());
            }
        }

        var alreadyQueued = false;
        _queuedPairs.AddOrUpdate(
            syncPairId,
            _ => forceResync,
            (_, existingForce) =>
            {
                alreadyQueued = true;
                return existingForce || forceResync;
            });

        if (!alreadyQueued)
        {
            if (!_channel.Writer.TryWrite(new SyncWorkItem(syncPairId, forceResync)))
            {
                _queuedPairs.TryRemove(syncPairId, out _);
                return Task.FromResult(Result.Failure(SievraConstants.ErrorCodes.RcloneError, "Sync queue is closed."));
            }
        }

        stateNotifier.NotifyStateChanged();
        return Task.FromResult(Result.Success());
    }

    public async Task<Result> StopPairJobAsync(Guid syncPairId, CancellationToken ct = default)
    {
        _queuedPairs.TryRemove(syncPairId, out _);
        _pendingRequeuePairs.TryRemove(syncPairId, out _);

        if (_startingPairCts.TryGetValue(syncPairId, out var startingCts))
        {
            try { await startingCts.CancelAsync().ConfigureAwait(false); } catch { /* ignore */ }
        }

        if (_activeJobs.TryGetValue(syncPairId, out var activeJob))
        {
            logBuffer.Add(SievraConstants.LogLevels.Warn, $"Cancelling active sync job #{activeJob.JobId} for pair {syncPairId:D}...");
            var stopResult = await rcClient.StopJobAsync(activeJob.JobId, ct).ConfigureAwait(false);
            try { await activeJob.JobCts.CancelAsync().ConfigureAwait(false); } catch { /* ignore */ }

            stateNotifier.NotifyStateChanged();
            return stopResult;
        }

        stateNotifier.NotifyStateChanged();
        return Result.Success();
    }

    public void Dispose()
    {
        foreach (var startingCts in _startingPairCts.Values)
        {
            try { startingCts.Cancel(); } catch { /* ignore */ }
        }

        foreach (var job in _activeJobs.Values)
        {
            try { job.JobCts.Cancel(); } catch { /* ignore */ }
        }

        CancellationTokenSource? workerCts;
        Task[]? workerTasks;
        lock (_lifecycleLock)
        {
            workerCts = _workerCts;
            workerTasks = _workerTasks;
            _workerCts = null;
            _workerTasks = null;
        }

        try { workerCts?.Cancel(); } catch { /* ignore */ }
        workerCts?.Dispose();
        _activeJobs.Clear();
        _startingPairCts.Clear();
        _runningPairs.Clear();
        while (_channel.Reader.TryRead(out _))
        {
            // Drain stale queued items on dispose.
        }

        _queuedPairs.Clear();
        _pendingRequeuePairs.Clear();
        _mutatingLocalSyncPairs.Clear();
        _suppressWatcherUntilUtc.Clear();

        if (workerTasks is null || workerTasks.All(t => t.IsCompleted))
        {
            DisposeBisyncExecutionLock();
        }
        else
        {
            _ = Task.WhenAll(workerTasks).ContinueWith(
                t =>
                {
                    _ = t.Exception;
                    DisposeBisyncExecutionLock();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        DisposeBisyncExecutionLock();
    }

    private void ReleaseBisyncLockSafe()
    {
        try
        {
            _bisyncExecutionLock.Release();
        }
        catch (ObjectDisposedException)
        {
            // Safe guard if disposed during teardown.
        }
    }

    private void DisposeBisyncExecutionLock()
    {
        if (Interlocked.Exchange(ref _bisyncLockDisposed, 1) == 0)
        {
            _bisyncExecutionLock.Dispose();
        }
    }

    public static IReadOnlyList<string> DetectBisyncConflictFiles(
        string localPath,
        int maxResults = 10,
        Func<string, bool, bool>? isPathIgnored = null)
    {
        var conflicts = new List<string>();
        if (string.IsNullOrWhiteSpace(localPath) || !Directory.Exists(localPath) || maxResults <= 0)
        {
            return conflicts;
        }

        var queue = new Queue<(string FullPath, string RelDir, int Depth)>();
        queue.Enqueue((localPath, string.Empty, 0));

        while (queue.Count > 0 && conflicts.Count < maxResults)
        {
            var (currentDir, relDir, depth) = queue.Dequeue();

            string[] files;
            try
            {
                files = Directory.GetFiles(currentDir);
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                if (conflicts.Count >= maxResults)
                {
                    break;
                }

                var fileName = Path.GetFileName(file);
                if (IsBisyncConflictFileName(fileName))
                {
                    var relPath = string.IsNullOrEmpty(relDir) ? fileName! : $"{relDir}/{fileName}";
                    if (isPathIgnored is null || !isPathIgnored(relPath, false))
                    {
                        conflicts.Add(relPath);
                    }
                }
            }

            if (depth >= MaxConflictScanDepth || conflicts.Count >= maxResults)
            {
                continue;
            }

            string[] subDirs;
            try
            {
                subDirs = Directory.GetDirectories(currentDir);
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            Array.Sort(subDirs, StringComparer.OrdinalIgnoreCase);
            foreach (var subDir in subDirs)
            {
                var dirName = Path.GetFileName(subDir);
                if (string.IsNullOrEmpty(dirName) || GitignoreToRcloneCompiler.DefaultSkippedScanDirectories.Contains(dirName))
                {
                    continue;
                }

                try
                {
                    var attributes = File.GetAttributes(subDir);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                }
                catch (IOException)
                {
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }

                var nextRelDir = string.IsNullOrEmpty(relDir) ? dirName : $"{relDir}/{dirName}";
                if (isPathIgnored is not null && isPathIgnored(nextRelDir, true))
                {
                    continue;
                }

                queue.Enqueue((subDir, nextRelDir, depth + 1));
            }
        }

        return conflicts;
    }

    private async Task ProcessQueueLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var item in _channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var forceResync = item.ForceResync;
                if (_queuedPairs.TryRemove(item.SyncPairId, out var latestForce))
                {
                    forceResync |= latestForce;
                }
                else
                {
                    // Item was cancelled before dequeue.
                    stateNotifier.NotifyStateChanged();
                    continue;
                }

                // Enforce strict per-pair mutual exclusion while allowing distinct pairs to run concurrently.
                if (!_runningPairs.TryAdd(item.SyncPairId, 0))
                {
                    _pendingRequeuePairs.AddOrUpdate(
                        item.SyncPairId,
                        _ => forceResync,
                        (_, existingForce) => existingForce || forceResync);

                    if (!_runningPairs.ContainsKey(item.SyncPairId)
                        && _pendingRequeuePairs.TryRemove(item.SyncPairId, out var retryForce)
                        && !ct.IsCancellationRequested)
                    {
                        await EnqueueAsync(item.SyncPairId, retryForce, CancellationToken.None).ConfigureAwait(false);
                    }

                    continue;
                }

                try
                {
                    await ExecuteSyncPairAsync(item.SyncPairId, forceResync, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Unhandled exception executing sync for pair {PairId}.", item.SyncPairId);
                    logBuffer.Add(SievraConstants.LogLevels.Error, $"Sync worker exception for {item.SyncPairId:D}: {ex.Message}");
                }
                finally
                {
                    ClearActiveTransfer(item.SyncPairId);
                    _runningPairs.TryRemove(item.SyncPairId, out _);

                    if (_pendingRequeuePairs.TryRemove(item.SyncPairId, out var pendingForce)
                        && !ct.IsCancellationRequested)
                    {
                        await EnqueueAsync(item.SyncPairId, pendingForce, CancellationToken.None).ConfigureAwait(false);
                    }

                    stateNotifier.NotifyStateChanged();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Worker stopped cleanly.
        }
    }

    private async Task ExecuteSyncPairAsync(Guid syncPairId, bool forceResync, CancellationToken ct)
    {
        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var execCt = jobCts.Token;
        _startingPairCts[syncPairId] = jobCts;
        try
        {
            await ExecuteSyncPairCoreAsync(syncPairId, forceResync, jobCts, execCt, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Pair job was explicitly stopped via StopPairJobAsync before sync log was persisted.
        }
        finally
        {
            _startingPairCts.TryRemove(syncPairId, out _);
        }
    }

    private async Task ExecuteSyncPairCoreAsync(
        Guid syncPairId,
        bool forceResync,
        CancellationTokenSource jobCts,
        CancellationToken execCt,
        CancellationToken workerCt)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(execCt).ConfigureAwait(false);
        var pair = await db.SyncPairs
            .Include(p => p.StorageRemote)
            .Include(p => p.IgnoreRules)
            .FirstOrDefaultAsync(p => p.Id == syncPairId, execCt)
            .ConfigureAwait(false);

        if (pair is null || !pair.IsEnabled || pair.IsPaused)
        {
            return;
        }

        if (!daemonService.IsRunning)
        {
            var msg = daemonService.StartupError ?? "rclone rcd daemon is offline.";
            pair.LastStatus = SievraConstants.SyncPairStatuses.Error;
            pair.LastError = msg;
            await db.SaveChangesAsync(execCt).ConfigureAwait(false);
            logBuffer.Add(SievraConstants.LogLevels.Warn, $"Skipped sync [{pair.Name}]: {msg}");
            return;
        }

        if (!Directory.Exists(pair.LocalPath))
        {
            var msg = $"Local folder '{pair.LocalPath}' does not exist or drive is disconnected.";
            await RecordFailureAsync(db, pair, isResync: false, msg, SievraConstants.SyncLogStatuses.Failed, execCt).ConfigureAwait(false);
            return;
        }

        // Drive-presence guard for Local / USB remote destinations
        if (string.Equals(pair.StorageRemote.ProviderType, SievraConstants.ProviderTypes.Local, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(pair.StorageRemote.HostDisplay)
                || !Directory.Exists(pair.StorageRemote.HostDisplay))
            {
                var msg = $"Local/USB destination '{pair.StorageRemote.HostDisplay}' is unavailable or disconnected.";
                await RecordFailureAsync(db, pair, isResync: false, msg, SievraConstants.SyncLogStatuses.Failed, execCt).ConfigureAwait(false);
                return;
            }
        }

        var enabledTypes = ParseEnabledIgnoreTypes(pair.EnabledIgnoreTypesJson);
        var enabledPresets = pair.IgnoreRules
            .Where(r => r.IsActive && r.Source == SievraConstants.IgnoreRuleSources.Preset)
            .Select(r => r.Pattern)
            .ToList();
        var customRules = pair.IgnoreRules
            .Where(r => r.IsActive && r.Source == SievraConstants.IgnoreRuleSources.Manual)
            .Select(r => r.Pattern)
            .ToList();

        var compiled = filterCompiler.Compile(
            pair.LocalPath,
            pair.AutoWatchIgnoreFiles,
            enabledTypes,
            enabledPresets,
            customRules);

        execCt.ThrowIfCancellationRequested();

        var filterFilePath = await filterCompiler
            .WriteFilterFileAtomicallyAsync(pair.Id, compiled.FilterText, execCt)
            .ConfigureAwait(false);

        var hashChanged = !string.Equals(pair.SavedFilterHash, compiled.Hash, StringComparison.Ordinal);
        var isBisync = string.Equals(pair.Direction, SievraConstants.SyncDirections.Bisync, StringComparison.OrdinalIgnoreCase);
        var needsResyncConfirmation = isBisync && (pair.RequiresResync || hashChanged);

        // Safety guard: NEVER silently auto-promote to --resync without explicit user confirmation.
        if (needsResyncConfirmation && !forceResync)
        {
            pair.RequiresResync = true;
            if (!pair.IsPaused)
            {
                pair.LastStatus = SievraConstants.SyncPairStatuses.ResyncRequired;
            }

            await db.SaveChangesAsync(execCt).ConfigureAwait(false);
            RaisePairSyncStateChanged(pair.Id, requiresResync: true, pair.SavedFilterHash);
            logBuffer.Add(
                SievraConstants.LogLevels.Warn,
                $"Skipped automatic sync for [{pair.Name}]: --resync confirmation required.");
            TryNotifyTrayAlert(
                "Resync Required",
                $"Sync pair '{pair.Name}' requires manual --resync confirmation.",
                isError: false);
            stateNotifier.NotifyStateChanged();
            return;
        }

        var bisyncLockAcquired = false;
        if (isBisync)
        {
            await _bisyncExecutionLock.WaitAsync(execCt).ConfigureAwait(false);
            bisyncLockAcquired = true;
        }

        try
        {
            if (bisyncLockAcquired)
            {
                // Re-check pair state after waiting in the bisync gate in case it was
                // paused, deleted, disabled, or had its direction/settings changed.
                await db.Entry(pair).ReloadAsync(execCt).ConfigureAwait(false);
                if (db.Entry(pair).State == EntityState.Detached || !pair.IsEnabled || pair.IsPaused)
                {
                    return;
                }

                if (!daemonService.IsRunning)
                {
                    var msg = daemonService.StartupError ?? "rclone rcd daemon is offline.";
                    pair.LastStatus = SievraConstants.SyncPairStatuses.Error;
                    pair.LastError = msg;
                    await db.SaveChangesAsync(execCt).ConfigureAwait(false);
                    logBuffer.Add(SievraConstants.LogLevels.Warn, $"Skipped sync [{pair.Name}]: {msg}");
                    return;
                }

                isBisync = string.Equals(pair.Direction, SievraConstants.SyncDirections.Bisync, StringComparison.OrdinalIgnoreCase);
                if (!isBisync)
                {
                    // Direction changed away from bisync while waiting; release the bisync gate immediately.
                    ReleaseBisyncLockSafe();
                    bisyncLockAcquired = false;
                }
                else
                {
                    hashChanged = !string.Equals(pair.SavedFilterHash, compiled.Hash, StringComparison.Ordinal);
                    needsResyncConfirmation = pair.RequiresResync || hashChanged;
                    if (needsResyncConfirmation && !forceResync)
                    {
                        pair.RequiresResync = true;
                        pair.LastStatus = SievraConstants.SyncPairStatuses.ResyncRequired;
                        await db.SaveChangesAsync(execCt).ConfigureAwait(false);
                        RaisePairSyncStateChanged(pair.Id, requiresResync: true, pair.SavedFilterHash);
                        logBuffer.Add(
                            SievraConstants.LogLevels.Warn,
                            $"Skipped automatic sync for [{pair.Name}]: --resync confirmation required.");
                        TryNotifyTrayAlert(
                            "Resync Required",
                            $"Sync pair '{pair.Name}' requires manual --resync confirmation.",
                            isError: false);
                        stateNotifier.NotifyStateChanged();
                        return;
                    }
                }
            }

            var isResync = isBisync && forceResync;
            var isLocal = string.Equals(pair.StorageRemote.ProviderType, SievraConstants.ProviderTypes.Local, StringComparison.OrdinalIgnoreCase);

            var remoteFullPath = RclonePayloadBuilder.BuildRemoteFullPath(
                pair.StorageRemote.RcloneRemoteName,
                pair.StorageRemote.ProviderType,
                pair.StorageRemote.HostDisplay,
                pair.RemoteSubPath);

            var checkAccess = false;
            if (isLocal)
            {
                var root = Path.GetPathRoot(remoteFullPath);
                if (!string.IsNullOrEmpty(root) && !Directory.Exists(root))
                {
                    const string disconnectedMsg = "Local / USB target drive is disconnected or unavailable.";
                    await RecordFailureAsync(db, pair, isResync, disconnectedMsg, SievraConstants.SyncLogStatuses.Failed, execCt)
                        .ConfigureAwait(false);
                    return;
                }

                if (!Directory.Exists(remoteFullPath))
                {
                    Directory.CreateDirectory(remoteFullPath);
                }

                checkAccess = File.Exists(Path.Combine(pair.LocalPath, RcloneCheckAccessMarkerFile))
                    && File.Exists(Path.Combine(remoteFullPath, RcloneCheckAccessMarkerFile));
            }

            execCt.ThrowIfCancellationRequested();

            var syncLogId = Guid.NewGuid();
            var payload = RclonePayloadBuilder.BuildSyncPayload(new SyncPayloadOptions(
                SyncPairId: pair.Id,
                LocalPath: pair.LocalPath,
                RcloneRemoteName: pair.StorageRemote.RcloneRemoteName,
                ProviderType: pair.StorageRemote.ProviderType,
                HostDisplay: pair.StorageRemote.HostDisplay,
                RemoteSubPath: pair.RemoteSubPath,
                Direction: pair.Direction,
                ConflictPolicy: pair.ConflictPolicy,
                InitialResyncMode: pair.InitialResyncMode,
                IsResync: isResync,
                FilterFilePath: filterFilePath,
                BisyncWorkDir: appPaths.BisyncWorkDir,
                CheckAccess: checkAccess,
                RunId: syncLogId));

            var syncLog = new SyncLog
            {
                Id = syncLogId,
                SyncPairId = pair.Id,
                Direction = pair.Direction,
                IsResync = isResync,
                StartedUtc = clock.UtcNow,
                Status = SievraConstants.SyncLogStatuses.Running,
                Message = "In progress"
            };

            pair.LastStatus = SievraConstants.SyncPairStatuses.Syncing;
            pair.LastError = null;
            db.SyncLogs.Add(syncLog);
            await db.SaveChangesAsync(execCt).ConfigureAwait(false);
            stateNotifier.NotifyStateChanged();

            logBuffer.Add(
                SievraConstants.LogLevels.Info,
                $"POST {payload.Endpoint} [{pair.Name}] -> {payload.RemoteFullPath} (resync={isResync}, _async=true)");

            var mutatesLocalDisk = isBisync
                || string.Equals(pair.Direction, SievraConstants.SyncDirections.DownloadCopy, StringComparison.OrdinalIgnoreCase)
                || string.Equals(pair.Direction, SievraConstants.SyncDirections.DownloadMirror, StringComparison.OrdinalIgnoreCase);

            if (mutatesLocalDisk)
            {
                _mutatingLocalSyncPairs[pair.Id] = 0;
            }

            var anyJobStarted = false;
            int filesTransferred = 0;
            long bytesTransferred = 0;
            RcloneJobStatus? finalStatus = null;
            var cancelled = false;
            var resyncLockRetried = false;
            var attemptStartedLocal = clock.Now;

            try
            {
                while (true)
                {
                    attemptStartedLocal = clock.Now;
                    var attemptJobStarted = false;
                    try
                    {
                        var startJobResult = await rcClient.StartAsyncSyncJobAsync(payload.Endpoint, payload.Body, jobCts.Token).ConfigureAwait(false);
                        if (startJobResult.IsFailure)
                        {
                            await FinalizeSyncLogFailureAsync(db, pair, syncLog, startJobResult.Error!.Message, SievraConstants.SyncLogStatuses.Failed, workerCt)
                                .ConfigureAwait(false);
                            return;
                        }

                        attemptJobStarted = true;
                        anyJobStarted = true;
                        var jobId = startJobResult.Value;
                        SetActiveTransfer(pair.Id, pair.Name, jobId, jobCts, 0, "0 B/s", 0, 0, null);
                        _startingPairCts.TryRemove(pair.Id, out _);
                        stateNotifier.NotifyStateChanged();

                        if (jobCts.Token.IsCancellationRequested)
                        {
                            try
                            {
                                await rcClient.StopJobAsync(jobId, CancellationToken.None).ConfigureAwait(false);
                            }
                            catch
                            {
                                // Ignore best-effort stop errors when cancel raced with start.
                            }

                            cancelled = true;
                        }

                        try
                        {
                            while (!jobCts.Token.IsCancellationRequested)
                            {
                                await Task.Delay(750, jobCts.Token).ConfigureAwait(false);

                                var statsResult = await rcClient.GetCoreStatsAsync(payload.GroupName, jobCts.Token).ConfigureAwait(false);
                                if (statsResult.IsSuccess && statsResult.Value is not null)
                                {
                                    var stats = statsResult.Value;
                                    filesTransferred = Math.Max(filesTransferred, stats.Transfers);
                                    bytesTransferred = Math.Max(bytesTransferred, stats.Bytes);
                                    var pct = stats.TotalBytes > 0
                                        ? (int)Math.Clamp(Math.Round((double)stats.Bytes / stats.TotalBytes * 100d), 0, 100)
                                        : 0;

                                    SetActiveTransfer(
                                        pair.Id,
                                        pair.Name,
                                        jobId,
                                        jobCts,
                                        pct,
                                        FormatSpeed(stats.SpeedBytesPerSecond),
                                        stats.Bytes,
                                        stats.TotalBytes,
                                        stats.CurrentFile);
                                    stateNotifier.NotifyStateChanged();
                                }

                                var statusResult = await rcClient.GetJobStatusAsync(jobId, jobCts.Token).ConfigureAwait(false);
                                if (statusResult.IsFailure)
                                {
                                    finalStatus = new RcloneJobStatus(jobId, true, false, statusResult.Error!.Message, 0);
                                    break;
                                }

                                if (statusResult.Value!.Finished)
                                {
                                    var finalStatsResult = await rcClient.GetCoreStatsAsync(payload.GroupName, CancellationToken.None).ConfigureAwait(false);
                                    if (finalStatsResult.IsSuccess && finalStatsResult.Value is not null)
                                    {
                                        filesTransferred = Math.Max(filesTransferred, finalStatsResult.Value.Transfers);
                                        bytesTransferred = Math.Max(bytesTransferred, finalStatsResult.Value.Bytes);
                                    }

                                    finalStatus = statusResult.Value;
                                    break;
                                }
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            cancelled = true;
                        }
                        catch (Exception ex)
                        {
                            finalStatus = new RcloneJobStatus(jobId, true, false, $"Unexpected polling error: {ex.Message}", 0);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled = true;
                    }
                    finally
                    {
                        _startingPairCts.TryRemove(pair.Id, out _);
                        if (attemptJobStarted)
                        {
                            ClearActiveTransfer(pair.Id);
                            try
                            {
                                await rcClient.DeleteStatsGroupAsync(payload.GroupName, CancellationToken.None).ConfigureAwait(false);
                            }
                            catch
                            {
                                // Ignore best-effort rclone stats group cleanup errors.
                            }
                        }
                    }

                    // Explicit user-confirmed --resync auto-recovery: if attempt #1 failed strictly due to
                    // a stale lock file inside BisyncWorkDir, remove that exact lock file and retry ONCE.
                    if (isResync
                        && !resyncLockRetried
                        && !cancelled
                        && !jobCts.Token.IsCancellationRequested
                        && finalStatus is not { Success: true }
                        && TryExtractSafeBisyncLockFilePath(finalStatus?.Error, appPaths.BisyncWorkDir, out var staleLockPath)
                        && TryDeleteStaleBisyncLockFile(staleLockPath))
                    {
                        resyncLockRetried = true;
                        logBuffer.Add(
                            SievraConstants.LogLevels.Warn,
                            $"Removed stale bisync lock file '{Path.GetFileName(staleLockPath)}' for [{pair.Name}]; retrying explicit --resync once.");

                        payload = RclonePayloadBuilder.BuildSyncPayload(new SyncPayloadOptions(
                            SyncPairId: pair.Id,
                            LocalPath: pair.LocalPath,
                            RcloneRemoteName: pair.StorageRemote.RcloneRemoteName,
                            ProviderType: pair.StorageRemote.ProviderType,
                            HostDisplay: pair.StorageRemote.HostDisplay,
                            RemoteSubPath: pair.RemoteSubPath,
                            Direction: pair.Direction,
                            ConflictPolicy: pair.ConflictPolicy,
                            InitialResyncMode: pair.InitialResyncMode,
                            IsResync: isResync,
                            FilterFilePath: filterFilePath,
                            BisyncWorkDir: appPaths.BisyncWorkDir,
                            CheckAccess: checkAccess,
                            RunId: Guid.NewGuid()));

                        filesTransferred = 0;
                        bytesTransferred = 0;
                        finalStatus = null;
                        _startingPairCts[pair.Id] = jobCts;
                        logBuffer.Add(
                            SievraConstants.LogLevels.Info,
                            $"POST {payload.Endpoint} [{pair.Name}] -> {payload.RemoteFullPath} (resync={isResync}, retry=1, _async=true)");
                        continue;
                    }

                    break;
                }
            }
            finally
            {
                _startingPairCts.TryRemove(pair.Id, out _);
                if (mutatesLocalDisk)
                {
                    _mutatingLocalSyncPairs.TryRemove(pair.Id, out _);
                    if (anyJobStarted)
                    {
                        _suppressWatcherUntilUtc[pair.Id] = clock.UtcNow.Add(PostSyncWatcherCooldown);
                    }
                }
            }

            // Reload fresh entity state before final save to avoid stale state
            await db.Entry(pair).ReloadAsync(CancellationToken.None).ConfigureAwait(false);
            if (db.Entry(pair).State == EntityState.Detached)
            {
                logBuffer.Add(SievraConstants.LogLevels.Info, $"Sync [{pair.Name}] skipped finalizing because pair was deleted.");
                return;
            }

            var currentIsBisync = string.Equals(pair.Direction, SievraConstants.SyncDirections.Bisync, StringComparison.OrdinalIgnoreCase);
            var switchedToBisyncMidSync = !isBisync && currentIsBisync;

            syncLog.FinishedUtc = clock.UtcNow;
            syncLog.FilesTransferred = filesTransferred;
            syncLog.BytesTransferred = bytesTransferred;

            if (cancelled)
            {
                syncLog.Status = SievraConstants.SyncLogStatuses.Cancelled;
                syncLog.Message = "Sync job cancelled by user.";
                pair.LastStatus = pair.IsPaused
                    ? SievraConstants.SyncPairStatuses.Paused
                    : (pair.RequiresResync && currentIsBisync
                        ? SievraConstants.SyncPairStatuses.ResyncRequired
                        : SievraConstants.SyncPairStatuses.Pending);
                pair.LastError = null;
                logBuffer.Add(SievraConstants.LogLevels.Warn, $"Sync [{pair.Name}] cancelled.");
            }
            else if (finalStatus is { Success: true })
            {
                var conflictFiles = isBisync
                    ? DetectBisyncConflictFiles(
                        pair.LocalPath,
                        isPathIgnored: (relPath, isDir) => filterCompiler.EvaluatePath(compiled, relPath, isDir).IsIgnored)
                    : [];
                pair.LastSyncedUtc = clock.UtcNow;
                if (switchedToBisyncMidSync)
                {
                    pair.RequiresResync = true;
                }
                else
                {
                    pair.RequiresResync = false;
                    pair.SavedFilterHash = compiled.Hash;
                }

                dirtyPathTracker.ClearPair(pair.Id);

                if (switchedToBisyncMidSync)
                {
                    syncLog.Status = SievraConstants.SyncLogStatuses.Success;
                    syncLog.Message = $"Completed ({filesTransferred} files, {FormatBytes(bytesTransferred)}); direction switched to bisync mid-sync (--resync required).";
                    pair.LastStatus = SievraConstants.SyncPairStatuses.ResyncRequired;
                    pair.LastError = null;
                    logBuffer.Add(
                        SievraConstants.LogLevels.Warn,
                        $"Sync [{pair.Name}] completed, but direction switched to bisync mid-sync — preserving --resync requirement.");
                    TryNotifyTrayAlert(
                        "Resync Required",
                        $"Sync pair '{pair.Name}' switched to bisync and requires --resync confirmation.",
                        isError: false);
                }
                else if (conflictFiles.Count > 0)
                {
                    var preview = string.Join(", ", conflictFiles.Take(3));
                    if (conflictFiles.Count > 3)
                    {
                        preview += $" (+{conflictFiles.Count - 3} more)";
                    }

                    syncLog.Status = SievraConstants.SyncLogStatuses.Conflict;
                    syncLog.Message = $"Completed with {conflictFiles.Count} conflict file(s): {preview}";
                    pair.LastStatus = SievraConstants.SyncPairStatuses.Conflict;
                    pair.LastError = $"Conflict file(s) detected: {preview}";
                    logBuffer.Add(
                        SievraConstants.LogLevels.Warn,
                        $"Sync [{pair.Name}] -> {payload.RemoteFullPath} completed with {conflictFiles.Count} conflict file(s): {preview}");
                    TryNotifyTrayAlert(
                        "Sync Conflict Detected",
                        $"Sync pair '{pair.Name}' has {conflictFiles.Count} conflict file(s): {preview}",
                        isError: true);
                }
                else
                {
                    syncLog.Status = SievraConstants.SyncLogStatuses.Success;
                    syncLog.Message = $"Completed ({filesTransferred} files, {FormatBytes(bytesTransferred)})";
                    pair.LastStatus = SievraConstants.SyncPairStatuses.Synced;
                    pair.LastError = null;
                    logBuffer.Add(SievraConstants.LogLevels.Info, $"Sync [{pair.Name}] -> {payload.RemoteFullPath} completed ({filesTransferred} files).");
                }
            }
            else
            {
                var errMsg = DaemonLogBuffer.StripAnsiEscapeCodes(finalStatus?.Error).Trim();
                if (string.IsNullOrWhiteSpace(errMsg))
                {
                    errMsg = "Unknown rclone sync error.";
                }

                bool needsResync;
                if (isBisync)
                {
                    var recentErrorLogs = logBuffer.GetLogs(SievraConstants.LogLevels.Error);
                    var enriched = EnrichBisyncFailure(errMsg, recentErrorLogs, attemptStartedLocal);
                    errMsg = enriched.EnrichedMessage;
                    needsResync = enriched.RequiresResync;
                }
                else
                {
                    needsResync = IndicatesResyncRequired(errMsg);
                }

                var isConflict = errMsg.Contains("conflict", StringComparison.OrdinalIgnoreCase);

                syncLog.Status = isConflict ? SievraConstants.SyncLogStatuses.Conflict : SievraConstants.SyncLogStatuses.Failed;
                syncLog.Message = errMsg;

                if ((needsResync || pair.RequiresResync) && currentIsBisync)
                {
                    pair.RequiresResync = true;
                    pair.LastStatus = SievraConstants.SyncPairStatuses.ResyncRequired;
                }
                else
                {
                    pair.LastStatus = isConflict ? SievraConstants.SyncPairStatuses.Conflict : SievraConstants.SyncPairStatuses.Error;
                }

                pair.LastError = errMsg;
                logBuffer.Add(SievraConstants.LogLevels.Error, $"Sync [{pair.Name}] failed: {errMsg}");

                if (pair.LastStatus == SievraConstants.SyncPairStatuses.ResyncRequired)
                {
                    TryNotifyTrayAlert("Resync Required", $"Sync pair '{pair.Name}' requires --resync: {errMsg}", isError: false);
                }
                else if (pair.LastStatus == SievraConstants.SyncPairStatuses.Conflict)
                {
                    TryNotifyTrayAlert("Sync Conflict Detected", $"Sync pair '{pair.Name}' reported a conflict: {errMsg}", isError: true);
                }
                else
                {
                    TryNotifyTrayAlert("Sync Failed", $"Sync pair '{pair.Name}' failed: {errMsg}", isError: true);
                }
            }

            if (pair.IsPaused)
            {
                pair.LastStatus = SievraConstants.SyncPairStatuses.Paused;
            }

            await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            RaisePairSyncStateChanged(pair.Id, pair.RequiresResync, pair.SavedFilterHash);
            await PruneOldSyncLogsAsync(db, pair.Id, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (bisyncLockAcquired)
            {
                ReleaseBisyncLockSafe();
            }
        }
    }

    private void RaisePairSyncStateChanged(Guid syncPairId, bool requiresResync, string? savedFilterHash)
    {
        var handlers = PairSyncStateChanged;
        if (handlers is null)
        {
            return;
        }

        var args = new PairSyncStateChangedEventArgs(syncPairId, requiresResync, savedFilterHash);
        foreach (var handler in handlers.GetInvocationList().Cast<Action<PairSyncStateChangedEventArgs>>())
        {
            try
            {
                handler(args);
            }
            catch
            {
                // Isolate subscriber exceptions from worker loop.
            }
        }
    }

    private async Task RecordFailureAsync(
        AppDbContext db,
        SyncPair pair,
        bool isResync,
        string message,
        string logStatus,
        CancellationToken ct)
    {
        var now = clock.UtcNow;
        var syncLog = new SyncLog
        {
            Id = Guid.NewGuid(),
            SyncPairId = pair.Id,
            Direction = pair.Direction,
            IsResync = isResync,
            StartedUtc = now,
            FinishedUtc = now,
            Status = logStatus,
            Message = message
        };

        pair.LastStatus = SievraConstants.SyncPairStatuses.Error;
        pair.LastError = message;
        db.SyncLogs.Add(syncLog);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await PruneOldSyncLogsAsync(db, pair.Id, ct).ConfigureAwait(false);
        logBuffer.Add(SievraConstants.LogLevels.Error, $"Sync [{pair.Name}] failed: {message}");
        TryNotifyTrayAlert("Sync Failed", $"Sync pair '{pair.Name}' failed: {message}", isError: true);
    }

    private async Task FinalizeSyncLogFailureAsync(
        AppDbContext db,
        SyncPair pair,
        SyncLog syncLog,
        string message,
        string logStatus,
        CancellationToken ct)
    {
        await db.Entry(pair).ReloadAsync(CancellationToken.None).ConfigureAwait(false);
        if (db.Entry(pair).State == EntityState.Detached)
        {
            logBuffer.Add(SievraConstants.LogLevels.Info, $"Sync [{pair.Name}] skipped finalizing failure because pair was deleted.");
            return;
        }

        var cleanMessage = DaemonLogBuffer.StripAnsiEscapeCodes(message).Trim();
        if (string.IsNullOrWhiteSpace(cleanMessage))
        {
            cleanMessage = "Unknown rclone sync error.";
        }

        syncLog.FinishedUtc = clock.UtcNow;
        syncLog.Status = logStatus;
        syncLog.Message = cleanMessage;
        var isBisync = string.Equals(pair.Direction, SievraConstants.SyncDirections.Bisync, StringComparison.OrdinalIgnoreCase);
        pair.LastStatus = pair.IsPaused
            ? SievraConstants.SyncPairStatuses.Paused
            : (pair.RequiresResync && isBisync
                ? SievraConstants.SyncPairStatuses.ResyncRequired
                : SievraConstants.SyncPairStatuses.Error);
        pair.LastError = cleanMessage;
        await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        await PruneOldSyncLogsAsync(db, pair.Id, CancellationToken.None).ConfigureAwait(false);
        logBuffer.Add(SievraConstants.LogLevels.Error, $"Sync [{pair.Name}] start failed: {cleanMessage}");
        TryNotifyTrayAlert("Sync Failed", $"Sync pair '{pair.Name}' failed to start: {cleanMessage}", isError: true);
    }

    private bool TryDeleteStaleBisyncLockFile(string lockFilePath)
    {
        try
        {
            File.Delete(lockFilePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete stale bisync lock file '{LockFile}'.", Path.GetFileName(lockFilePath));
            return false;
        }
    }

    private void TryNotifyTrayAlert(string title, string message, bool isError)
    {
        if (trayNotificationService is null)
        {
            return;
        }

        try
        {
            trayNotificationService.NotifyAlert(title, message, isError);
        }
        catch
        {
            // Isolate desktop tray notification failures from sync worker loop.
        }
    }

    private static async Task PruneOldSyncLogsAsync(AppDbContext db, Guid syncPairId, CancellationToken ct)
    {
        var oldLogIds = await db.SyncLogs
            .AsNoTracking()
            .Where(l => l.SyncPairId == syncPairId)
            .OrderByDescending(l => l.StartedUtc)
            .Skip(SievraConstants.MaxSyncLogsPerPair)
            .Select(l => l.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (oldLogIds.Count > 0)
        {
            await db.SyncLogs
                .Where(l => oldLogIds.Contains(l.Id))
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
        }
    }

    private void SetActiveTransfer(
        Guid pairId,
        string pairName,
        long jobId,
        CancellationTokenSource jobCts,
        int percentage,
        string speedDisplay,
        long bytesTransferred,
        long totalBytes,
        string? currentFile)
    {
        var transfer = new ActiveTransferDto(
            pairId,
            pairName,
            jobId,
            percentage,
            speedDisplay,
            bytesTransferred,
            totalBytes,
            currentFile);

        _activeJobs.AddOrUpdate(
            pairId,
            _ => new ActiveJobState(jobId, jobCts, clock.UtcNow, transfer),
            (_, existing) => existing with { JobId = jobId, JobCts = jobCts, Transfer = transfer });
    }

    private void ClearActiveTransfer(Guid pairId)
    {
        _activeJobs.TryRemove(pairId, out _);
    }

    private static IReadOnlyList<string> ParseEnabledIgnoreTypes(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return SievraConstants.SupportedIgnoreFiles;
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [.. SievraConstants.SupportedIgnoreFiles];
        }
        catch
        {
            return SievraConstants.SupportedIgnoreFiles;
        }
    }

    private static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec <= 0)
        {
            return "0 B/s";
        }

        return $"{FormatBytes((long)bytesPerSec)}/s";
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var idx = 0;
        while (value >= 1024 && idx < units.Length - 1)
        {
            value /= 1024;
            idx++;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{value:0.#} {units[idx]}");
    }

    private sealed record ActiveJobState(
        long JobId,
        CancellationTokenSource JobCts,
        DateTime StartedUtc,
        ActiveTransferDto Transfer);
}
