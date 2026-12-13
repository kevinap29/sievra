using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sievra.Contracts.Platform;
using Sievra.Contracts.Remotes;
using Sievra.Contracts.Settings;
using Sievra.Contracts.SyncExecution;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Abstractions;
using Sievra.Shared.Kernel.Paths;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Tests;

internal sealed class TempTestWorkspace : IDisposable
{
    public TempTestWorkspace()
    {
        RootDir = Path.Combine(Path.GetTempPath(), "sievra-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(RootDir);
        AppPaths = new AppPaths(Path.Combine(RootDir, "appdata"), Path.Combine(RootDir, "tools", "rclone", "rclone.exe"));
        AppPaths.EnsureDirectoriesExist();

        var interceptor = new SqlitePragmaInterceptor();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={AppPaths.DatabasePath}")
            .AddInterceptors(interceptor)
            .Options;

        DbContextFactory = new SimpleDbContextFactory(options);
        DatabaseInitializer = new DatabaseInitializer(DbContextFactory, AppPaths, NullLogger<DatabaseInitializer>.Instance);
    }

    public string RootDir { get; }
    public AppPaths AppPaths { get; }
    public IDbContextFactory<AppDbContext> DbContextFactory { get; }
    public DatabaseInitializer DatabaseInitializer { get; }

    public string CreateSubFolder(params string[] segments)
    {
        var path = Path.Combine([RootDir, .. segments]);
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(RootDir))
            {
                Directory.Delete(RootDir, recursive: true);
            }
        }
        catch
        {
            // Ignore transient file lock cleanup in temp folder.
        }
    }

    private sealed class SimpleDbContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }
}

internal sealed class FakeClock(DateTime utcNow) : ISystemClock
{
    public DateTime UtcNow { get; set; } = utcNow;
    public DateTime Now => UtcNow.ToLocalTime();
}

internal sealed class FakeRcloneDaemonService(bool isRunning = true) : IRcloneDaemonService
{
    public bool IsRunning { get; set; } = isRunning;
    public bool IsRcloneBinaryPresent { get; set; } = true;
    public string? RcloneVersion => "v1.68.2";
    public string? EndpointUrl => "http://127.0.0.1:55777";
    public string? EndpointDisplay => "127.0.0.1:55777";
    public int? ProcessId => 12345;
    public string? StartupError => null;
    public string? BasicAuthHeaderValue => "dGVzdDp0ZXN0";

    public List<TimeSpan> ResumeNotifications { get; } = [];

    public Task<Result> StartAsync(CancellationToken ct = default)
    {
        IsRunning = true;
        return Task.FromResult(Result.Success());
    }

    public Task StopAsync(CancellationToken ct = default)
    {
        IsRunning = false;
        return Task.FromResult(Result.Success());
    }

    public void NotifySystemResume(TimeSpan gracePeriod)
        => ResumeNotifications.Add(gracePeriod);

