using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Shared.Kernel.Abstractions;

namespace Sievra.Infrastructure.Sync;

public interface IFileWatcherCoordinator : IDisposable, IAsyncDisposable
{
    int DebounceSecondsRemaining { get; }

    Task RefreshWatchersAsync(CancellationToken ct = default);
    Task StopAllWatchersAsync(CancellationToken ct = default) => Task.CompletedTask;
    void RemoveWatcher(Guid syncPairId);
    void UpdatePairSyncState(Guid syncPairId, bool requiresResync, string? savedFilterHash);
}

public sealed class FileWatcherCoordinator : IFileWatcherCoordinator
{
    private const int MaxIgnoreScanDepth = 8;

    private static readonly HashSet<string> SupportedIgnoreSet =
        new(SievraConstants.SupportedIgnoreFiles, StringComparer.OrdinalIgnoreCase);

    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly IGitignoreToRcloneCompiler _filterCompiler;
    private readonly IDirtyPathTracker _dirtyPathTracker;
    private readonly ISyncOrchestrator _syncOrchestrator;
    private readonly IDaemonLogBuffer _logBuffer;
    private readonly IDaemonStateNotifier _stateNotifier;
    private readonly ISystemClock _clock;
    private readonly ILogger<FileWatcherCoordinator> _logger;
    private readonly ITrayNotificationService? _trayNotificationService;

    private readonly ConcurrentDictionary<Guid, WatchedPairState> _watchers = new();
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    public FileWatcherCoordinator(
        IDbContextFactory<AppDbContext> dbContextFactory,
        IGitignoreToRcloneCompiler filterCompiler,
        IDirtyPathTracker dirtyPathTracker,
        ISyncOrchestrator syncOrchestrator,
        IDaemonLogBuffer logBuffer,
        IDaemonStateNotifier stateNotifier,
        ISystemClock clock,
        ILogger<FileWatcherCoordinator> logger,
        ITrayNotificationService? trayNotificationService = null)
    {
        _dbContextFactory = dbContextFactory;
        _filterCompiler = filterCompiler;
        _dirtyPathTracker = dirtyPathTracker;
        _syncOrchestrator = syncOrchestrator;
        _logBuffer = logBuffer;
        _stateNotifier = stateNotifier;
        _clock = clock;
        _logger = logger;
        _trayNotificationService = trayNotificationService;

        _syncOrchestrator.PairSyncStateChanged += OnPairSyncStateChanged;
    }

    public int DebounceSecondsRemaining
    {
        get
        {
            var now = _clock.UtcNow;
            var maxRemaining = 0;
            foreach (var state in _watchers.Values)
            {
                var remaining = state.GetRemainingSeconds(now);
                if (remaining > maxRemaining)
                {
                    maxRemaining = remaining;
                }
            }

            return maxRemaining;
        }
    }

