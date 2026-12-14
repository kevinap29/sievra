using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sievra.Contracts;
using Sievra.Contracts.SyncExecution;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Tests;

public sealed class V105BisyncHardeningTests : IDisposable
{
    private readonly TempTestWorkspace _workspace = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 14, 10, 15, 0, DateTimeKind.Utc));
    private readonly DaemonLogBuffer _logBuffer;
    private readonly DaemonStateNotifier _stateNotifier = new();
    private readonly DirtyPathTracker _dirtyTracker = new();
    private readonly GitignoreToRcloneCompiler _compiler;

    public V105BisyncHardeningTests()
    {
        _logBuffer = new DaemonLogBuffer(_clock);
        _compiler = new GitignoreToRcloneCompiler(_workspace.AppPaths);
    }

    [Fact]
    public async Task SyncQueueWorker_ConcurrentBisyncPairs_SerializeStrictly_WhileOneWayRunsConcurrently()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-v105", SievraConstants.ProviderTypes.Drive, "user@gmail.com");

        var bisyncA = await SeedSyncedPairAsync(remote.Id, "BisyncA", SievraConstants.SyncDirections.Bisync);
        var bisyncB = await SeedSyncedPairAsync(remote.Id, "BisyncB", SievraConstants.SyncDirections.Bisync);
        var oneWayC = await SeedSyncedPairAsync(remote.Id, "OneWayC", SievraConstants.SyncDirections.UploadCopy);

        var activeBisyncCount = 0;
        var maxConcurrentBisyncCount = 0;
        var nextJobId = 0L;
        var jobKinds = new ConcurrentDictionary<long, string>();

        var firstBisyncEnteredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstBisyncTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdBisyncEnteredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseThirdBisyncTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var bisyncACompletedPhase1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bisyncBCompletedPhase1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bisyncACompletedPhase2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oneWayCCompletedPhase2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bisyncACompletions = 0;

        var rcClient = new FakeRcloneRcClient
        {
            StartAsyncSyncJobHandler = (endpoint, _, _) =>
            {
                var jobId = Interlocked.Increment(ref nextJobId);
                jobKinds[jobId] = endpoint;

                if (endpoint == "/sync/bisync")
                {
                    var current = Interlocked.Increment(ref activeBisyncCount);
                    UpdateMax(ref maxConcurrentBisyncCount, current);
                }

                return Task.FromResult(Result<long>.Success(jobId));
            },
            GetJobStatusHandler = async (jobId, ct) =>
            {
                var endpoint = jobKinds[jobId];
                if (endpoint == "/sync/bisync")
                {
                    if (jobId == 1)
                    {
                        firstBisyncEnteredTcs.TrySetResult();
                        await releaseFirstBisyncTcs.Task.WaitAsync(ct);
                    }
                    else if (jobId == 3)
                    {
                        thirdBisyncEnteredTcs.TrySetResult();
                        await releaseThirdBisyncTcs.Task.WaitAsync(ct);
                    }

                    Interlocked.Decrement(ref activeBisyncCount);
                }

                return Result<RcloneJobStatus>.Success(new RcloneJobStatus(jobId, true, true, null, 0.1));
            }
        };

        await using var worker = new SyncQueueWorker(
            _workspace.DbContextFactory,
            _workspace.AppPaths,
            _clock,
            _compiler,
            new FakeRcloneDaemonService(isRunning: true),
            rcClient,
            _dirtyTracker,
            _logBuffer,
            _stateNotifier,
            NullLogger<SyncQueueWorker>.Instance);

        worker.PairSyncStateChanged += args =>
        {
            if (args.SyncPairId == bisyncA.Id)
            {
                if (Interlocked.Increment(ref bisyncACompletions) == 1)
                {
                    bisyncACompletedPhase1.TrySetResult();
                }
                else
                {
                    bisyncACompletedPhase2.TrySetResult();
                }
            }
            else if (args.SyncPairId == bisyncB.Id)
            {
                bisyncBCompletedPhase1.TrySetResult();
            }
            else if (args.SyncPairId == oneWayC.Id)
            {
                oneWayCCompletedPhase2.TrySetResult();
            }
        };

        await worker.StartAsync();

        // Phase 1: Two concurrent bisync pairs MUST strictly serialize (max concurrent bisync == 1).
        await worker.EnqueueAsync(bisyncA.Id, forceResync: false);
        await firstBisyncEnteredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await worker.EnqueueAsync(bisyncB.Id, forceResync: false);
        await Task.Delay(250);

        Assert.Equal(1, maxConcurrentBisyncCount);
        Assert.Equal(1, Volatile.Read(ref activeBisyncCount));
        Assert.Single(rcClient.StartedJobs);

        // BisyncB must NOT be marked Syncing or have a SyncLog while waiting in the bisync gate.
        await using (var midDb = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var waitingPair = await midDb.SyncPairs.AsNoTracking().SingleAsync(p => p.Id == bisyncB.Id);
            var waitingLogs = await midDb.SyncLogs.AsNoTracking().Where(l => l.SyncPairId == bisyncB.Id).ToListAsync();
            Assert.NotEqual(SievraConstants.SyncPairStatuses.Syncing, waitingPair.LastStatus);
            Assert.Empty(waitingLogs);
        }

        releaseFirstBisyncTcs.TrySetResult();
        await bisyncACompletedPhase1.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await bisyncBCompletedPhase1.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, maxConcurrentBisyncCount);
        Assert.Equal(2, rcClient.StartedJobs.Count);

        // Phase 2: One bisync pair + one upload-copy pair MUST execute concurrently.
        await worker.EnqueueAsync(bisyncA.Id, forceResync: false);
        await thirdBisyncEnteredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await worker.EnqueueAsync(oneWayC.Id, forceResync: false);
        await oneWayCCompletedPhase2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(bisyncACompletedPhase2.Task.IsCompleted);

        releaseThirdBisyncTcs.TrySetResult();
        await bisyncACompletedPhase2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync();

        Assert.Equal(1, maxConcurrentBisyncCount);
        Assert.Equal(4, rcClient.StartedJobs.Count);

        await using var verifyDb = await _workspace.DbContextFactory.CreateDbContextAsync();
        var pairs = await verifyDb.SyncPairs.AsNoTracking().ToDictionaryAsync(p => p.Id);
        Assert.Equal(SievraConstants.SyncPairStatuses.Synced, pairs[bisyncA.Id].LastStatus);
        Assert.Equal(SievraConstants.SyncPairStatuses.Synced, pairs[bisyncB.Id].LastStatus);
        Assert.Equal(SievraConstants.SyncPairStatuses.Synced, pairs[oneWayC.Id].LastStatus);
    }

    [Fact]
    public async Task SyncQueueWorker_BisyncPairPausedWhileWaitingInGate_SkipsExecutionWithoutStartingJob()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-gate-pause", SievraConstants.ProviderTypes.Drive, "user@gmail.com");

        var bisyncA = await SeedSyncedPairAsync(remote.Id, "BisyncRunning", SievraConstants.SyncDirections.Bisync);
        var bisyncB = await SeedSyncedPairAsync(remote.Id, "BisyncPausedWhileWaiting", SievraConstants.SyncDirections.Bisync);

        var firstEnteredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDoneTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var rcClient = new FakeRcloneRcClient
        {
            GetJobStatusHandler = async (jobId, ct) =>
            {
                if (jobId == 1)
                {
                    firstEnteredTcs.TrySetResult();
                    await releaseFirstTcs.Task.WaitAsync(ct);
                }

                return Result<RcloneJobStatus>.Success(new RcloneJobStatus(jobId, true, true, null, 0.1));
            }
        };

        await using var worker = new SyncQueueWorker(
            _workspace.DbContextFactory,
            _workspace.AppPaths,
            _clock,
            _compiler,
            new FakeRcloneDaemonService(isRunning: true),
            rcClient,
            _dirtyTracker,
            _logBuffer,
            _stateNotifier,
            NullLogger<SyncQueueWorker>.Instance);

        worker.PairSyncStateChanged += args =>
        {
            if (args.SyncPairId == bisyncA.Id)
            {
                firstDoneTcs.TrySetResult();
            }
        };

        await worker.StartAsync();
        await worker.EnqueueAsync(bisyncA.Id, forceResync: false);
        await firstEnteredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await worker.EnqueueAsync(bisyncB.Id, forceResync: false);
        await WaitUntilAsync(() => worker.IsPairQueuedOrRunning(bisyncB.Id));
        await Task.Delay(150);

        // Pause bisyncB in DB while it is blocked waiting on _bisyncExecutionLock.
        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var waiting = await db.SyncPairs.SingleAsync(p => p.Id == bisyncB.Id);
            waiting.IsPaused = true;
            waiting.LastStatus = SievraConstants.SyncPairStatuses.Paused;
            await db.SaveChangesAsync();
        }

        releaseFirstTcs.TrySetResult();
        await firstDoneTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => !worker.IsPairQueuedOrRunning(bisyncB.Id));
        await worker.StopAsync();

        // Only bisyncA should have started an rclone job; bisyncB reloaded and skipped cleanly.
        Assert.Single(rcClient.StartedJobs);
        await using var verifyDb = await _workspace.DbContextFactory.CreateDbContextAsync();
        var finalB = await verifyDb.SyncPairs.AsNoTracking().SingleAsync(p => p.Id == bisyncB.Id);
        var logsB = await verifyDb.SyncLogs.AsNoTracking().Where(l => l.SyncPairId == bisyncB.Id).ToListAsync();
        Assert.True(finalB.IsPaused);
        Assert.Equal(SievraConstants.SyncPairStatuses.Paused, finalB.LastStatus);
        Assert.Empty(logsB);
    }

    [Fact]
    public void EnrichBisyncFailure_MissingPriorListings_SurfacesRealReasonAndTriggersResyncRequired()
    {
        var attemptStarted = new DateTime(2026, 12, 14, 10, 15, 30, DateTimeKind.Local);
        var logs = new List<DaemonLogEntryDto>
        {
            // Stale error outside the -2s window MUST be ignored
            new(
                attemptStarted.AddSeconds(-30),
                SievraConstants.LogLevels.Error,
                "[rclone] 2026/12/14 10:15:00 ERROR : Safety abort: too many deletes (>0%): 1 of 2 files"),
            new(
                attemptStarted.AddSeconds(1),
                SievraConstants.LogLevels.Error,
                "[rclone] 2026/12/14 10:15:31 ERROR : Bisync critical error: cannot find prior Path1 or Path2 listings, likely due to critical error on prior run"),
            new(
                attemptStarted.AddSeconds(1),
                SievraConstants.LogLevels.Error,
                "[rclone] 2026/12/14 10:15:31 ERROR : Bisync aborted. Must run --resync to recover."),
            new(
                attemptStarted.AddSeconds(1),
                SievraConstants.LogLevels.Error,
                "[rclone] 2026/12/14 10:15:31 ERROR : rc: \"sync/bisync\": error: bisync aborted")
        };

        var (enrichedMessage, requiresResync) = SyncQueueWorker.EnrichBisyncFailure("bisync aborted", logs, attemptStarted);

        Assert.Equal(
            "Bisync critical error: cannot find prior Path1 or Path2 listings, likely due to critical error on prior run",
            enrichedMessage);
        Assert.True(requiresResync);
    }

    [Fact]
    public void EnrichBisyncFailure_SafetyAbortTooManyDeletes_SurfacesReasonWithoutTriggeringResync()
    {
        var attemptStarted = new DateTime(2026, 12, 14, 10, 20, 0, DateTimeKind.Local);
        var logs = new List<DaemonLogEntryDto>
        {
            new(
                attemptStarted.AddSeconds(1),
                SievraConstants.LogLevels.Error,
                "[rclone] 2026/12/14 10:20:01 ERROR : Safety abort: too many deletes (>50%): 15 of 20 files. Run with --force if desired."),
            new(
                attemptStarted.AddSeconds(1),
                SievraConstants.LogLevels.Error,
                "[rclone] 2026/12/14 10:20:01 ERROR : Bisync aborted. Error is retryable without --resync.")
        };

        var (fromGenericAbort, requiresResync1) = SyncQueueWorker.EnrichBisyncFailure("bisync aborted", logs, attemptStarted);
        Assert.Equal(
            "Safety abort: too many deletes (>50%): 15 of 20 files. Run with --force if desired.",
            fromGenericAbort);
        Assert.False(requiresResync1);

        var (fromTooManyDeletes, requiresResync2) = SyncQueueWorker.EnrichBisyncFailure("too many deletes", logs, attemptStarted);
        Assert.Equal(
            "Safety abort: too many deletes (>50%): 15 of 20 files. Run with --force if desired.",
            fromTooManyDeletes);
        Assert.False(requiresResync2);
    }

    [Fact]
    public async Task SyncQueueWorker_BisyncAbortedWithMissingPriorListingsLog_PromotesPairToResyncRequired()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-ims", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var pair = await SeedSyncedPairAsync(remote.Id, "IMS_Integration", SievraConstants.SyncDirections.Bisync);

        var tray = new FakeTrayNotificationService();
        var rcClient = new FakeRcloneRcClient
        {
            GetJobStatusHandler = (jobId, _) =>
            {
                _logBuffer.Add(
                    SievraConstants.LogLevels.Error,
                    "[rclone] 2026/12/14 10:15:32 ERROR : Bisync critical error: cannot find prior Path1 or Path2 listings, likely due to critical error on prior run");
                _logBuffer.Add(
                    SievraConstants.LogLevels.Error,
                    "[rclone] 2026/12/14 10:15:32 ERROR : Bisync aborted. Must run --resync to recover.");

                return Task.FromResult(Result<RcloneJobStatus>.Success(new RcloneJobStatus(
                    jobId,
                    Finished: true,
                    Success: false,
                    Error: "bisync aborted",
                    DurationSeconds: 0.3)));
            }
        };

        await using var worker = new SyncQueueWorker(
            _workspace.DbContextFactory,
            _workspace.AppPaths,
            _clock,
            _compiler,
            new FakeRcloneDaemonService(isRunning: true),
            rcClient,
            _dirtyTracker,
            _logBuffer,
            _stateNotifier,
            NullLogger<SyncQueueWorker>.Instance,
            tray);

        var stateChangedTcs = new TaskCompletionSource<PairSyncStateChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.PairSyncStateChanged += args =>
        {
            if (args.SyncPairId == pair.Id)
            {
                stateChangedTcs.TrySetResult(args);
            }
        };

        await worker.StartAsync();
        await worker.EnqueueAsync(pair.Id, forceResync: false);
        var changedArgs = await stateChangedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync();

        Assert.True(changedArgs.RequiresResync);

        await using var verifyDb = await _workspace.DbContextFactory.CreateDbContextAsync();
        var persisted = await verifyDb.SyncPairs.AsNoTracking().SingleAsync(p => p.Id == pair.Id);
        var log = await verifyDb.SyncLogs.AsNoTracking().SingleAsync(l => l.SyncPairId == pair.Id);

        Assert.Equal(SievraConstants.SyncPairStatuses.ResyncRequired, persisted.LastStatus);
        Assert.True(persisted.RequiresResync);
        Assert.NotNull(persisted.LastError);
        Assert.NotEqual("bisync aborted", persisted.LastError);
        Assert.Contains("cannot find prior Path1 or Path2 listings", persisted.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("[rclone]", persisted.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(persisted.LastError, log.Message);
        Assert.Equal(SievraConstants.SyncLogStatuses.Failed, log.Status);
        Assert.Contains(tray.Alerts, a => a.Title == "Resync Required" && !a.IsError);
    }

    [Fact]
    public async Task CleanupStaleBisyncLockFiles_RemovesLckFiles_SkipsSymlinksAndPreservesListings()
    {
        var workDir = _workspace.AppPaths.BisyncWorkDir;
        var normalLock = Path.Combine(workDir, "pair1..gdrive.lck");
        var symlinkLock = Path.Combine(workDir, "symlink-pair..gdrive.lck");
        var path1Lst = Path.Combine(workDir, "pair1..gdrive.path1.lst");
        var path2Lst = Path.Combine(workDir, "pair1..gdrive.path2.lst");

        await File.WriteAllTextAsync(normalLock, "stale-lock");
        await File.WriteAllTextAsync(symlinkLock, "fake-symlink-lock");
        await File.WriteAllTextAsync(path1Lst, "listing-1");
        await File.WriteAllTextAsync(path2Lst, "listing-2");

        var removed = SievraRuntimeBootstrapper.CleanupStaleBisyncLockFiles(
            workDir,
            NullLogger.Instance,
            _logBuffer,
            path => string.Equals(path, symlinkLock, StringComparison.OrdinalIgnoreCase)
                ? FileAttributes.Normal | FileAttributes.ReparsePoint
                : File.GetAttributes(path));

        Assert.Equal(1, removed);
        Assert.False(File.Exists(normalLock));
        Assert.True(File.Exists(symlinkLock));
        Assert.True(File.Exists(path1Lst));
        Assert.True(File.Exists(path2Lst));
        Assert.Contains(
            _logBuffer.GetLogs(SievraConstants.LogLevels.Warn),
            entry => entry.Message.Contains("Removed 1 stale bisync lock file(s)", StringComparison.Ordinal));

        // Second call when only skipped symlink remains returns 0 and emits no extra warning
        var warnCountBefore = _logBuffer.GetLogs(SievraConstants.LogLevels.Warn).Count;
        var removedSecond = SievraRuntimeBootstrapper.CleanupStaleBisyncLockFiles(
            workDir,
            NullLogger.Instance,
            _logBuffer,
            path => string.Equals(path, symlinkLock, StringComparison.OrdinalIgnoreCase)
                ? FileAttributes.Normal | FileAttributes.ReparsePoint
                : File.GetAttributes(path));

        Assert.Equal(0, removedSecond);
        Assert.Equal(warnCountBefore, _logBuffer.GetLogs(SievraConstants.LogLevels.Warn).Count);

        // Null or missing directory returns 0 safely
        Assert.Equal(0, SievraRuntimeBootstrapper.CleanupStaleBisyncLockFiles(null, NullLogger.Instance, _logBuffer));
        Assert.Equal(0, SievraRuntimeBootstrapper.CleanupStaleBisyncLockFiles(
            Path.Combine(workDir, "does-not-exist"),
            NullLogger.Instance,
            _logBuffer));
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

    private async Task<SyncPair> SeedSyncedPairAsync(Guid remoteId, string name, string direction)
    {
        var folder = _workspace.CreateSubFolder(name);
        var compiled = _compiler.Compile(
            folder,
            autoWatchIgnoreFiles: true,
            enabledIgnoreTypes: SievraConstants.SupportedIgnoreFiles,
            enabledPresets: [],
            customRules: []);

        var pair = new SyncPair
        {
            StorageRemoteId = remoteId,
            Name = name,
            LocalPath = folder,
            RemoteSubPath = $"Backup/{name}",
            Direction = direction,
            RequiresResync = false,
            SavedFilterHash = compiled.Hash,
            IsEnabled = true,
            IsPaused = false,
            LastStatus = SievraConstants.SyncPairStatuses.Synced
        };

        await using var db = await _workspace.DbContextFactory.CreateDbContextAsync();
        db.SyncPairs.Add(pair);
        await db.SaveChangesAsync();
        return pair;
    }

    private static void UpdateMax(ref int target, int candidate)
    {
        int current;
        while (candidate > (current = Volatile.Read(ref target)))
        {
            if (Interlocked.CompareExchange(ref target, candidate, current) == current)
            {
                break;
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.True(predicate(), $"Condition was not satisfied within {timeoutMs}ms.");
    }

    public void Dispose() => _workspace.Dispose();
}