    public void Dispose() { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeRcloneRcClient : IRcloneRcClient
{
    public int DeleteConfigCallCount { get; private set; }
    public List<Dictionary<string, object?>> CreatedConfigs { get; } = [];
    public List<(string Endpoint, Dictionary<string, object?> Payload)> StartedJobs { get; } = [];
    public List<string> DeletedStatsGroups { get; } = [];
    public List<long> StoppedJobIds { get; } = [];
    public Func<string, Result<RcloneAboutResult>>? AboutHandler { get; set; }
    public Func<string, Dictionary<string, object?>, CancellationToken, Task<Result<long>>>? StartAsyncSyncJobHandler { get; set; }
    public Func<long, CancellationToken, Task<Result<RcloneJobStatus>>>? GetJobStatusHandler { get; set; }
    public Func<string, CancellationToken, Task<Result<RcloneCoreStats>>>? GetCoreStatsHandler { get; set; }

    public Task<Result<JsonDocument>> PostAsync(string endpoint, object? payload, CancellationToken ct = default)
        => Task.FromResult(Result<JsonDocument>.Success(JsonDocument.Parse("{}")));

    public Task<Result<RcloneAboutResult>> GetAboutOrFsInfoAsync(string fsSpec, CancellationToken ct = default)
    {
        if (AboutHandler is not null)
        {
            return Task.FromResult(AboutHandler(fsSpec));
        }

        return Task.FromResult(Result<RcloneAboutResult>.Success(new RcloneAboutResult(true, 1000, 200, 800)));
    }

    public Task<Result<IReadOnlyList<RemoteFolderDto>>> ListFoldersAsync(string fsSpec, string subPath, CancellationToken ct = default)
        => Task.FromResult(Result<IReadOnlyList<RemoteFolderDto>>.Success([]));

    public Task<Result> MakeDirectoryAsync(string fsSpec, string remotePath, CancellationToken ct = default)
        => Task.FromResult(Result.Success());

    public Task<Result> CreateConfigAsync(Dictionary<string, object?> payload, CancellationToken ct = default)
    {
        CreatedConfigs.Add(payload);
        return Task.FromResult(Result.Success());
    }

    public Task<Result> DeleteConfigAsync(string remoteName, CancellationToken ct = default)
    {
        DeleteConfigCallCount++;
        return Task.FromResult(Result.Success());
    }

    public Task<Result<long>> StartAsyncSyncJobAsync(string endpoint, Dictionary<string, object?> payload, CancellationToken ct = default)
    {
        StartedJobs.Add((endpoint, payload));
        if (StartAsyncSyncJobHandler is not null)
        {
            return StartAsyncSyncJobHandler(endpoint, payload, ct);
        }

        return Task.FromResult(Result<long>.Success(StartedJobs.Count));
    }

    public Task<Result<RcloneJobStatus>> GetJobStatusAsync(long jobId, CancellationToken ct = default)
        => GetJobStatusHandler is not null
            ? GetJobStatusHandler(jobId, ct)
            : Task.FromResult(Result<RcloneJobStatus>.Success(new RcloneJobStatus(jobId, true, true, null, 0.5)));

    public Task<Result<RcloneCoreStats>> GetCoreStatsAsync(string group, CancellationToken ct = default)
        => GetCoreStatsHandler is not null
            ? GetCoreStatsHandler(group, ct)
            : Task.FromResult(Result<RcloneCoreStats>.Success(new RcloneCoreStats(0, 0, 0, 0, 0, 0, null)));

    public Task<Result> DeleteStatsGroupAsync(string group, CancellationToken ct = default)
    {
        DeletedStatsGroups.Add(group);
        return Task.FromResult(Result.Success());
    }

    public Task<Result> StopJobAsync(long jobId, CancellationToken ct = default)
    {
        StoppedJobIds.Add(jobId);
        return Task.FromResult(Result.Success());
    }
}

internal sealed class FakeSyncOrchestrator : ISyncOrchestrator
{
    public List<(Guid PairId, bool ForceResync)> Enqueued { get; } = [];
    public List<Guid> StoppedPairs { get; } = [];
    public HashSet<Guid> ActivelySyncingPairs { get; } = [];
    public HashSet<Guid> QueuedOrRunningPairs { get; } = [];
    public int StartCount { get; private set; }
    public int StopCount { get; private set; }
    public int QueueCount => Enqueued.Count;
    public ActiveTransferDto? ActiveTransfer => null;
    public IReadOnlyList<ActiveTransferDto> ActiveTransfers => [];

    public event Action<PairSyncStateChangedEventArgs>? PairSyncStateChanged;

    public bool IsPairActivelySyncing(Guid syncPairId) => ActivelySyncingPairs.Contains(syncPairId);
    public bool IsPairQueuedOrRunning(Guid syncPairId) => QueuedOrRunningPairs.Contains(syncPairId);

    public void SimulatePairSyncStateChanged(Guid pairId, bool requiresResync, string? savedFilterHash)
        => PairSyncStateChanged?.Invoke(new PairSyncStateChangedEventArgs(pairId, requiresResync, savedFilterHash));

    public Task<Result> EnqueueAsync(Guid syncPairId, bool forceResync = false, CancellationToken ct = default)
    {
        Enqueued.Add((syncPairId, forceResync));
        return Task.FromResult(Result.Success());
    }

    public Task<Result> StopPairJobAsync(Guid syncPairId, CancellationToken ct = default)
    {
        StoppedPairs.Add(syncPairId);
        return Task.FromResult(Result.Success());
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        StartCount++;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct = default)
    {
        StopCount++;
        return Task.CompletedTask;
    }

    public void Dispose() { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeFileWatcherCoordinator : IFileWatcherCoordinator
{
    public int RefreshCount { get; private set; }
    public List<Guid> RemovedWatchers { get; } = [];
    public int DebounceSecondsRemaining => 0;

    public Task RefreshWatchersAsync(CancellationToken ct = default)
    {
        RefreshCount++;
        return Task.CompletedTask;
    }

    public void RemoveWatcher(Guid syncPairId) => RemovedWatchers.Add(syncPairId);
    public void UpdatePairSyncState(Guid syncPairId, bool requiresResync, string? savedFilterHash) { }
    public void Dispose() { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeStartupRegistrationService(bool isSupported = true, bool initiallyEnabled = false)
    : IStartupRegistrationService
{
    public bool IsSupported { get; set; } = isSupported;
    public bool EnabledState { get; set; } = initiallyEnabled;
    public Result? NextSetResult { get; set; }
    public List<bool> SetEnabledCalls { get; } = [];

    public bool IsEnabled() => EnabledState;

    public Result SetEnabled(bool enabled)
    {
        SetEnabledCalls.Add(enabled);
        if (NextSetResult is { IsFailure: true } failure)
        {
            return failure;
        }

        EnabledState = enabled;
        return Result.Success();
    }
}

internal sealed class FakeAppPreferencesRuntimeSync : IAppPreferencesRuntimeSync
{
    public List<AppPreferencesDto> Applied { get; } = [];
    public AppPreferencesDto? LastApplied => Applied.Count > 0 ? Applied[^1] : null;

    public void ApplyPreferences(AppPreferencesDto preferences) => Applied.Add(preferences);
}

internal sealed class FakeTrayNotificationService : ITrayNotificationService
{
    public List<(string Title, string Message, bool IsError)> Alerts { get; } = [];

    public void NotifyAlert(string title, string message, bool isError = false)
        => Alerts.Add((title, message, isError));
}

internal sealed class FakeRcloneDryRunService : IRcloneDryRunService
{
    public List<(string PairName, SyncPayloadOptions Options)> Calls { get; } = [];
    public Func<string, SyncPayloadOptions, CancellationToken, Task<Result<DryRunPreviewDto>>>? Handler { get; set; }

    public Task<Result<DryRunPreviewDto>> RunDryRunAsync(
        string pairName,
        SyncPayloadOptions options,
        CancellationToken ct = default)
    {
        Calls.Add((pairName, options));
        if (Handler is not null)
        {
            return Handler(pairName, options, ct);
        }

        return Task.FromResult(Result<DryRunPreviewDto>.Success(new DryRunPreviewDto(
            SyncPairId: options.SyncPairId,
            PairName: pairName,
            Direction: options.Direction,
            IsResync: options.IsResync,
            TotalCopies: 2,
            TotalUpdates: 1,
            TotalDeletes: 0,
            TotalOther: 0,
            TotalBytes: 4096,
            ItemsTruncated: false,
            Items:
            [
                new DryRunChangeItemDto("src/app.cs", Sievra.Contracts.SievraConstants.DryRunActions.Copy, 2048, "Skipped copy"),
                new DryRunChangeItemDto("README.md", Sievra.Contracts.SievraConstants.DryRunActions.Update, 2048, "Skipped update")
            ],
            Warnings: [],
            DurationSeconds: 0.42)));
    }
}
