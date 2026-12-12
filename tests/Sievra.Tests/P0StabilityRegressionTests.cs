using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sievra.Contracts;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Tests;

public sealed class P0StabilityRegressionTests : IDisposable
{
    private readonly TempTestWorkspace _workspace = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 12, 14, 0, 0, DateTimeKind.Utc));
    private readonly DaemonLogBuffer _logBuffer;
    private readonly DaemonStateNotifier _notifier = new();
    private readonly DirtyPathTracker _dirtyTracker = new();
    private readonly GitignoreToRcloneCompiler _compiler;

    public P0StabilityRegressionTests()
    {
        _logBuffer = new DaemonLogBuffer(_clock);
        _compiler = new GitignoreToRcloneCompiler(_workspace.AppPaths);
    }

    [Fact]
    public async Task TC01_Bootstrapper_StartAsync_RecoversStuckSyncingPairsAndIncompleteLogs()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-recover", SievraConstants.ProviderTypes.Drive, "user@gmail.com");

        var stuckNormal = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "StuckNormal",
            LocalPath = _workspace.CreateSubFolder("StuckNormal"),
            RemoteSubPath = "Backup/StuckNormal",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            LastStatus = SievraConstants.SyncPairStatuses.Syncing,
            IsPaused = false,
            RequiresResync = false
        };

        var stuckPaused = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "StuckPaused",
            LocalPath = _workspace.CreateSubFolder("StuckPaused"),
            RemoteSubPath = "Backup/StuckPaused",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            LastStatus = SievraConstants.SyncPairStatuses.Syncing,
            IsPaused = true,
            RequiresResync = false
        };

        var stuckResync = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "StuckResync",
            LocalPath = _workspace.CreateSubFolder("StuckResync"),
            RemoteSubPath = "Backup/StuckResync",
            Direction = SievraConstants.SyncDirections.Bisync,
            LastStatus = SievraConstants.SyncPairStatuses.Syncing,
            IsPaused = false,
            RequiresResync = true
        };

        var incompleteLog = new SyncLog
        {
            SyncPairId = stuckNormal.Id,
            Direction = stuckNormal.Direction,
            StartedUtc = _clock.UtcNow.AddMinutes(-5),
            FinishedUtc = null,
            Status = SievraConstants.SyncLogStatuses.Failed,
            Message = "In progress"
        };

        var completedLog = new SyncLog
        {
            SyncPairId = stuckNormal.Id,
            Direction = stuckNormal.Direction,
            StartedUtc = _clock.UtcNow.AddMinutes(-20),
            FinishedUtc = _clock.UtcNow.AddMinutes(-19),
            Status = SievraConstants.SyncLogStatuses.Success,
            Message = "Completed"
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.AddRange(stuckNormal, stuckPaused, stuckResync);
            db.SyncLogs.AddRange(incompleteLog, completedLog);
            await db.SaveChangesAsync();
        }

        await using var bootstrapper = new SievraRuntimeBootstrapper(
            _workspace.DatabaseInitializer,
            _workspace.DbContextFactory,
            _clock,
            new FakeRcloneDaemonService(isRunning: true),
            new FakeSyncOrchestrator(),
            new FakeFileWatcherCoordinator(),
            new FakePeriodicSyncScheduler(),
            _logBuffer,
            _notifier,
            NullLogger<SievraRuntimeBootstrapper>.Instance);

        await bootstrapper.StartAsync();

        await using var verifyDb = await _workspace.DbContextFactory.CreateDbContextAsync();
        var pNormal = await verifyDb.SyncPairs.AsNoTracking().FirstAsync(p => p.Id == stuckNormal.Id);
        var pPaused = await verifyDb.SyncPairs.AsNoTracking().FirstAsync(p => p.Id == stuckPaused.Id);
        var pResync = await verifyDb.SyncPairs.AsNoTracking().FirstAsync(p => p.Id == stuckResync.Id);

        Assert.Equal(SievraConstants.SyncPairStatuses.Error, pNormal.LastStatus);
        Assert.Contains("interrupted", pNormal.LastError, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(SievraConstants.SyncPairStatuses.Paused, pPaused.LastStatus);
        Assert.Equal(SievraConstants.SyncPairStatuses.ResyncRequired, pResync.LastStatus);

        var lIncomplete = await verifyDb.SyncLogs.AsNoTracking().FirstAsync(l => l.Id == incompleteLog.Id);
        var lCompleted = await verifyDb.SyncLogs.AsNoTracking().FirstAsync(l => l.Id == completedLog.Id);

        Assert.Equal(_clock.UtcNow, lIncomplete.FinishedUtc);
        Assert.Equal(SievraConstants.SyncLogStatuses.Failed, lIncomplete.Status);
        Assert.Contains("Interrupted", lIncomplete.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(SievraConstants.SyncLogStatuses.Success, lCompleted.Status);
        Assert.Equal("Completed", lCompleted.Message);
    }

    [Fact]
    public async Task TC02_FileWatcherCoordinator_SuppressesEvents_WhilePairIsActivelySyncing()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-suppress", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var folder = _workspace.CreateSubFolder("SuppressFolder");

        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "SuppressPair",
            LocalPath = folder,
            RemoteSubPath = "Backup/Suppress",
            Direction = SievraConstants.SyncDirections.Bisync,
            RequiresResync = false,
            IsEnabled = true,
            IsPaused = false
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var orchestrator = new FakeSyncOrchestrator();
        orchestrator.ActivelySyncingPairs.Add(pair.Id);

        await using var watcher = new FileWatcherCoordinator(
            _workspace.DbContextFactory,
            _compiler,
            _dirtyTracker,
            orchestrator,
            _logBuffer,
            _notifier,
            _clock,
            NullLogger<FileWatcherCoordinator>.Instance);

        await watcher.RefreshWatchersAsync();

        var filePath = Path.Combine(folder, "downloaded-from-remote.txt");
        await File.WriteAllTextAsync(filePath, "hello from remote");
        await Task.Delay(350);

        Assert.False(_dirtyTracker.IsDirty(pair.Id, filePath));
        Assert.Empty(orchestrator.Enqueued);
        Assert.Equal(0, watcher.DebounceSecondsRemaining);
    }

    [Theory]
    [InlineData(".gitignore", true)]
    [InlineData("packages/web/.gitignore", true)]
    [InlineData(@"packages\web\.gitignore", true)]
    [InlineData("src/app/.dockerignore", true)]
    [InlineData("a/b/c/d/e/f/g/h/.gitignore", true)]
    [InlineData("a/b/c/d/e/f/g/h/i/.gitignore", false)]
    [InlineData("node_modules/pkg/.gitignore", false)]
    [InlineData(".git/.gitignore", false)]
    [InlineData("src/bin/Debug/.gitignore", false)]
    [InlineData("src/Program.cs", false)]
    [InlineData("", false)]
    public void TC03_FileWatcherCoordinator_IsWatchedIgnoreFilePath_MatchesValidNested_AndSkipsIgnoredDirs(
        string relativePath,
        bool expected)
    {
        Assert.Equal(expected, FileWatcherCoordinator.IsWatchedIgnoreFilePath(relativePath));
    }

    [Fact]
    public async Task TC04_FileWatcherCoordinator_RapidBurstAndImmediateDispose_DoesNotThrow()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-burst", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var folder = _workspace.CreateSubFolder("BurstFolder");

        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "BurstPair",
            LocalPath = folder,
            RemoteSubPath = "Backup/Burst",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            RequiresResync = false,
            IsEnabled = true,
            IsPaused = false
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var orchestrator = new FakeSyncOrchestrator();
        var watcher = new FileWatcherCoordinator(
            _workspace.DbContextFactory,
            _compiler,
            _dirtyTracker,
            orchestrator,
            _logBuffer,
            _notifier,
            _clock,
            NullLogger<FileWatcherCoordinator>.Instance);

        await watcher.RefreshWatchersAsync();

        for (var i = 0; i < 30; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(folder, $"burst-{i}.txt"), $"payload-{i}");
        }

        await watcher.DisposeAsync();
        Assert.Equal(0, watcher.DebounceSecondsRemaining);
    }

    [Fact]
    public void TC05_RcloneDaemonService_ComputeRestartBackoffDelay_UsesExponentialBackoffWithCap()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), RcloneDaemonService.ComputeRestartBackoffDelay(0));
        Assert.Equal(TimeSpan.FromSeconds(2), RcloneDaemonService.ComputeRestartBackoffDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(4), RcloneDaemonService.ComputeRestartBackoffDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(8), RcloneDaemonService.ComputeRestartBackoffDelay(3));
        Assert.Equal(TimeSpan.FromSeconds(16), RcloneDaemonService.ComputeRestartBackoffDelay(4));
        Assert.Equal(TimeSpan.FromSeconds(32), RcloneDaemonService.ComputeRestartBackoffDelay(5));
        Assert.Equal(TimeSpan.FromSeconds(60), RcloneDaemonService.ComputeRestartBackoffDelay(6));
        Assert.Equal(TimeSpan.FromSeconds(60), RcloneDaemonService.ComputeRestartBackoffDelay(99));
    }

    [Fact]
    public async Task TC06_SyncQueueWorker_IsPairActivelySyncing_TrueDuringBisyncAndCooldown_FalseAfterCooldown()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-active", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var folder = _workspace.CreateSubFolder("ActiveBisync");

        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "ActiveBisync",
            LocalPath = folder,
            RemoteSubPath = "Backup/ActiveBisync",
            Direction = SievraConstants.SyncDirections.Bisync,
            RequiresResync = true,
            IsEnabled = true,
            IsPaused = false
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var pollEnteredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseJobTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var rcClient = new FakeRcloneRcClient
        {
            GetJobStatusHandler = async (jobId, ct) =>
            {
                pollEnteredTcs.TrySetResult();
                await releaseJobTcs.Task.WaitAsync(ct);
                return Result<RcloneJobStatus>.Success(new RcloneJobStatus(jobId, true, true, null, 0.5));
            }
        };

        var daemon = new FakeRcloneDaemonService(isRunning: true);
        await using var worker = new SyncQueueWorker(
            _workspace.DbContextFactory,
            _workspace.AppPaths,
            _clock,
            _compiler,
            daemon,
            rcClient,
            _dirtyTracker,
            _logBuffer,
            _notifier,
            NullLogger<SyncQueueWorker>.Instance);

        var completedTcs = new TaskCompletionSource<PairSyncStateChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.PairSyncStateChanged += args => completedTcs.TrySetResult(args);

        await worker.StartAsync();
        await worker.EnqueueAsync(pair.Id, forceResync: true);

        await pollEnteredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(worker.IsPairActivelySyncing(pair.Id));

        releaseJobTcs.TrySetResult();
        await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Still suppressed during 2-second post-sync cooldown window
        Assert.True(worker.IsPairActivelySyncing(pair.Id));

        // After advancing clock past cooldown window, suppression clears
        _clock.UtcNow = _clock.UtcNow.AddSeconds(3);
        Assert.False(worker.IsPairActivelySyncing(pair.Id));

        await worker.StopAsync();
    }

    private async Task<StorageRemote> SeedRemoteAsync(string rcloneName, string providerType, string hostDisplay)
    {
        var remote = new StorageRemote
        {
            DisplayName = rcloneName,
            RcloneRemoteName = rcloneName,
            ProviderType = providerType,
            HostDisplay = hostDisplay
        };

        await using var db = await _workspace.DbContextFactory.CreateDbContextAsync();
        db.StorageRemotes.Add(remote);
        await db.SaveChangesAsync();
        return remote;
    }

    public void Dispose() => _workspace.Dispose();

    private sealed class FakePeriodicSyncScheduler : IPeriodicSyncScheduler
    {
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
