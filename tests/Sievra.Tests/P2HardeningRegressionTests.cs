using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sievra.Contracts;
using Sievra.Contracts.Remotes;
using Sievra.Contracts.SyncExecution;
using Sievra.Contracts.SyncPairs;
using Sievra.Features.Remotes;
using Sievra.Features.SyncExecution;
using Sievra.Features.SyncPairs;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Tests;

public sealed class P2HardeningRegressionTests : IDisposable
{
    private readonly TempTestWorkspace _workspace = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 12, 18, 0, 0, DateTimeKind.Utc));
    private readonly DaemonLogBuffer _logBuffer;
    private readonly DaemonStateNotifier _notifier = new();
    private readonly DirtyPathTracker _dirtyTracker = new();
    private readonly GitignoreToRcloneCompiler _compiler;

    public P2HardeningRegressionTests()
    {
        _logBuffer = new DaemonLogBuffer(_clock);
        _compiler = new GitignoreToRcloneCompiler(_workspace.AppPaths);
    }

    [Fact]
    public void TC01_FileWatcherCoordinator_RespectsEnabledIgnoreTypes()
    {
        var onlyGitignore = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".gitignore" };
        var emptySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Assert.True(FileWatcherCoordinator.IsWatchedIgnoreFilePath(".gitignore", onlyGitignore));
        Assert.True(FileWatcherCoordinator.IsWatchedIgnoreFilePath("packages/web/.gitignore", onlyGitignore));
        Assert.False(FileWatcherCoordinator.IsWatchedIgnoreFilePath(".dockerignore", onlyGitignore));
        Assert.False(FileWatcherCoordinator.IsWatchedIgnoreFilePath("src/.eslintignore", onlyGitignore));
        Assert.False(FileWatcherCoordinator.IsWatchedIgnoreFilePath(".gitignore", emptySet));
    }

    [Fact]
    public async Task TC02_FileWatcherCoordinator_DeletedIgnoredDirectory_DoesNotTriggerFalseSync()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-del", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var folder = _workspace.CreateSubFolder("DeleteIgnoredDirProject");
        var binDir = _workspace.CreateSubFolder("DeleteIgnoredDirProject", "bin");
        await File.WriteAllTextAsync(Path.Combine(folder, ".gitignore"), "bin/\n");

        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "DeleteIgnoredDirProject",
            LocalPath = folder,
            RemoteSubPath = "Backup/DeleteIgnoredDirProject",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            IsEnabled = true,
            IsPaused = false
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var orchestrator = new FakeSyncOrchestrator();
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

        Directory.Delete(binDir, recursive: true);
        await Task.Delay(350);

        Assert.False(_dirtyTracker.IsDirty(pair.Id, binDir));
        Assert.Empty(orchestrator.Enqueued);
        Assert.Equal(0, watcher.DebounceSecondsRemaining);
    }

    [Fact]
    public async Task TC03_TogglePauseSyncPairHandler_CancelsActiveOrQueuedJob_WhenPausing()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-pause", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var folder = _workspace.CreateSubFolder("PauseProject");

        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "PauseProject",
            LocalPath = folder,
            RemoteSubPath = "Backup/PauseProject",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            IsEnabled = true,
            IsPaused = false,
            LastStatus = SievraConstants.SyncPairStatuses.Syncing
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var orchestrator = new FakeSyncOrchestrator();
        var watcher = new FakeFileWatcherCoordinator();
        var handler = new TogglePauseSyncPairHandler(
            _workspace.DbContextFactory,
            _compiler,
            orchestrator,
            watcher,
            _logBuffer,
            _notifier);

        var pauseResult = await handler.HandleAsync(new TogglePauseSyncPairCommand(pair.Id));
        Assert.True(pauseResult.IsSuccess);
        Assert.True(pauseResult.Value!.IsPaused);
        Assert.Equal(SievraConstants.SyncPairStatuses.Paused, pauseResult.Value.LastStatus);
        Assert.Contains(pair.Id, orchestrator.StoppedPairs);
        Assert.Equal(1, watcher.RefreshCount);
    }

    [Fact]
    public async Task TC04_SyncQueueWorker_PreservesPausedStatus_AndHandlesDeletedPairMidSyncCleanly()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-mid", SievraConstants.ProviderTypes.Drive, "user@gmail.com");

        var pausedPair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "PausedMidSync",
            LocalPath = _workspace.CreateSubFolder("PausedMidSync"),
            RemoteSubPath = "Backup/PausedMidSync",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            IsEnabled = true,
            IsPaused = false
        };

        var deletedPair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "DeletedMidSync",
            LocalPath = _workspace.CreateSubFolder("DeletedMidSync"),
            RemoteSubPath = "Backup/DeletedMidSync",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            IsEnabled = true,
            IsPaused = false
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.AddRange(pausedPair, deletedPair);
            await db.SaveChangesAsync();
        }

        var job1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseJob1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var job2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseJob2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausedDone = new TaskCompletionSource<PairSyncStateChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

        var rcClient = new FakeRcloneRcClient
        {
            GetJobStatusHandler = async (jobId, ct) =>
            {
                if (jobId == 1)
                {
                    job1Entered.TrySetResult();
                    await releaseJob1.Task.WaitAsync(ct);
                }
                else if (jobId == 2)
                {
                    job2Entered.TrySetResult();
                    await releaseJob2.Task.WaitAsync(ct);
                }

                return Result<RcloneJobStatus>.Success(new RcloneJobStatus(jobId, true, true, null, 0.2));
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

        worker.PairSyncStateChanged += args =>
        {
            if (args.SyncPairId == pausedPair.Id)
            {
                pausedDone.TrySetResult(args);
            }
        };

        await worker.StartAsync();
        await worker.EnqueueAsync(pausedPair.Id, forceResync: false);
        await job1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Verify IsPairQueuedOrRunning detects upload-copy jobs too
        Assert.True(worker.IsPairQueuedOrRunning(pausedPair.Id));
        Assert.Single(worker.ActiveTransfers);

        // Pause pair in DB while job #1 is still running
        await using (var pauseDb = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var entity = await pauseDb.SyncPairs.FirstAsync(p => p.Id == pausedPair.Id);
            entity.IsPaused = true;
            entity.LastStatus = SievraConstants.SyncPairStatuses.Paused;
            await pauseDb.SaveChangesAsync();
        }

        releaseJob1.TrySetResult();
        await pausedDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await using (var verifyPausedDb = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var persisted = await verifyPausedDb.SyncPairs.AsNoTracking().FirstAsync(p => p.Id == pausedPair.Id);
            Assert.Equal(SievraConstants.SyncPairStatuses.Paused, persisted.LastStatus);
        }

        // Delete pair while job #2 is still running -> must NOT throw FK exception
        await worker.EnqueueAsync(deletedPair.Id, forceResync: false);
        await job2Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await using (var deleteDb = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var entity = await deleteDb.SyncPairs.FirstAsync(p => p.Id == deletedPair.Id);
            deleteDb.SyncPairs.Remove(entity);
            await deleteDb.SaveChangesAsync();
        }

        releaseJob2.TrySetResult();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (worker.IsPairQueuedOrRunning(deletedPair.Id) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        await worker.StopAsync();

        var errorLogs = _logBuffer.GetLogs(SievraConstants.LogLevels.Error, null);
        Assert.DoesNotContain(errorLogs, l => l.Message.Contains("FOREIGN KEY", StringComparison.OrdinalIgnoreCase));
        var infoLogs = _logBuffer.GetLogs(SievraConstants.LogLevels.Info, null);
        Assert.Contains(infoLogs, l => l.Message.Contains("skipped finalizing because pair was deleted", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TC05_ToggleDaemonHandler_StopsOrchestratorBeforeStoppingDaemon_AndRestartsOnStart()
    {
        var daemon = new FakeRcloneDaemonService(isRunning: true);
        var orchestrator = new FakeSyncOrchestrator();
        var watcher = new FakeFileWatcherCoordinator();
        var handler = new ToggleDaemonHandler(daemon, orchestrator, watcher);

        var stopRes = await handler.HandleAsync(new ToggleDaemonCommand(Start: false));
        Assert.True(stopRes.IsSuccess);
        Assert.False(stopRes.Value!.IsRunning);
        Assert.Equal(1, orchestrator.StopCount);
        Assert.NotNull(stopRes.Value.ActiveTransfers);

        var startRes = await handler.HandleAsync(new ToggleDaemonCommand(Start: true));
        Assert.True(startRes.IsSuccess);
        Assert.True(startRes.Value!.IsRunning);
        Assert.Equal(1, orchestrator.StartCount);
    }

    [Fact]
    public async Task TC06_GitignoreCompiler_WriteFilterFileAtomically_HandlesConcurrentWritesWithoutSharingViolation()
    {
        var pairId = Guid.NewGuid();
        var tasks = Enumerable.Range(0, 12)
            .Select(i => _compiler.WriteFilterFileAtomicallyAsync(pairId, $"# run {i}\n- *.tmp\n"))
            .ToArray();

        var paths = await Task.WhenAll(tasks);
        Assert.All(paths, p => Assert.True(File.Exists(p)));

        var leftoverTemps = Directory.GetFiles(_workspace.AppPaths.FiltersDir, "*.tmp");
        Assert.Empty(leftoverTemps);
    }

    [Fact]
    public async Task TC07_AddSmbRemoteHandler_TrimsLeadingBackslashesFromHost()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var rcClient = new FakeRcloneRcClient();
        var handler = new AddSmbRemoteHandler(_workspace.DbContextFactory, rcClient, _logBuffer, _notifier, _clock);

        var result = await handler.HandleAsync(new AddSmbRemoteCommand(
            DisplayName: "Home NAS",
            Host: @"\\192.168.1.50\",
            Port: 445,
            ShareName: @"\Backups\",
            Username: "kevin",
            Password: "secret",
            Domain: null));

        Assert.True(result.IsSuccess);
        Assert.Equal(@"\\192.168.1.50\Backups", result.Value!.HostDisplay);

        var createdPayload = Assert.Single(rcClient.CreatedConfigs);
        var parameters = Assert.IsType<Dictionary<string, object?>>(createdPayload["parameters"]);
        Assert.Equal("192.168.1.50", parameters["host"]);
    }

    [Fact]
    public void TC08_BrowseRemoteFoldersHandler_ResolveSafeLocalPath_HandlesDriveRootAndBlocksTraversal()
    {
        var safeRoot = _workspace.CreateSubFolder("UsbSafeRoot");
        var expectedChild = Path.Combine(safeRoot, "Archive", "2026");
        Assert.Equal(expectedChild, BrowseRemoteFoldersHandler.ResolveSafeLocalPath(safeRoot, "Archive/2026"));
        Assert.Null(BrowseRemoteFoldersHandler.ResolveSafeLocalPath(safeRoot, "../Outside"));

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(@"E:\Backups\Sievra", BrowseRemoteFoldersHandler.ResolveSafeLocalPath(@"E:\", "Backups/Sievra"));
            Assert.Equal(@"E:\Backups", BrowseRemoteFoldersHandler.ResolveSafeLocalPath("E:", "Backups"));
        }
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
}