    public async Task RefreshWatchersAsync(CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var activePairs = await db.SyncPairs
                .AsNoTracking()
                .Include(p => p.IgnoreRules)
                .Where(p => p.IsEnabled && !p.IsPaused)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var activeIds = activePairs.Select(p => p.Id).ToHashSet();

            // Dispose watchers for removed or paused pairs
            foreach (var existingId in _watchers.Keys.ToList())
            {
                if (!activeIds.Contains(existingId))
                {
                    RemoveWatcher(existingId);
                }
            }

            // Add or refresh watchers for active pairs
            foreach (var pair in activePairs)
            {
                if (!Directory.Exists(pair.LocalPath))
                {
                    RemoveWatcher(pair.Id);
                    continue;
                }

                var compiled = CompilePairFilter(pair);

                if (_watchers.TryGetValue(pair.Id, out var existing)
                    && string.Equals(existing.LocalPath, pair.LocalPath, StringComparison.OrdinalIgnoreCase))
                {
                    existing.UpdateMetadata(pair, compiled);
                    continue;
                }

                RemoveWatcher(pair.Id);
                TryCreateWatcher(pair, compiled);
            }
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public void RemoveWatcher(Guid syncPairId)
    {
        if (_watchers.TryRemove(syncPairId, out var state))
        {
            state.Dispose();
        }
    }

    public async Task StopAllWatchersAsync(CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var id in _watchers.Keys.ToList())
            {
                RemoveWatcher(id);
            }
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public void UpdatePairSyncState(Guid syncPairId, bool requiresResync, string? savedFilterHash)
    {
        if (_watchers.TryGetValue(syncPairId, out var state))
        {
            state.UpdateSyncState(requiresResync, savedFilterHash);
        }
    }

    public bool? GetWatchedPairRequiresResync(Guid syncPairId)
        => _watchers.TryGetValue(syncPairId, out var state) ? state.RequiresResync : null;

    public static bool IsWatchedIgnoreFilePath(string relativePath)
        => IsWatchedIgnoreFilePath(relativePath, enabledIgnoreTypes: null);

    public static bool IsWatchedIgnoreFilePath(string relativePath, IReadOnlySet<string>? enabledIgnoreTypes)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        var normalized = relativePath.Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        var depth = segments.Length - 1;
        if (depth > MaxIgnoreScanDepth)
        {
            return false;
        }

        var fileName = segments[^1];
        if (!SupportedIgnoreSet.Contains(fileName))
        {
            return false;
        }

        if (enabledIgnoreTypes is not null && !enabledIgnoreTypes.Contains(fileName))
        {
            return false;
        }

        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (GitignoreToRcloneCompiler.DefaultSkippedScanDirectories.Contains(segments[i]))
            {
                return false;
            }
        }

