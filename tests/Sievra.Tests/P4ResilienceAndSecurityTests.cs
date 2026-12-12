using System.Net;
using System.Text.Json;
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

public sealed class P4ResilienceAndSecurityTests : IDisposable
{
    private readonly TempTestWorkspace _workspace = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 12, 20, 0, 0, DateTimeKind.Utc));
    private readonly DaemonLogBuffer _logBuffer;
    private readonly DaemonStateNotifier _notifier = new();
    private readonly DirtyPathTracker _dirtyTracker = new();
    private readonly GitignoreToRcloneCompiler _compiler;

    public P4ResilienceAndSecurityTests()
    {
        _logBuffer = new DaemonLogBuffer(_clock);
        _compiler = new GitignoreToRcloneCompiler(_workspace.AppPaths);
    }

    [Fact]
    public async Task TC01_BrowseRemoteFoldersHandler_BlocksSubPathTraversal_EvenWhenDaemonIsRunning()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var usbRoot = _workspace.CreateSubFolder("UsbBrowseRoot");
        var remote = await SeedRemoteAsync("usb-browse", SievraConstants.ProviderTypes.Local, usbRoot);

        var daemon = new FakeRcloneDaemonService(isRunning: true);
        var rcClient = new FakeRcloneRcClient();
        var handler = new BrowseRemoteFoldersHandler(_workspace.DbContextFactory, daemon, rcClient);

        var browseTraversal = await handler.HandleAsync(new BrowseRemoteFoldersQuery(remote.Id, "../../Outside"));
        Assert.True(browseTraversal.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, browseTraversal.Error!.Code);

        var createTraversal = await handler.HandleAsync(new CreateRemoteFolderCommand(remote.Id, "../Outside", "NewFolder"));
        Assert.True(createTraversal.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, createTraversal.Error!.Code);

        var browseDot = await handler.HandleAsync(new BrowseRemoteFoldersQuery(remote.Id, "Safe/./Sub"));
        Assert.True(browseDot.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, browseDot.Error!.Code);

        var safeBrowse = await handler.HandleAsync(new BrowseRemoteFoldersQuery(remote.Id, "Safe/Sub"));
        Assert.True(safeBrowse.IsSuccess);
    }

    [Fact]
    public async Task TC02_TestRemoteConnectionHandler_DetectsDisconnectedLocalUsb_EvenWhenDaemonIsRunning()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var missingPath = Path.Combine(_workspace.RootDir, "UnpluggedUsbDrive");
        var existingPath = _workspace.CreateSubFolder("ConnectedUsbDrive");

        var missingRemote = await SeedRemoteAsync("usb-unplugged", SievraConstants.ProviderTypes.Local, missingPath);
        var presentRemote = await SeedRemoteAsync("usb-connected", SievraConstants.ProviderTypes.Local, existingPath);

        // Even when rclone rcd is running (where /operations/fsinfo would falsely succeed for local backend),
        // TestRemoteConnectionHandler MUST verify OS Directory.Exists.
        var daemon = new FakeRcloneDaemonService(isRunning: true);
        var rcClient = new FakeRcloneRcClient();
        var handler = new TestRemoteConnectionHandler(
            _workspace.DbContextFactory, daemon, rcClient, _logBuffer, _notifier, _clock);

        var unpluggedRes = await handler.HandleAsync(new TestRemoteConnectionCommand(missingRemote.Id));
        Assert.True(unpluggedRes.IsFailure);

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var persisted = await db.StorageRemotes.AsNoTracking().FirstAsync(r => r.Id == missingRemote.Id);
            Assert.Equal(SievraConstants.RemoteStatuses.Disconnected, persisted.Status);
            Assert.NotNull(persisted.LastError);
        }

        var connectedRes = await handler.HandleAsync(new TestRemoteConnectionCommand(presentRemote.Id));
        Assert.True(connectedRes.IsSuccess);
        Assert.Equal(SievraConstants.RemoteStatuses.Connected, connectedRes.Value!.Status);
    }

    [Fact]
    public async Task TC03_TriggerSyncHandler_RejectsDisabledPair_AndSyncAllSkipsAlreadyQueuedOrRunningPairs()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-trig", SievraConstants.ProviderTypes.Drive, "user@gmail.com");

        var disabledPair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "DisabledPair",
            LocalPath = _workspace.CreateSubFolder("DisabledPair"),
            RemoteSubPath = "Backup/DisabledPair",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            IsEnabled = false,
            IsPaused = false
        };

        var runningPair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "RunningPair",
            LocalPath = _workspace.CreateSubFolder("RunningPair"),
            RemoteSubPath = "Backup/RunningPair",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            IsEnabled = true,
            IsPaused = false
        };

        var idlePair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "IdlePair",
            LocalPath = _workspace.CreateSubFolder("IdlePair"),
            RemoteSubPath = "Backup/IdlePair",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            IsEnabled = true,
            IsPaused = false
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.AddRange(disabledPair, runningPair, idlePair);
            await db.SaveChangesAsync();
        }

        var daemon = new FakeRcloneDaemonService(isRunning: true);
        var orchestrator = new FakeSyncOrchestrator();
        orchestrator.QueuedOrRunningPairs.Add(runningPair.Id);

        var handler = new TriggerSyncHandler(_workspace.DbContextFactory, daemon, orchestrator, _logBuffer);

        var disabledRes = await handler.HandleAsync(new TriggerSyncCommand(disabledPair.Id, ForceResync: false));
        Assert.True(disabledRes.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, disabledRes.Error!.Code);
        Assert.Empty(orchestrator.Enqueued);

        var syncAllRes = await handler.HandleAsync(new TriggerSyncAllCommand());
        Assert.True(syncAllRes.IsSuccess);
        Assert.Equal(1, syncAllRes.Value);
        var onlyQueued = Assert.Single(orchestrator.Enqueued);
        Assert.Equal(idlePair.Id, onlyQueued.PairId);
    }

    [Fact]
    public async Task TC04_SyncQueueWorker_PreservesResyncRequiredStatus_WhenBisyncResyncIsCancelled()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-cancel-resync", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var folder = _workspace.CreateSubFolder("CancelResyncPair");

        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "CancelResyncPair",
            LocalPath = folder,
            RemoteSubPath = "Backup/CancelResyncPair",
            Direction = SievraConstants.SyncDirections.Bisync,
            RequiresResync = true,
            LastStatus = SievraConstants.SyncPairStatuses.ResyncRequired,
            IsEnabled = true,
            IsPaused = false
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var jobStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalized = new TaskCompletionSource<PairSyncStateChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

        var rcClient = new FakeRcloneRcClient
        {
            GetJobStatusHandler = async (jobId, ct) =>
            {
                jobStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Result<RcloneJobStatus>.Success(new RcloneJobStatus(jobId, true, true, null, 1));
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
        await worker.EnqueueAsync(pair.Id, forceResync: true);
        await jobStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await worker.StopPairJobAsync(pair.Id);
        var args = await finalized.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync();

        Assert.True(args.RequiresResync);

        await using var verifyDb = await _workspace.DbContextFactory.CreateDbContextAsync();
        var persisted = await verifyDb.SyncPairs.AsNoTracking().FirstAsync(p => p.Id == pair.Id);
        Assert.True(persisted.RequiresResync);
        Assert.Equal(SievraConstants.SyncPairStatuses.ResyncRequired, persisted.LastStatus);
    }

    [Fact]
    public async Task TC05_SyncQueueWorker_CapturesFinalStatsOnCompletion_AndDeletesRcloneStatsGroup()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-stats", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var folder = _workspace.CreateSubFolder("FinalStatsPair");

        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "FinalStatsPair",
            LocalPath = folder,
            RemoteSubPath = "Backup/FinalStatsPair",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            IsEnabled = true,
            IsPaused = false
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var statsCalls = 0;
        var rcClient = new FakeRcloneRcClient
        {
            GetCoreStatsHandler = (group, _) =>
            {
                var callNum = Interlocked.Increment(ref statsCalls);
                // First poll returns partial progress; second (final snapshot after Finished==true) returns final totals
                var stats = callNum == 1
                    ? new RcloneCoreStats(512, 4096, 1024, 1, 3, 0, "file1.txt")
                    : new RcloneCoreStats(4096, 4096, 0, 3, 3, 0, null);
                return Task.FromResult(Result<RcloneCoreStats>.Success(stats));
            }
        };

        var finalized = new TaskCompletionSource<PairSyncStateChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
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
        await finalized.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync();

        var deletedGroup = Assert.Single(rcClient.DeletedStatsGroups);
        Assert.StartsWith($"job/{pair.Id:D}/", deletedGroup, StringComparison.Ordinal);

        await using var verifyDb = await _workspace.DbContextFactory.CreateDbContextAsync();
        var log = await verifyDb.SyncLogs.AsNoTracking().SingleAsync(l => l.SyncPairId == pair.Id);
        Assert.Equal(3, log.FilesTransferred);
        Assert.Equal(4096, log.BytesTransferred);
        Assert.Equal(SievraConstants.SyncLogStatuses.Success, log.Status);
    }

    [Fact]
    public async Task TC06_SyncQueueWorker_StopPairJobDuringStartRace_CancelsAndStopsRemoteJob()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-start-race", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var folder = _workspace.CreateSubFolder("StartRacePair");

        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "StartRacePair",
            LocalPath = folder,
            RemoteSubPath = "Backup/StartRacePair",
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
        var releaseStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalized = new TaskCompletionSource<PairSyncStateChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

        var rcClient = new FakeRcloneRcClient
        {
            StartAsyncSyncJobHandler = async (_, _, ct) =>
            {
                startEntered.TrySetResult();
                await releaseStart.Task;
                // Simulate rclone HTTP response arriving right after local cancellation token fired
                Assert.True(ct.IsCancellationRequested);
                return Result<long>.Success(99);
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

        await worker.StopPairJobAsync(pair.Id);
        releaseStart.TrySetResult();

        await finalized.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync();

        Assert.Contains(99L, rcClient.StoppedJobIds);

        await using var verifyDb = await _workspace.DbContextFactory.CreateDbContextAsync();
        var log = await verifyDb.SyncLogs.AsNoTracking().SingleAsync(l => l.SyncPairId == pair.Id);
        Assert.Equal(SievraConstants.SyncLogStatuses.Cancelled, log.Status);
    }

    [Fact]
    public void TC07_RcloneDaemonService_WatchdogRestartPolicy_RequiresTwoPingFailuresWhenProcessAlive_ImmediateWhenExited()
    {
        // Process still alive: 0 or 1 transient ping failure MUST NOT kill rclone mid-sync
        Assert.False(RcloneDaemonService.ShouldTriggerWatchdogRestart(processRunning: true, consecutivePingFailures: 0));
        Assert.False(RcloneDaemonService.ShouldTriggerWatchdogRestart(processRunning: true, consecutivePingFailures: 1));
        Assert.True(RcloneDaemonService.ShouldTriggerWatchdogRestart(processRunning: true, consecutivePingFailures: RcloneDaemonService.MaxConsecutiveHealthCheckFailures));

        // Process actually exited: MUST trigger recovery immediately regardless of ping failure count
        Assert.True(RcloneDaemonService.ShouldTriggerWatchdogRestart(processRunning: false, consecutivePingFailures: 0));
    }

    [Fact]
    public async Task TC08_RcloneRcClient_DeleteStatsGroupAsync_PostsGroupPayloadWithExactJsonContentType()
    {
        string? capturedPath = null;
        string? capturedGroup = null;
        string? capturedContentType = null;

        using var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedPath = req.RequestUri?.AbsolutePath;
            capturedContentType = req.Content?.Headers.ContentType?.ToString();
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            capturedGroup = doc.RootElement.GetProperty("group").GetString();

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = RcloneRcClient.CreateJsonContent("{}")
            };
        });

        using var httpClient = new HttpClient(handler);
        var rcClient = new RcloneRcClient(httpClient, new FakeRcloneDaemonService(isRunning: true));

        var res = await rcClient.DeleteStatsGroupAsync("job/test-pair/run123");
        Assert.True(res.IsSuccess);
        Assert.Equal("/core/stats-delete", capturedPath);
        Assert.Equal("application/json", capturedContentType);
        Assert.Equal("job/test-pair/run123", capturedGroup);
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

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> sendAsync) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => sendAsync(request, cancellationToken);
    }
}
