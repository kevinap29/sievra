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
    void RemoveWatcher(Guid syncPairId);
    void UpdatePairSyncState(Guid syncPairId, bool requiresResync, string? savedFilterHash);
}

public sealed class FileWatcherCoordinator : IFileWatcherCoordinator
{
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
        ILogger<FileWatcherCoordinator> logger)
    {
        _dbContextFactory = dbContextFactory;
        _filterCompiler = filterCompiler;
        _dirtyPathTracker = dirtyPathTracker;
        _syncOrchestrator = syncOrchestrator;
        _logBuffer = logBuffer;
        _stateNotifier = stateNotifier;
        _clock = clock;
        _logger = logger;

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

    public void UpdatePairSyncState(Guid syncPairId, bool requiresResync, string? savedFilterHash)
    {
        if (_watchers.TryGetValue(syncPairId, out var state))
        {
            state.UpdateSyncState(requiresResync, savedFilterHash);
        }
    }

    public bool? GetWatchedPairRequiresResync(Guid syncPairId)
        => _watchers.TryGetValue(syncPairId, out var state) ? state.RequiresResync : null;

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

            fsw.Changed += (_, e) => HandleFsEvent(state, e.FullPath);
            fsw.Created += (_, e) => HandleFsEvent(state, e.FullPath);
            fsw.Deleted += (_, e) => HandleFsEvent(state, e.FullPath);
            fsw.Renamed += (_, e) =>
            {
                HandleFsEvent(state, e.OldFullPath);
                HandleFsEvent(state, e.FullPath);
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

    private void HandleFsEvent(WatchedPairState state, string fullPath)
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

        // Check if root-level supported ignore file changed (e.g. .gitignore)
        var isRootIgnoreFile = !relativePath.Contains('/') && SupportedIgnoreSet.Contains(relativePath);
        if (isRootIgnoreFile && state.AutoWatchIgnoreFiles)
        {
            _ = Task.Run(() => HandleRootIgnoreFileChangedAsync(state, relativePath));
            return;
        }

        var isDirectory = Directory.Exists(fullPath);
        var eval = _filterCompiler.EvaluatePath(state.CompiledFilter, relativePath, isDirectory);
        if (eval.IsIgnored)
        {
            return;
        }

        _dirtyPathTracker.MarkDirty(state.PairId, fullPath);
        ScheduleDebounce(state);
    }

    private async Task HandleRootIgnoreFileChangedAsync(WatchedPairState state, string ignoreFileName)
    {
        try
        {
            await Task.Delay(300).ConfigureAwait(false);
            await using var db = await _dbContextFactory.CreateDbContextAsync().ConfigureAwait(false);
            var pair = await db.SyncPairs
                .Include(p => p.IgnoreRules)
                .FirstOrDefaultAsync(p => p.Id == state.PairId)
                .ConfigureAwait(false);

            if (pair is null || !pair.AutoWatchIgnoreFiles)
            {
                return;
            }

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
                    $"Detected change in '{ignoreFileName}' for [{pair.Name}]. Filter hash changed — --resync required.");
                _stateNotifier.NotifyStateChanged();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error processing root ignore file change for pair {PairId}.", state.PairId);
        }
    }

    private void ScheduleDebounce(WatchedPairState state)
    {
        var targetUtc = _clock.UtcNow.AddSeconds(SievraConstants.WatcherDebounceSeconds);
        var cts = state.ResetDebounce(targetUtc);
        _stateNotifier.NotifyStateChanged();

        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    var remaining = state.GetRemainingSeconds(_clock.UtcNow);
                    if (remaining <= 0)
                    {
                        break;
                    }

                    _stateNotifier.NotifyStateChanged();
                    await Task.Delay(1000, cts.Token).ConfigureAwait(false);
                }

                if (cts.Token.IsCancellationRequested)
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
        });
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
        private readonly FileSystemWatcher _watcher;
        private CancellationTokenSource? _debounceCts;
        private DateTime? _debounceTargetUtc;
        private volatile bool _requiresResync;
        private string? _savedFilterHash;

        public WatchedPairState(SyncPair pair, CompiledFilterDocument compiled, FileSystemWatcher watcher)
        {
            PairId = pair.Id;
            LocalPath = pair.LocalPath;
            PairName = pair.Name;
            Direction = pair.Direction;
            AutoWatchIgnoreFiles = pair.AutoWatchIgnoreFiles;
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
        public bool RequiresResync => _requiresResync;
        public string? SavedFilterHash => _savedFilterHash;
        public CompiledFilterDocument CompiledFilter { get; private set; }

        public void UpdateMetadata(SyncPair pair, CompiledFilterDocument compiled)
        {
            PairName = pair.Name;
            Direction = pair.Direction;
            AutoWatchIgnoreFiles = pair.AutoWatchIgnoreFiles;
            _requiresResync = pair.RequiresResync;
            _savedFilterHash = pair.SavedFilterHash;
            CompiledFilter = compiled;
        }

        public void UpdateSyncState(bool requiresResync, string? savedFilterHash)
        {
            _requiresResync = requiresResync;
            _savedFilterHash = savedFilterHash;
        }

        public CancellationTokenSource ResetDebounce(DateTime targetUtc)
        {
            lock (_debounceLock)
            {
                _debounceCts?.Cancel();
                _debounceCts?.Dispose();
                _debounceCts = new CancellationTokenSource();
                _debounceTargetUtc = targetUtc;
                return _debounceCts;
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
            lock (_debounceLock)
            {
                _debounceCts?.Cancel();
                _debounceCts?.Dispose();
                _debounceCts = null;
                _debounceTargetUtc = null;
            }

            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
        }
    }
}
