using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sievra.Contracts;
using Sievra.Contracts.DiskExplorer;
using Sievra.Contracts.IgnoreRules;
using Sievra.Contracts.Remotes;
using Sievra.Contracts.SyncExecution;
using Sievra.Contracts.SyncPairs;
using Sievra.Features.Remotes;
using Sievra.Features.SyncExecution;
using Sievra.Features.SyncPairs;
using Sievra.Infrastructure.Disk;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Tests;

public sealed class P5SecurityAndConsistencyTests : IDisposable
{
    private readonly TempTestWorkspace _workspace = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 12, 23, 30, 0, DateTimeKind.Utc));
    private readonly DaemonLogBuffer _logBuffer;
    private readonly DaemonStateNotifier _notifier = new();
    private readonly DirtyPathTracker _dirtyTracker = new();
    private readonly GitignoreToRcloneCompiler _compiler;

    public P5SecurityAndConsistencyTests()
    {
        _logBuffer = new DaemonLogBuffer(_clock);
        _compiler = new GitignoreToRcloneCompiler(_workspace.AppPaths);
    }

    [Theory]
    [InlineData(@"C:\Target", true)]
    [InlineData("D:sub", true)]
    [InlineData(@"\\server\share\sub", true)]
    [InlineData("//server/share", true)]
    [InlineData("sub/C:\\evil", true)]
    [InlineData("bad\0sub", true)]
    [InlineData("Backup/2026/Project", false)]
    [InlineData("/Backup/2026", false)]
    [InlineData("", false)]
    public void TC01_PathOverlapValidator_AndResolveSafeLocalPath_BlockRootedDriveAndUncEscapes(
        string remoteSubPath,
        bool shouldReject)
    {
        Assert.Equal(shouldReject, PathOverlapValidator.HasTraversalSegments(remoteSubPath));

        var usbRoot = _workspace.CreateSubFolder("SafeUsbRoot");
        var resolved = BrowseRemoteFoldersHandler.ResolveSafeLocalPath(usbRoot, remoteSubPath);
        if (shouldReject)
        {
            Assert.Null(resolved);
        }
        else
        {
            Assert.NotNull(resolved);
        }
    }

    [Fact]
    public async Task TC02_CreateSyncPairHandler_BlocksCrossPairLocalDestinationOverlap_AllowsDisjointUsbSubfolders()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var workDir = _workspace.CreateSubFolder("Work");
        var workNestedBackup = _workspace.CreateSubFolder("Work", "Backup");
        var photoDir = _workspace.CreateSubFolder("Photos");
        var docsDir = _workspace.CreateSubFolder("Docs");
        var usbRoot = _workspace.CreateSubFolder("UsbDrive");

        var gdrive = await SeedRemoteAsync("gdrive-cross", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var workBackupRemote = await SeedRemoteAsync("usb-in-work", SievraConstants.ProviderTypes.Local, workNestedBackup);
        var usbRemote = await SeedRemoteAsync("usb-clean", SievraConstants.ProviderTypes.Local, usbRoot);

        var handler = new CreateSyncPairHandler(
            _workspace.DbContextFactory,
            _compiler,
            new FakeFileWatcherCoordinator(),
            new FakeSyncOrchestrator(),
            _logBuffer,
            _notifier,
            _clock);

        // Pair A: D:\Work -> GDrive
        var pairA = await handler.HandleAsync(new CreateSyncPairCommand(
            gdrive.Id, workDir, "Work", SievraConstants.SyncDirections.UploadCopy,
            SievraConstants.ConflictPolicies.None, SievraConstants.ResyncModes.Newer, 15, false));
        Assert.True(pairA.IsSuccess);

        // Pair B: D:\Photos -> Local/USB D:\Work\Backup (overlaps Pair A's LocalPath!) MUST be blocked
        var destOverlapsExistingLocal = await handler.HandleAsync(new CreateSyncPairCommand(
            workBackupRemote.Id, photoDir, string.Empty, SievraConstants.SyncDirections.UploadCopy,
            SievraConstants.ConflictPolicies.None, SievraConstants.ResyncModes.Newer, 15, false));
        Assert.True(destOverlapsExistingLocal.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ConflictOverlap, destOverlapsExistingLocal.Error!.Code);

        // Pair C: D:\Photos -> UsbDrive\Photos (clean) MUST succeed
        var pairC = await handler.HandleAsync(new CreateSyncPairCommand(
            usbRemote.Id, photoDir, "Photos", SievraConstants.SyncDirections.UploadCopy,
            SievraConstants.ConflictPolicies.None, SievraConstants.ResyncModes.Newer, 15, false));
        Assert.True(pairC.IsSuccess);

        // Pair D: D:\Docs -> UsbDrive\Docs (disjoint subfolder on same USB drive) MUST succeed
        var pairD = await handler.HandleAsync(new CreateSyncPairCommand(
            usbRemote.Id, docsDir, "Docs", SievraConstants.SyncDirections.UploadCopy,
            SievraConstants.ConflictPolicies.None, SievraConstants.ResyncModes.Newer, 15, false));
        Assert.True(pairD.IsSuccess);

        // Pair E: LocalPath is UsbDrive\Photos (overlaps Pair C's Local/USB destination!) MUST be blocked
        var existingUsbPhotosDest = _workspace.CreateSubFolder("UsbDrive", "Photos");
        var localOverlapsExistingDest = await handler.HandleAsync(new CreateSyncPairCommand(
            gdrive.Id, existingUsbPhotosDest, "Duplicate", SievraConstants.SyncDirections.UploadCopy,
            SievraConstants.ConflictPolicies.None, SievraConstants.ResyncModes.Newer, 15, false));
        Assert.True(localOverlapsExistingDest.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ConflictOverlap, localOverlapsExistingDest.Error!.Code);

        // Pair F: Rooted RemoteSubPath ("C:\Target") MUST be blocked
        var rootedSubPath = await handler.HandleAsync(new CreateSyncPairCommand(
            usbRemote.Id, _workspace.CreateSubFolder("Notes"), @"C:\Target", SievraConstants.SyncDirections.UploadCopy,
            SievraConstants.ConflictPolicies.None, SievraConstants.ResyncModes.Newer, 15, false));
        Assert.True(rootedSubPath.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, rootedSubPath.Error!.Code);
    }

    [Fact]
    public async Task TC03_SyncQueueWorker_PreservesRequiresResync_WhenDirectionSwitchedToBisyncMidSync()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-dir-race", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var folder = _workspace.CreateSubFolder("DirSwitchMidSync");

        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "DirSwitchMidSync",
            LocalPath = folder,
            RemoteSubPath = "Backup/DirSwitchMidSync",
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

        var jobInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseJob = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalized = new TaskCompletionSource<PairSyncStateChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

        var rcClient = new FakeRcloneRcClient
        {
            GetJobStatusHandler = async (jobId, ct) =>
            {
                jobInFlight.TrySetResult();
                await releaseJob.Task.WaitAsync(ct);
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

        worker.PairSyncStateChanged += args =>
        {
            if (args.SyncPairId == pair.Id)
            {
                finalized.TrySetResult(args);
            }
        };

        await worker.StartAsync();
        await worker.EnqueueAsync(pair.Id, forceResync: false);
        await jobInFlight.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // User switches direction upload-copy -> bisync while the one-way job is still running
        var updateHandler = new UpdateSyncPairHandler(
            _workspace.DbContextFactory,
            _compiler,
            new FakeFileWatcherCoordinator(),
            _notifier);

        var updateRes = await updateHandler.HandleAsync(new UpdateSyncPairCommand(
            pair.Id,
            SievraConstants.ConflictPolicies.None,
            SievraConstants.SyncDirections.Bisync,
            15,
            SievraConstants.ResyncModes.Newer));
        Assert.True(updateRes.IsSuccess);
        Assert.True(updateRes.Value!.RequiresResync);

        releaseJob.TrySetResult();
        var args = await finalized.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync();

        Assert.True(args.RequiresResync);

        await using var verifyDb = await _workspace.DbContextFactory.CreateDbContextAsync();
        var persisted = await verifyDb.SyncPairs.AsNoTracking().FirstAsync(p => p.Id == pair.Id);
        Assert.Equal(SievraConstants.SyncDirections.Bisync, persisted.Direction);
        Assert.True(persisted.RequiresResync);
        Assert.Equal(SievraConstants.SyncPairStatuses.ResyncRequired, persisted.LastStatus);
        Assert.Null(persisted.SavedFilterHash);
    }

    [Fact]
    public async Task TC04_SyncQueueWorker_StopPairJobDuringPreStart_AbortsCleanlyWithoutLeavingStuckSyncing()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-prestart", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var folder = _workspace.CreateSubFolder("PreStartStopPair");

        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "PreStartStopPair",
            LocalPath = folder,
            RemoteSubPath = "Backup/PreStartStopPair",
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
        var finalized = new TaskCompletionSource<PairSyncStateChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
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

        worker.PairSyncStateChanged += args => finalized.TrySetResult(args);

        await worker.StartAsync();
        await worker.EnqueueAsync(pair.Id, forceResync: false);
        await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopRes = await worker.StopPairJobAsync(pair.Id);
        Assert.True(stopRes.IsSuccess);
        await finalized.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync();

        await using var verifyDb = await _workspace.DbContextFactory.CreateDbContextAsync();
        var persisted = await verifyDb.SyncPairs.AsNoTracking().FirstAsync(p => p.Id == pair.Id);
        Assert.NotEqual(SievraConstants.SyncPairStatuses.Syncing, persisted.LastStatus);
    }

    [Fact]
    public async Task TC05_ToggleDaemonHandler_StopsFileWatchersOnStop_AndRefreshesWatchersOnStart()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-toggle", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var folder = _workspace.CreateSubFolder("ToggleWatcherProject");

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.Add(new SyncPair
            {
                StorageRemoteId = remote.Id,
                Name = "ToggleWatcherProject",
                LocalPath = folder,
                RemoteSubPath = "Backup/ToggleWatcherProject",
                Direction = SievraConstants.SyncDirections.UploadCopy,
                IsEnabled = true,
                IsPaused = false
            });
            await db.SaveChangesAsync();
        }

        var daemon = new FakeRcloneDaemonService(isRunning: true);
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
        var handler = new ToggleDaemonHandler(daemon, orchestrator, watcher);

        // Stop daemon -> watchers MUST be stopped so file writes while offline do not schedule debounce/enqueue
        var stopRes = await handler.HandleAsync(new ToggleDaemonCommand(Start: false));
        Assert.True(stopRes.IsSuccess);
        Assert.False(stopRes.Value!.IsRunning);

        await File.WriteAllTextAsync(Path.Combine(folder, "offline-edit.txt"), "edited offline");
        await Task.Delay(350);
        Assert.Equal(0, watcher.DebounceSecondsRemaining);
        Assert.Empty(orchestrator.Enqueued);

        // Start daemon -> watchers MUST be refreshed automatically
        var startRes = await handler.HandleAsync(new ToggleDaemonCommand(Start: true));
        Assert.True(startRes.IsSuccess);
        Assert.True(startRes.Value!.IsRunning);

        await File.WriteAllTextAsync(Path.Combine(folder, "online-edit.txt"), "edited online");
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (watcher.DebounceSecondsRemaining == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.True(watcher.DebounceSecondsRemaining > 0);
    }

    [Fact]
    public async Task TC06_SyncQueueWorker_DetectBisyncConflictFiles_RespectsIgnoreRules_AndRejectsDigitlessNames()
    {
        var folder = _workspace.CreateSubFolder("IgnoredConflictProject");
        var scratchDir = _workspace.CreateSubFolder("IgnoredConflictProject", "scratch");
        await File.WriteAllTextAsync(Path.Combine(folder, ".gitignore"), "scratch/\n*.tmp\n");
        await File.WriteAllTextAsync(Path.Combine(scratchDir, "draft.conflict1.txt"), "ignored dir conflict");
        await File.WriteAllTextAsync(Path.Combine(folder, "temp.conflict1.tmp"), "ignored file conflict");
        await File.WriteAllTextAsync(Path.Combine(folder, "schema.conflict.json"), "not a rclone conflict file");
        await File.WriteAllTextAsync(Path.Combine(folder, "README.conflict1.md"), "real conflict");

        var compiled = _compiler.Compile(
            folder,
            autoWatchIgnoreFiles: true,
            enabledIgnoreTypes: SievraConstants.SupportedIgnoreFiles,
            enabledPresets: [],
            customRules: []);

        var conflicts = SyncQueueWorker.DetectBisyncConflictFiles(
            folder,
            isPathIgnored: (relPath, isDir) => _compiler.EvaluatePath(compiled, relPath, isDir).IsIgnored);

        var only = Assert.Single(conflicts);
        Assert.Equal("README.conflict1.md", only);
    }

    [Fact]
    public void TC07_RclonePayloadBuilder_BisyncIncludesMaxLock_AndLocalPathRejectsRootedEscape()
    {
        var payload = RclonePayloadBuilder.BuildSyncPayload(new SyncPayloadOptions(
            SyncPairId: Guid.NewGuid(),
            LocalPath: @"D:\Projects\Sievra",
            RcloneRemoteName: "gdrive-1",
            ProviderType: SievraConstants.ProviderTypes.Drive,
            HostDisplay: "user@gmail.com",
            RemoteSubPath: "Backup/Sievra",
            Direction: SievraConstants.SyncDirections.Bisync,
            ConflictPolicy: SievraConstants.ConflictPolicies.None,
            InitialResyncMode: SievraConstants.ResyncModes.Newer,
            IsResync: false,
            FilterFilePath: @"C:\AppData\filters.txt",
            BisyncWorkDir: @"C:\AppData\bisync-workdir",
            CheckAccess: false));

        Assert.Equal("15m", payload.Body["maxLock"]);

        Assert.Throws<ArgumentException>(() => RclonePayloadBuilder.BuildRemoteFullPath(
            "usb-1", SievraConstants.ProviderTypes.Local, @"E:\Backups", @"C:\Target"));
        Assert.Throws<ArgumentException>(() => RclonePayloadBuilder.BuildRemoteFullPath(
            "usb-1", SievraConstants.ProviderTypes.Local, @"E:\Backups", "D:sub"));
        Assert.Throws<ArgumentException>(() => RclonePayloadBuilder.BuildRemoteFullPath(
            "usb-1", SievraConstants.ProviderTypes.Local, @"E:\Backups", "../Escape"));
    }

    [Fact]
    public async Task TC08_DiskExplorerService_UsesSharedConflictMatcher_NoFalsePositiveOnDigitlessConflictFile()
    {
        var folder = _workspace.CreateSubFolder("ExplorerConflictParity");
        await File.WriteAllTextAsync(Path.Combine(folder, "schema.conflict.json"), "json schema");
        await File.WriteAllTextAsync(Path.Combine(folder, "report.conflict2.docx"), "real conflict");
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
        Assert.Equal(SievraConstants.FileItemStatuses.Synced, result.Value!.Entries.Single(e => e.Name == "schema.conflict.json").Status);
        Assert.Equal(SievraConstants.FileItemStatuses.Conflict, result.Value.Entries.Single(e => e.Name == "report.conflict2.docx").Status);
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