        return true;
    }

    public void Dispose()
    {
        _syncOrchestrator.PairSyncStateChanged -= OnPairSyncStateChanged;

        foreach (var id in _watchers.Keys.ToList())
        {
            RemoveWatcher(id);
        }

        _refreshLock.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private void OnPairSyncStateChanged(PairSyncStateChangedEventArgs args)
        => UpdatePairSyncState(args.SyncPairId, args.RequiresResync, args.SavedFilterHash);

    private void TryCreateWatcher(SyncPair pair, CompiledFilterDocument compiled)
    {
        try
        {
            var fsw = new FileSystemWatcher(pair.LocalPath)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName
                               | NotifyFilters.DirectoryName
                               | NotifyFilters.LastWrite
                               | NotifyFilters.Size,
                InternalBufferSize = 65536
            };

            var state = new WatchedPairState(pair, compiled, fsw);

            fsw.Changed += (_, e) => HandleFsEvent(state, e.FullPath, isDeletedOrOldPath: false);
            fsw.Created += (_, e) => HandleFsEvent(state, e.FullPath, isDeletedOrOldPath: false);
            fsw.Deleted += (_, e) => HandleFsEvent(state, e.FullPath, isDeletedOrOldPath: true);
            fsw.Renamed += (_, e) =>
            {
                HandleFsEvent(state, e.OldFullPath, isDeletedOrOldPath: true);
                HandleFsEvent(state, e.FullPath, isDeletedOrOldPath: false);
            };
            fsw.Error += (_, e) =>
            {
                _logBuffer.Add(SievraConstants.LogLevels.Warn, $"FileSystemWatcher error on [{state.PairName}]: {e.GetException().Message}");
                ScheduleDebounce(state);
            };

            fsw.EnableRaisingEvents = true;
            _watchers[pair.Id] = state;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not start FileSystemWatcher for pair {PairId} ({Path}).", pair.Id, pair.LocalPath);
            _logBuffer.Add(SievraConstants.LogLevels.Warn, $"Watcher unavailable for '{pair.LocalPath}': {ex.Message}");
        }
    }

    private void HandleFsEvent(WatchedPairState state, string fullPath, bool isDeletedOrOldPath = false)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        var relativePath = Path.GetRelativePath(state.LocalPath, fullPath).Replace('\\', '/');
        if (relativePath.StartsWith("..", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(relativePath))
        {
            return;
        }

        // Suppress watcher feedback loop while rclone is actively writing to this pair's local folder
        if (_syncOrchestrator.IsPairActivelySyncing(state.PairId))
        {
            return;
        }

        // Check if root or nested supported ignore file changed (e.g. .gitignore, packages/web/.gitignore)
        if (state.AutoWatchIgnoreFiles && IsWatchedIgnoreFilePath(relativePath, state.EnabledIgnoreTypes))
        {
            _ = Task.Run(() => HandleIgnoreFileChangedAsync(state, relativePath, fullPath));
            return;
        }

        var isDirectory = Directory.Exists(fullPath);
        var eval = _filterCompiler.EvaluatePath(state.CompiledFilter, relativePath, isDirectory);
        if (!eval.IsIgnored && isDeletedOrOldPath && !isDirectory && !File.Exists(fullPath))
        {
            eval = _filterCompiler.EvaluatePath(state.CompiledFilter, relativePath, isDirectory: true);
        }

        if (eval.IsIgnored)
        {
            return;
        }

        _dirtyPathTracker.MarkDirty(state.PairId, fullPath);
        ScheduleDebounce(state);
    }

    private async Task HandleIgnoreFileChangedAsync(WatchedPairState state, string relativeIgnorePath, string fullPath)
    {
        if (!await state.TryEnterIgnoreRefreshAsync().ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (state.IsDisposed)
            {
                return;
            }

            await Task.Delay(300).ConfigureAwait(false);
            if (state.IsDisposed)
            {
                return;
            }

            await using var db = await _dbContextFactory.CreateDbContextAsync().ConfigureAwait(false);
            var pair = await db.SyncPairs
                .Include(p => p.IgnoreRules)
                .FirstOrDefaultAsync(p => p.Id == state.PairId)
                .ConfigureAwait(false);

            if (pair is null || !pair.AutoWatchIgnoreFiles)
            {
                return;
            }

            _filterCompiler.InvalidatePathCache(pair.LocalPath);
            var compiled = CompilePairFilter(pair);
            state.UpdateMetadata(pair, compiled);

            var hashChanged = !string.Equals(pair.SavedFilterHash, compiled.Hash, StringComparison.Ordinal);
            if (hashChanged && string.Equals(pair.Direction, SievraConstants.SyncDirections.Bisync, StringComparison.OrdinalIgnoreCase))
            {
                pair.RequiresResync = true;
                if (pair.LastStatus != SievraConstants.SyncPairStatuses.Syncing && !pair.IsPaused)
                {
                    pair.LastStatus = SievraConstants.SyncPairStatuses.ResyncRequired;
                }

                await db.SaveChangesAsync().ConfigureAwait(false);
                state.UpdateSyncState(requiresResync: true, pair.SavedFilterHash);
                _logBuffer.Add(
                    SievraConstants.LogLevels.Warn,
                    $"Detected change in '{relativeIgnorePath}' for [{pair.Name}]. Filter hash changed — --resync required.");
                TryNotifyTrayAlert(
                    "Resync Required",
                    $"Ignore file '{relativeIgnorePath}' changed in '{pair.Name}'. Confirm --resync to resume automatic sync.",
                    isError: false);
                _stateNotifier.NotifyStateChanged();
            }
            else if (!state.IsDisposed)
            {
                var ignoreEval = _filterCompiler.EvaluatePath(compiled, relativeIgnorePath, isDirectory: false);
                if (!ignoreEval.IsIgnored)
                {
                    _dirtyPathTracker.MarkDirty(state.PairId, fullPath);
                    ScheduleDebounce(state);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error processing ignore file change '{RelativePath}' for pair {PairId}.", relativeIgnorePath, state.PairId);
        }
        finally
        {
            state.ExitIgnoreRefresh();
        }
    }

    private void TryNotifyTrayAlert(string title, string message, bool isError)
    {
        if (_trayNotificationService is null)
        {
            return;
        }

        try
        {
            _trayNotificationService.NotifyAlert(title, message, isError);
        }
        catch
        {
            // Isolate desktop tray notification failures from file watcher loop.
        }
    }

    private void ScheduleDebounce(WatchedPairState state)
    {
        var targetUtc = _clock.UtcNow.AddSeconds(SievraConstants.WatcherDebounceSeconds);
        var (cts, token) = state.ResetDebounce(targetUtc);
        _stateNotifier.NotifyStateChanged();

        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var remaining = state.GetRemainingSeconds(_clock.UtcNow);
                    if (remaining <= 0)
                    {
                        break;
                    }

                    _stateNotifier.NotifyStateChanged();
                    await Task.Delay(1000, token).ConfigureAwait(false);
                }

                if (token.IsCancellationRequested)
                {
                    return;
                }

                state.ClearDebounceTarget();
                _stateNotifier.NotifyStateChanged();

                // Do not auto-run bisync when --resync is pending user confirmation
                if (state.RequiresResync && string.Equals(state.Direction, SievraConstants.SyncDirections.Bisync, StringComparison.OrdinalIgnoreCase))
                {
                    _logBuffer.Add(
                        SievraConstants.LogLevels.Warn,
                        $"Changes detected in [{state.PairName}], waiting for manual --resync confirmation.");
                    return;
                }

                _logBuffer.Add(SievraConstants.LogLevels.Info, $"FileSystemWatcher debounce elapsed for [{state.PairName}]; enqueueing sync.");
                await _syncOrchestrator.EnqueueAsync(state.PairId, forceResync: false, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Debounce was superseded by a newer file event or disposal.
            }
            finally
            {
                cts.Dispose();
            }
        }, CancellationToken.None);
    }

    private CompiledFilterDocument CompilePairFilter(SyncPair pair)
    {
        IReadOnlyList<string> enabledTypes;
        try
        {
            enabledTypes = JsonSerializer.Deserialize<List<string>>(pair.EnabledIgnoreTypesJson)
                ?? [.. SievraConstants.SupportedIgnoreFiles];
        }
        catch
        {
            enabledTypes = SievraConstants.SupportedIgnoreFiles;
        }

        var presets = pair.IgnoreRules
            .Where(r => r.IsActive && r.Source == SievraConstants.IgnoreRuleSources.Preset)
            .Select(r => r.Pattern)
            .ToList();

        var custom = pair.IgnoreRules
            .Where(r => r.IsActive && r.Source == SievraConstants.IgnoreRuleSources.Manual)
            .Select(r => r.Pattern)
            .ToList();

        return _filterCompiler.Compile(pair.LocalPath, pair.AutoWatchIgnoreFiles, enabledTypes, presets, custom);
    }

    private sealed class WatchedPairState : IDisposable
    {
        private readonly Lock _debounceLock = new();
        private readonly Lock _ignoreLockLifecycle = new();
        private readonly SemaphoreSlim _ignoreRefreshLock = new(1, 1);
        private readonly FileSystemWatcher _watcher;
        private CancellationTokenSource? _debounceCts;
        private DateTime? _debounceTargetUtc;
        private volatile bool _requiresResync;
        private volatile bool _isDisposed;
        private int _activeIgnoreRefreshUsers;
        private bool _ignoreLockDisposed;
        private string? _savedFilterHash;
        private IReadOnlySet<string> _enabledIgnoreTypes;

        public WatchedPairState(SyncPair pair, CompiledFilterDocument compiled, FileSystemWatcher watcher)
        {
            PairId = pair.Id;
            LocalPath = pair.LocalPath;
            PairName = pair.Name;
            Direction = pair.Direction;
            AutoWatchIgnoreFiles = pair.AutoWatchIgnoreFiles;
            _enabledIgnoreTypes = ParseEnabledIgnoreTypesSet(pair.EnabledIgnoreTypesJson);
            _requiresResync = pair.RequiresResync;
            _savedFilterHash = pair.SavedFilterHash;
            CompiledFilter = compiled;
            _watcher = watcher;
        }

        public Guid PairId { get; }
        public string LocalPath { get; }
        public string PairName { get; private set; }
        public string Direction { get; private set; }
        public bool AutoWatchIgnoreFiles { get; private set; }
        public IReadOnlySet<string> EnabledIgnoreTypes => _enabledIgnoreTypes;
        public bool RequiresResync => _requiresResync;
        public bool IsDisposed => _isDisposed;
        public string? SavedFilterHash => _savedFilterHash;
        public CompiledFilterDocument CompiledFilter { get; private set; }

        public async Task<bool> TryEnterIgnoreRefreshAsync()
        {
            SemaphoreSlim sem;
            lock (_ignoreLockLifecycle)
            {
                if (_isDisposed || _ignoreLockDisposed)
                {
                    return false;
                }

                _activeIgnoreRefreshUsers++;
                sem = _ignoreRefreshLock;
            }

            try
            {
                await sem.WaitAsync().ConfigureAwait(false);
                if (_isDisposed)
                {
                    ExitIgnoreRefresh(lockAcquired: true);
                    return false;
                }

                return true;
            }
            catch (ObjectDisposedException)
            {
                ExitIgnoreRefresh(lockAcquired: false);
                return false;
            }
        }

        public void ExitIgnoreRefresh(bool lockAcquired = true)
        {
            if (lockAcquired)
            {
                try
                {
                    _ignoreRefreshLock.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Ignore disposal race.
                }
            }

            bool shouldDisposeNow;
            lock (_ignoreLockLifecycle)
            {
                _activeIgnoreRefreshUsers = Math.Max(0, _activeIgnoreRefreshUsers - 1);
                shouldDisposeNow = _isDisposed && !_ignoreLockDisposed && _activeIgnoreRefreshUsers == 0;
                if (shouldDisposeNow)
                {
                    _ignoreLockDisposed = true;
                }
            }

            if (shouldDisposeNow)
            {
                _ignoreRefreshLock.Dispose();
            }
        }

        public void UpdateMetadata(SyncPair pair, CompiledFilterDocument compiled)
        {
            PairName = pair.Name;
            Direction = pair.Direction;
            AutoWatchIgnoreFiles = pair.AutoWatchIgnoreFiles;
            _enabledIgnoreTypes = ParseEnabledIgnoreTypesSet(pair.EnabledIgnoreTypesJson);
            _requiresResync = pair.RequiresResync;
            _savedFilterHash = pair.SavedFilterHash;
            CompiledFilter = compiled;
        }

        public void UpdateSyncState(bool requiresResync, string? savedFilterHash)
        {
            _requiresResync = requiresResync;
            _savedFilterHash = savedFilterHash;
        }

        public (CancellationTokenSource Cts, CancellationToken Token) ResetDebounce(DateTime targetUtc)
        {
            lock (_debounceLock)
            {
                try { _debounceCts?.Cancel(); } catch (ObjectDisposedException) { /* already disposed by previous task */ }
                var next = new CancellationTokenSource();
                _debounceCts = next;
                _debounceTargetUtc = targetUtc;
                return (next, next.Token);
            }
        }

        public void ClearDebounceTarget()
        {
            lock (_debounceLock)
            {
                _debounceTargetUtc = null;
            }
        }

        public int GetRemainingSeconds(DateTime utcNow)
        {
            lock (_debounceLock)
            {
                if (!_debounceTargetUtc.HasValue)
                {
                    return 0;
                }

                var seconds = (int)Math.Ceiling((_debounceTargetUtc.Value - utcNow).TotalSeconds);
                return seconds > 0 ? seconds : 0;
            }
        }

        public void Dispose()
        {
            _isDisposed = true;
            lock (_debounceLock)
            {
                try { _debounceCts?.Cancel(); } catch (ObjectDisposedException) { /* already disposed by task */ }
                _debounceCts = null;
                _debounceTargetUtc = null;
            }

            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();

            bool shouldDisposeLock;
            lock (_ignoreLockLifecycle)
            {
                shouldDisposeLock = !_ignoreLockDisposed && _activeIgnoreRefreshUsers == 0;
                if (shouldDisposeLock)
                {
                    _ignoreLockDisposed = true;
                }
            }

            if (shouldDisposeLock)
            {
                _ignoreRefreshLock.Dispose();
            }
        }

        private static IReadOnlySet<string> ParseEnabledIgnoreTypesSet(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return SupportedIgnoreSet;
            }

            try
            {
                var parsed = JsonSerializer.Deserialize<List<string>>(json);
                return parsed is null
                    ? SupportedIgnoreSet
                    : new HashSet<string>(parsed, StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                return SupportedIgnoreSet;
            }
        }
    }
}
