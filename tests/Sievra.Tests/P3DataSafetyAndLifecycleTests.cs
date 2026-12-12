using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sievra.Contracts;
using Sievra.Contracts.DiskExplorer;
using Sievra.Contracts.IgnoreRules;
using Sievra.Contracts.Remotes;
using Sievra.Contracts.SyncPairs;
using Sievra.Features.DiskExplorer;
using Sievra.Features.Remotes;
using Sievra.Features.SyncPairs;
using Sievra.Infrastructure.Disk;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Tests;

public sealed class P3DataSafetyAndLifecycleTests : IDisposable
{
    private readonly TempTestWorkspace _workspace = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 12, 23, 0, 0, DateTimeKind.Utc));
    private readonly DaemonLogBuffer _logBuffer;
    private readonly DaemonStateNotifier _notifier = new();
    private readonly DirtyPathTracker _dirtyTracker = new();
    private readonly GitignoreToRcloneCompiler _compiler;

    public P3DataSafetyAndLifecycleTests()
    {
        _logBuffer = new DaemonLogBuffer(_clock);
        _compiler = new GitignoreToRcloneCompiler(_workspace.AppPaths);
    }

    [Fact]
    public async Task TC01_CreateSyncPair_BlocksLocalRemoteSelfOverlap_AndRemoteSubPathTraversal()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var workDir = _workspace.CreateSubFolder("Work");
        var nestedBackupDir = _workspace.CreateSubFolder("Work", "Backup");
        var localRemote = await SeedRemoteAsync("local-nested", SievraConstants.ProviderTypes.Local, nestedBackupDir);

        var handler = new CreateSyncPairHandler(
            _workspace.DbContextFactory,
            _compiler,
            new FakeFileWatcherCoordinator(),
            new FakeSyncOrchestrator(),
            _logBuffer,
            _notifier,
            _clock);

        // LocalPath wrapping its own Local/USB remote destination MUST be blocked
        var selfOverlap = await handler.HandleAsync(new CreateSyncPairCommand(
            localRemote.Id,
            workDir,
            string.Empty,
            SievraConstants.SyncDirections.UploadCopy,
            SievraConstants.ConflictPolicies.None,
            SievraConstants.ResyncModes.Newer,
            15,
            false));
        Assert.True(selfOverlap.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ConflictOverlap, selfOverlap.Error!.Code);

        // Exact same LocalPath and Local/USB destination MUST be blocked
        var exactOverlap = await handler.HandleAsync(new CreateSyncPairCommand(
            localRemote.Id,
            nestedBackupDir,
            string.Empty,
            SievraConstants.SyncDirections.UploadCopy,
            SievraConstants.ConflictPolicies.None,
            SievraConstants.ResyncModes.Newer,
            15,
            false));
        Assert.True(exactOverlap.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ConflictOverlap, exactOverlap.Error!.Code);

        // Path traversal segments in RemoteSubPath MUST be rejected
        var traversal = await handler.HandleAsync(new CreateSyncPairCommand(
            localRemote.Id,
            _workspace.CreateSubFolder("Other"),
            "../Escape",
            SievraConstants.SyncDirections.UploadCopy,
            SievraConstants.ConflictPolicies.None,
            SievraConstants.ResyncModes.Newer,
            15,
            false));
        Assert.True(traversal.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, traversal.Error!.Code);

        // Malformed LocalPath MUST return ValidationFailed instead of throwing
        var badPath = await handler.HandleAsync(new CreateSyncPairCommand(
            localRemote.Id,
            "bad\0path",
            "Archive",
            SievraConstants.SyncDirections.UploadCopy,
            SievraConstants.ConflictPolicies.None,
            SievraConstants.ResyncModes.Newer,
            15,
            false));
        Assert.True(badPath.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, badPath.Error!.Code);
    }

    [Fact]
    public async Task TC02_UpdateSyncPair_SwitchingAwayFromBisync_ClearsRequiresResyncAndResyncRequiredStatus()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-dir", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var folder = _workspace.CreateSubFolder("SwitchDirProject");
        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "SwitchDirProject",
            LocalPath = folder,
            RemoteSubPath = "Backup/SwitchDirProject",
            Direction = SievraConstants.SyncDirections.Bisync,
            RequiresResync = true,
            LastStatus = SievraConstants.SyncPairStatuses.ResyncRequired
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var handler = new UpdateSyncPairHandler(
            _workspace.DbContextFactory,
            _compiler,
            new FakeFileWatcherCoordinator(),
            _notifier);

        var updated = await handler.HandleAsync(new UpdateSyncPairCommand(
            pair.Id,
            SievraConstants.ConflictPolicies.None,
            SievraConstants.SyncDirections.UploadCopy,
            15,
            SievraConstants.ResyncModes.Newer));

        Assert.True(updated.IsSuccess);
        Assert.False(updated.Value!.RequiresResync);
        Assert.Equal(SievraConstants.SyncPairStatuses.Pending, updated.Value.LastStatus);
    }

    [Fact]
    public async Task TC03_SyncQueueWorker_StopAsync_DrainsQueuedItemsAndClearsQueueCount()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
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

        var queuedId = Guid.NewGuid();
        await worker.EnqueueAsync(queuedId, forceResync: false);
        Assert.Equal(1, worker.QueueCount);
        Assert.True(worker.IsPairQueuedOrRunning(queuedId));

        await worker.StopAsync();
        Assert.Equal(0, worker.QueueCount);
        Assert.False(worker.IsPairQueuedOrRunning(queuedId));
    }

    [Fact]
    public async Task TC04_SyncQueueWorker_CancelledDuringStartAsyncSyncJob_FinalizesLogAndResetsSyncingStatus()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-startcancel", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var folder = _workspace.CreateSubFolder("StartCancelProject");
        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "StartCancelProject",
            LocalPath = folder,
            RemoteSubPath = "Backup/StartCancelProject",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            IsEnabled = true,
            IsPaused = false
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var startEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rcClient = new FakeRcloneRcClient
        {
            StartAsyncSyncJobHandler = async (_, _, ct) =>
            {
                startEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Result<long>.Success(1);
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

        await worker.StartAsync();
        await worker.EnqueueAsync(pair.Id, forceResync: false);
        await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync();

        await using var verifyDb = await _workspace.DbContextFactory.CreateDbContextAsync();
        var persistedPair = await verifyDb.SyncPairs.AsNoTracking().FirstAsync(p => p.Id == pair.Id);
        var persistedLog = await verifyDb.SyncLogs.AsNoTracking().SingleAsync(l => l.SyncPairId == pair.Id);

        Assert.Equal(SievraConstants.SyncPairStatuses.Pending, persistedPair.LastStatus);
        Assert.NotNull(persistedLog.FinishedUtc);
        Assert.Equal(SievraConstants.SyncLogStatuses.Cancelled, persistedLog.Status);
    }

    [Fact]
    public async Task TC05_AddLocalRemoteHandler_PathValidator_AndDirtyTracker_HandleInvalidPathAndBareDrive()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var handler = new AddLocalRemoteHandler(_workspace.DbContextFactory, _logBuffer, _notifier, _clock);
        var invalid = await handler.HandleAsync(new AddLocalRemoteCommand("Bad USB", "bad\0path"));
        Assert.True(invalid.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, invalid.Error!.Code);

        var pairId = Guid.NewGuid();
        _dirtyTracker.MarkDirty(pairId, "bad\0path");
        Assert.True(_dirtyTracker.IsDirty(pairId, "bad\0path"));

        if (OperatingSystem.IsWindows())
        {
            Assert.True(PathOverlapValidator.TryNormalizePath("c:", out var normalizedDrive));
            Assert.Equal(@"C:\", normalizedDrive, ignoreCase: true);
        }
    }

    [Fact]
    public async Task TC06_AddSmbRemoteHandler_RejectsOutOfRangePort()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var rcClient = new FakeRcloneRcClient();
        var handler = new AddSmbRemoteHandler(_workspace.DbContextFactory, rcClient, _logBuffer, _notifier, _clock);

        var highPort = await handler.HandleAsync(new AddSmbRemoteCommand("NAS", "192.168.1.50", "Backups", 70000, "user", "pass", null));
        Assert.True(highPort.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, highPort.Error!.Code);

        var negPort = await handler.HandleAsync(new AddSmbRemoteCommand("NAS", "192.168.1.50", "Backups", -1, "user", "pass", null));
        Assert.True(negPort.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, negPort.Error!.Code);

        Assert.Empty(rcClient.CreatedConfigs);
    }

    [Fact]
    public async Task TC07_DiskExplorerService_ConflictDetection_MatchesRclonePatternWithoutFalsePositives()
    {
        var folder = _workspace.CreateSubFolder("ConflictBadgeTest");
        await File.WriteAllTextAsync(Path.Combine(folder, "README.conflict1.md"), "real");
        await File.WriteAllTextAsync(Path.Combine(folder, "notes.txt.conflict2"), "real");
        await File.WriteAllTextAsync(Path.Combine(folder, "merge.conflict-resolver.cs"), "normal");
        await File.WriteAllTextAsync(Path.Combine(folder, "git.conflicts.md"), "normal");
        foreach (var file in Directory.GetFiles(folder))
        {
            File.SetLastWriteTimeUtc(file, _clock.UtcNow.AddMinutes(-5));
        }

        var ctx = new ActivePairExplorerContext(
            Guid.NewGuid(),
            folder,
            "gdrive:Test",
            false,
            _clock.UtcNow,
            (_, _) => new PathTestResultDto("", false, null, null),
            _ => false);

        var result = new DiskExplorerService().ReadDirectory(folder, ctx);
        Assert.True(result.IsSuccess);
        Assert.Equal(SievraConstants.FileItemStatuses.Conflict, result.Value!.Entries.Single(e => e.Name == "README.conflict1.md").Status);
        Assert.Equal(SievraConstants.FileItemStatuses.Conflict, result.Value.Entries.Single(e => e.Name == "notes.txt.conflict2").Status);
        Assert.Equal(SievraConstants.FileItemStatuses.Synced, result.Value.Entries.Single(e => e.Name == "merge.conflict-resolver.cs").Status);
        Assert.Equal(SievraConstants.FileItemStatuses.Synced, result.Value.Entries.Single(e => e.Name == "git.conflicts.md").Status);
    }

    [Fact]
    public async Task TC08_GetDirectoryContentsHandler_RejectsMalformedPathCleanly()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var handler = new GetDirectoryContentsHandler(
            _workspace.DbContextFactory,
            new DiskExplorerService(),
            _compiler,
            _dirtyTracker);

        var res = await handler.HandleAsync(new GetDirectoryContentsQuery("bad\0path"));
        Assert.True(res.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, res.Error!.Code);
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
