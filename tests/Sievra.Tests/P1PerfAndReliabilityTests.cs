using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sievra.Contracts;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Tests;

public sealed class P1PerfAndReliabilityTests : IDisposable
{
    private readonly TempTestWorkspace _workspace = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 12, 16, 0, 0, DateTimeKind.Utc));
    private readonly DaemonLogBuffer _logBuffer;
    private readonly DaemonStateNotifier _notifier = new();
    private readonly DirtyPathTracker _dirtyTracker = new();
    private readonly GitignoreToRcloneCompiler _compiler;

    public P1PerfAndReliabilityTests()
    {
        _logBuffer = new DaemonLogBuffer(_clock);
        _compiler = new GitignoreToRcloneCompiler(_workspace.AppPaths);
    }

    [Fact]
    public async Task TC01_GitignoreCompiler_CompileCached_ReusesSnapshot_AndDetectsDiskOrExplicitInvalidation()
    {
        var projectDir = _workspace.CreateSubFolder("CachedProject");
        var gitignorePath = Path.Combine(projectDir, ".gitignore");
        await File.WriteAllTextAsync(gitignorePath, "*.log\nbin/\n");

        var first = _compiler.CompileCached(
            projectDir,
            autoWatchIgnoreFiles: true,
            enabledIgnoreTypes: [".gitignore"],
            enabledPresets: [],
            customRules: []);

        var second = _compiler.CompileCached(
            projectDir,
            autoWatchIgnoreFiles: true,
            enabledIgnoreTypes: [".gitignore"],
            enabledPresets: [],
            customRules: []);

        // Cache hit returns identical document reference and hash
        Assert.Same(first, second);
        Assert.Equal(first.Hash, second.Hash);

        // Modifying .gitignore changes file length/timestamp -> automatic cache invalidation
        await File.WriteAllTextAsync(gitignorePath, "*.log\nbin/\n*.secret\n");
        var afterEdit = _compiler.CompileCached(
            projectDir,
            autoWatchIgnoreFiles: true,
            enabledIgnoreTypes: [".gitignore"],
            enabledPresets: [],
            customRules: []);

        Assert.NotSame(first, afterEdit);
        Assert.NotEqual(first.Hash, afterEdit.Hash);
        Assert.True(_compiler.EvaluatePath(afterEdit, "keys.secret").IsIgnored);

        // Explicit InvalidatePathCache forces fresh compilation
        _compiler.InvalidatePathCache(projectDir);
        var afterManualInvalidate = _compiler.CompileCached(
            projectDir,
            autoWatchIgnoreFiles: true,
            enabledIgnoreTypes: [".gitignore"],
            enabledPresets: [],
            customRules: []);

        Assert.NotSame(afterEdit, afterManualInvalidate);
        Assert.Equal(afterEdit.Hash, afterManualInvalidate.Hash);
    }

    [Fact]
    public void TC02_GitignoreCompiler_CompiledRegexCache_EvaluatesRepeatedAndMalformedPatternsSafely()
    {
        var compiled = _compiler.CompileFromRawSources(
            autoFiles: [(".gitignore", true, ["bin/", "*.env", "!keep.env", "[z-a]", "[unclosed"])],
            autoWatchIgnoreFiles: true,
            enabledPresets: ["node_modules/**"],
            customRules: []);

        for (var i = 0; i < 20; i++)
        {
            Assert.True(_compiler.EvaluatePath(compiled, "src/bin/app.dll").IsIgnored);
            Assert.True(_compiler.EvaluatePath(compiled, "secret.env").IsIgnored);
            Assert.False(_compiler.EvaluatePath(compiled, "keep.env").IsIgnored);
            Assert.True(_compiler.EvaluatePath(compiled, "node_modules/pkg/index.js").IsIgnored);
            Assert.False(_compiler.EvaluatePath(compiled, "src/Program.cs").IsIgnored);
        }
    }

    [Theory]
    [InlineData("target/debug/.gitignore", false)]
    [InlineData(".next/cache/.gitignore", false)]
    [InlineData("vendor/pkg/.gitignore", false)]
    [InlineData(".gradle/tmp/.gitignore", false)]
    [InlineData(".svelte-kit/output/.gitignore", false)]
    [InlineData("packages/web/.gitignore", true)]
    [InlineData("src/ui/.gitignore", true)]
    public void TC03_FileWatcherCoordinator_UsesSharedExtendedSkippedScanDirectories(
        string relativePath,
        bool expected)
    {
        Assert.Equal(expected, FileWatcherCoordinator.IsWatchedIgnoreFilePath(relativePath));
    }

    [Fact]
    public async Task TC04_SyncQueueWorker_DetectsBisyncConflictFiles_EvenWhenRcloneExitsSuccess()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-conflict", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var folder = _workspace.CreateSubFolder("ConflictProject");
        var nestedDir = _workspace.CreateSubFolder("ConflictProject", "docs");
        var skippedDir = _workspace.CreateSubFolder("ConflictProject", "node_modules", "pkg");

        await File.WriteAllTextAsync(Path.Combine(folder, "README.conflict1.md"), "local version");
        await File.WriteAllTextAsync(Path.Combine(nestedDir, "notes.conflict2.txt"), "remote version");
        await File.WriteAllTextAsync(Path.Combine(folder, "Makefile.conflict1"), "conflict no ext");
        await File.WriteAllTextAsync(Path.Combine(folder, "app.conflicts.cs"), "normal file");
        await File.WriteAllTextAsync(Path.Combine(skippedDir, "ignored.conflict1.js"), "inside skipped dir");

        var detected = SyncQueueWorker.DetectBisyncConflictFiles(folder);
        Assert.Equal(3, detected.Count);
        Assert.Contains("README.conflict1.md", detected);
        Assert.Contains("docs/notes.conflict2.txt", detected);
        Assert.Contains("Makefile.conflict1", detected);
        Assert.DoesNotContain(detected, f => f.Contains("app.conflicts.cs", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(detected, f => f.Contains("node_modules", StringComparison.OrdinalIgnoreCase));

        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "ConflictProject",
            LocalPath = folder,
            RemoteSubPath = "Backup/ConflictProject",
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

        // Fake rclone returns Success = true despite leaving .conflict* files on disk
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
        await worker.EnqueueAsync(pair.Id, forceResync: true);
        await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync();

        await using var verifyDb = await _workspace.DbContextFactory.CreateDbContextAsync();
        var persisted = await verifyDb.SyncPairs.AsNoTracking().FirstAsync(p => p.Id == pair.Id);
        var log = await verifyDb.SyncLogs.AsNoTracking().FirstAsync(l => l.SyncPairId == pair.Id);

        Assert.Equal(SievraConstants.SyncPairStatuses.Conflict, persisted.LastStatus);
        Assert.Contains("README.conflict1.md", persisted.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.False(persisted.RequiresResync);
        Assert.Equal(SievraConstants.SyncLogStatuses.Conflict, log.Status);
    }

    [Fact]
    public async Task TC05_SyncQueueWorker_RunsDifferentPairsConcurrently_WithoutHeadOfLineBlocking()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var gdrive = await SeedRemoteAsync("gdrive-slow", SievraConstants.ProviderTypes.Drive, "user@gmail.com");
        var usbRoot = _workspace.CreateSubFolder("UsbFastRoot");
        var usb = await SeedRemoteAsync("usb-fast", SievraConstants.ProviderTypes.Local, usbRoot);

        var slowPair = new SyncPair
        {
            StorageRemoteId = gdrive.Id,
            Name = "SlowGDrive",
            LocalPath = _workspace.CreateSubFolder("SlowLocal"),
            RemoteSubPath = "Backup/Slow",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            IsEnabled = true,
            IsPaused = false
        };

        var fastPair = new SyncPair
        {
            StorageRemoteId = usb.Id,
            Name = "FastUsb",
            LocalPath = _workspace.CreateSubFolder("FastLocal"),
            RemoteSubPath = "FastBackup",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            IsEnabled = true,
            IsPaused = false
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.AddRange(slowPair, fastPair);
            await db.SaveChangesAsync();
        }

        var slowPollEnteredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlowTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastCompletedTcs = new TaskCompletionSource<PairSyncStateChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowCompletedTcs = new TaskCompletionSource<PairSyncStateChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

        var rcClient = new FakeRcloneRcClient
        {
            GetJobStatusHandler = async (jobId, ct) =>
            {
                if (jobId == 1)
                {
                    slowPollEnteredTcs.TrySetResult();
                    await releaseSlowTcs.Task.WaitAsync(ct);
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
            if (args.SyncPairId == fastPair.Id)
            {
                fastCompletedTcs.TrySetResult(args);
            }
            else if (args.SyncPairId == slowPair.Id)
            {
                slowCompletedTcs.TrySetResult(args);
            }
        };

        await worker.StartAsync();
        await worker.EnqueueAsync(slowPair.Id, forceResync: false);
        await slowPollEnteredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Enqueue fast pair while slow pair is still blocked in polling
        await worker.EnqueueAsync(fastPair.Id, forceResync: false);

        // Fast pair MUST complete while slow pair is still running (no head-of-line blocking)
        await fastCompletedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(slowCompletedTcs.Task.IsCompleted);

        releaseSlowTcs.TrySetResult();
        await slowCompletedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync();

        await using var verifyDb = await _workspace.DbContextFactory.CreateDbContextAsync();
        var persistedFast = await verifyDb.SyncPairs.AsNoTracking().FirstAsync(p => p.Id == fastPair.Id);
        var persistedSlow = await verifyDb.SyncPairs.AsNoTracking().FirstAsync(p => p.Id == slowPair.Id);
        Assert.Equal(SievraConstants.SyncPairStatuses.Synced, persistedFast.LastStatus);
        Assert.Equal(SievraConstants.SyncPairStatuses.Synced, persistedSlow.LastStatus);
    }

    [Fact]
    public async Task TC06_SyncQueueWorker_SamePairDoesNotOverlap_AndCoalescesFollowUpTrigger()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-serial", SievraConstants.ProviderTypes.Drive, "user@gmail.com");

        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "SerialPair",
            LocalPath = _workspace.CreateSubFolder("SerialLocal"),
            RemoteSubPath = "Backup/Serial",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            IsEnabled = true,
            IsPaused = false
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var firstJobEnteredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstJobTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondJobCompletedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completedCount = 0;

        var rcClient = new FakeRcloneRcClient
        {
            GetJobStatusHandler = async (jobId, ct) =>
            {
                if (jobId == 1)
                {
                    firstJobEnteredTcs.TrySetResult();
                    await releaseFirstJobTcs.Task.WaitAsync(ct);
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
            if (args.SyncPairId == pair.Id && Interlocked.Increment(ref completedCount) == 2)
            {
                secondJobCompletedTcs.TrySetResult();
            }
        };

        await worker.StartAsync();
        await worker.EnqueueAsync(pair.Id, forceResync: false);
        await firstJobEnteredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Trigger the SAME pair twice while Job #1 is still running -> must NOT overlap, coalesces into 1 follow-up run
        await worker.EnqueueAsync(pair.Id, forceResync: false);
        await worker.EnqueueAsync(pair.Id, forceResync: false);
        await Task.Delay(200);

        Assert.Single(rcClient.StartedJobs);

        releaseFirstJobTcs.TrySetResult();
        await secondJobCompletedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync();

        Assert.Equal(2, rcClient.StartedJobs.Count);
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
