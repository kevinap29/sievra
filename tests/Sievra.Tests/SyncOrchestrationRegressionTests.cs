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
using Sievra.Infrastructure.Sync;

namespace Sievra.Tests;

public sealed class SyncOrchestrationRegressionTests : IDisposable
{
    private readonly TempTestWorkspace _workspace = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 12, 2, 0, 0, DateTimeKind.Utc));
    private readonly DaemonLogBuffer _logBuffer;
    private readonly DaemonStateNotifier _notifier = new();
    private readonly DirtyPathTracker _dirtyTracker = new();
    private readonly GitignoreToRcloneCompiler _compiler;

    public SyncOrchestrationRegressionTests()
    {
        _logBuffer = new DaemonLogBuffer(_clock);
        _compiler = new GitignoreToRcloneCompiler(_workspace.AppPaths);
    }

    [Fact]
    public async Task SyncQueueWorker_RefusesSilentResync_WhenRequiresResyncOrHashChanged_AndForceResyncIsFalse()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-safe", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var folder = _workspace.CreateSubFolder("SafeBisync");
        await File.WriteAllTextAsync(Path.Combine(folder, ".gitignore"), "bin/\n");

        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "SafeBisync",
            LocalPath = folder,
            RemoteSubPath = "Backup/SafeBisync",
            Direction = SievraConstants.SyncDirections.Bisync,
            RequiresResync = true,
            SavedFilterHash = null,
            LastStatus = SievraConstants.SyncPairStatuses.Pending
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var rcClient = new FakeRcloneRcClient();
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

        var stateChangedTcs = new TaskCompletionSource<PairSyncStateChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.PairSyncStateChanged += args => stateChangedTcs.TrySetResult(args);

        await worker.StartAsync();
        await worker.EnqueueAsync(pair.Id, forceResync: false);

        var eventArgs = await stateChangedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync();

        // Must NOT silently run rclone sync when forceResync == false
        Assert.Empty(rcClient.StartedJobs);
        Assert.Equal(pair.Id, eventArgs.SyncPairId);
        Assert.True(eventArgs.RequiresResync);

        await using (var verifyDb = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var persisted = await verifyDb.SyncPairs.AsNoTracking().FirstAsync(p => p.Id == pair.Id);
            Assert.True(persisted.RequiresResync);
            Assert.Equal(SievraConstants.SyncPairStatuses.ResyncRequired, persisted.LastStatus);
        }

        // Case 2: RequiresResync was false, but SavedFilterHash drifted (stale hash) -> still refuses silent resync
        await using (var driftDb = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var entity = await driftDb.SyncPairs.FirstAsync(p => p.Id == pair.Id);
            entity.RequiresResync = false;
            entity.SavedFilterHash = "stale-previous-hash";
            entity.LastStatus = SievraConstants.SyncPairStatuses.Synced;
            await driftDb.SaveChangesAsync();
        }

        var driftTcs = new TaskCompletionSource<PairSyncStateChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.PairSyncStateChanged += args => driftTcs.TrySetResult(args);

        await worker.StartAsync();
        await worker.EnqueueAsync(pair.Id, forceResync: false);

        var driftArgs = await driftTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync();

        Assert.Empty(rcClient.StartedJobs);
        Assert.True(driftArgs.RequiresResync);

        await using (var verifyDriftDb = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var persisted = await verifyDriftDb.SyncPairs.AsNoTracking().FirstAsync(p => p.Id == pair.Id);
            Assert.True(persisted.RequiresResync);
            Assert.Equal(SievraConstants.SyncPairStatuses.ResyncRequired, persisted.LastStatus);
        }
    }

    [Fact]
    public async Task SyncQueueWorker_ExplicitForceResync_ClearsRequiresResync_SavesHash_AndUpdatesWatcherCache()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-resync", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var folder = _workspace.CreateSubFolder("ResyncWatched");
        await File.WriteAllTextAsync(Path.Combine(folder, ".gitignore"), "*.tmp\n");

        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "ResyncWatched",
            LocalPath = folder,
            RemoteSubPath = "Backup/ResyncWatched",
            Direction = SievraConstants.SyncDirections.Bisync,
            InitialResyncMode = SievraConstants.ResyncModes.Newer,
            RequiresResync = true,
            SavedFilterHash = null,
            LastStatus = SievraConstants.SyncPairStatuses.ResyncRequired
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var rcClient = new FakeRcloneRcClient();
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

        await using var watcher = new FileWatcherCoordinator(
            _workspace.DbContextFactory,
            _compiler,
            _dirtyTracker,
            worker,
            _logBuffer,
            _notifier,
            _clock,
            NullLogger<FileWatcherCoordinator>.Instance);

        await watcher.RefreshWatchersAsync();
        Assert.True(watcher.GetWatchedPairRequiresResync(pair.Id));

        var completedTcs = new TaskCompletionSource<PairSyncStateChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.PairSyncStateChanged += args => completedTcs.TrySetResult(args);

        await worker.StartAsync();
        await worker.EnqueueAsync(pair.Id, forceResync: true);

        var completedArgs = await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync();

        // Explicit forceResync == true runs /sync/bisync with resync: true & resyncMode: "newer"
        var job = Assert.Single(rcClient.StartedJobs);
        Assert.Equal("/sync/bisync", job.Endpoint);
        Assert.Equal(true, job.Payload["resync"]);
        Assert.Equal("newer", job.Payload["resyncMode"]);

        Assert.False(completedArgs.RequiresResync);
        Assert.False(string.IsNullOrWhiteSpace(completedArgs.SavedFilterHash));

        // FileWatcherCoordinator cache MUST immediately reflect RequiresResync == false
        Assert.False(watcher.GetWatchedPairRequiresResync(pair.Id));

        await using (var verifyDb = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var persisted = await verifyDb.SyncPairs.AsNoTracking().FirstAsync(p => p.Id == pair.Id);
            Assert.False(persisted.RequiresResync);
            Assert.Equal(completedArgs.SavedFilterHash, persisted.SavedFilterHash);
            Assert.Equal(SievraConstants.SyncPairStatuses.Synced, persisted.LastStatus);
        }
    }

    [Fact]
    public async Task TriggerSyncAllCommand_SkipsBisyncPairsRequiringResync_EnqueuesReadyPairsOnly()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-all", SievraConstants.ProviderTypes.Drive, "user@gmail.com");

        var pendingResyncDir = _workspace.CreateSubFolder("PairNeedsResync");
        var readyBisyncDir = _workspace.CreateSubFolder("PairReadyBisync");
        var oneWayDir = _workspace.CreateSubFolder("PairOneWay");

        var pairNeedsResync = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "PairNeedsResync",
            LocalPath = pendingResyncDir,
            RemoteSubPath = "Backup/NeedsResync",
            Direction = SievraConstants.SyncDirections.Bisync,
            RequiresResync = true,
            IsEnabled = true,
            IsPaused = false
        };
        var pairReadyBisync = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "PairReadyBisync",
            LocalPath = readyBisyncDir,
            RemoteSubPath = "Backup/ReadyBisync",
            Direction = SievraConstants.SyncDirections.Bisync,
            RequiresResync = false,
            IsEnabled = true,
            IsPaused = false
        };
        var pairOneWay = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "PairOneWay",
            LocalPath = oneWayDir,
            RemoteSubPath = "Backup/OneWay",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            RequiresResync = false,
            IsEnabled = true,
            IsPaused = false
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.AddRange(pairNeedsResync, pairReadyBisync, pairOneWay);
            await db.SaveChangesAsync();
        }

        var daemon = new FakeRcloneDaemonService(isRunning: true);
        var orchestrator = new FakeSyncOrchestrator();
        var handler = new TriggerSyncHandler(_workspace.DbContextFactory, daemon, orchestrator, _logBuffer);

        var result = await handler.HandleAsync(new TriggerSyncAllCommand());

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Value);
        Assert.Equal(2, orchestrator.Enqueued.Count);
        Assert.DoesNotContain(orchestrator.Enqueued, x => x.PairId == pairNeedsResync.Id);
        Assert.Contains(orchestrator.Enqueued, x => x.PairId == pairReadyBisync.Id && !x.ForceResync);
        Assert.Contains(orchestrator.Enqueued, x => x.PairId == pairOneWay.Id && !x.ForceResync);
    }

    [Fact]
    public async Task LocalRemote_AddedWhileDaemonOffline_SyncsDirectlyToLocalPathWithoutRcloneConfAlias()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();

        var usbBackupRoot = _workspace.CreateSubFolder("UsbDriveRoot");
        var localProject = _workspace.CreateSubFolder("LocalProject");
        await File.WriteAllTextAsync(Path.Combine(localProject, "app.cs"), "// hello");

        // 1. Add Local/USB remote without daemon running
        var addLocalHandler = new AddLocalRemoteHandler(_workspace.DbContextFactory, _logBuffer, _notifier, _clock);
        var remoteResult = await addLocalHandler.HandleAsync(new AddLocalRemoteCommand("USB Backup", usbBackupRoot));
        Assert.True(remoteResult.IsSuccess);

        // 2. Create SyncPair targeting RemoteSubPath "Archive/LocalProject"
        var watcher = new FakeFileWatcherCoordinator();
        var fakeOrchestrator = new FakeSyncOrchestrator();
        var createPairHandler = new CreateSyncPairHandler(
            _workspace.DbContextFactory, _compiler, watcher, fakeOrchestrator, _logBuffer, _notifier, _clock);
        var pairResult = await createPairHandler.HandleAsync(new CreateSyncPairCommand(
            remoteResult.Value!.Id,
            localProject,
            "Archive/LocalProject",
            SievraConstants.SyncDirections.UploadCopy,
            SievraConstants.ConflictPolicies.None,
            SievraConstants.ResyncModes.Newer,
            15,
            false));
        Assert.True(pairResult.IsSuccess);

        var expectedTargetDir = Path.Combine(usbBackupRoot, "Archive", "LocalProject");
        Assert.Equal(expectedTargetDir, pairResult.Value!.RemoteFullPath);

        // 3. Daemon comes online -> SyncQueueWorker addresses direct local filesystem path
        var rcClient = new FakeRcloneRcClient();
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

        var doneTcs = new TaskCompletionSource<PairSyncStateChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.PairSyncStateChanged += args => doneTcs.TrySetResult(args);

        await worker.StartAsync();
        await worker.EnqueueAsync(pairResult.Value.Id, forceResync: false);
        await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync();

        var job = Assert.Single(rcClient.StartedJobs);
        Assert.Equal("/sync/copy", job.Endpoint);
        Assert.Equal(expectedTargetDir, job.Payload["dstFs"]);
        Assert.True(Directory.Exists(expectedTargetDir));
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
