using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Sievra.Contracts;
using Sievra.Contracts.Conflicts;
using Sievra.Contracts.Platform;
using Sievra.Contracts.Settings;
using Sievra.Contracts.SyncExecution;
using Sievra.Contracts.SyncPairs;
using Sievra.Features.Conflicts;
using Sievra.Features.DiskExplorer;
using Sievra.Features.Settings;
using Sievra.Features.SyncExecution;
using Sievra.Features.SyncPairs;
using Sievra.Infrastructure;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Security;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Tests;

public sealed class V104DailyDriverAndSafetyTests : IDisposable
{
    private readonly TempTestWorkspace _workspace = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 13, 14, 30, 0, DateTimeKind.Utc));
    private readonly DaemonLogBuffer _logBuffer;
    private readonly DaemonStateNotifier _stateNotifier = new();
    private readonly GitignoreToRcloneCompiler _compiler;

    public V104DailyDriverAndSafetyTests()
    {
        _logBuffer = new DaemonLogBuffer(_clock);
        _compiler = new GitignoreToRcloneCompiler(_workspace.AppPaths);
    }

    // -------------------------------------------------------------------------
    // 1. AppPreferences (GetAppPreferencesHandler & UpdateAppPreferencesHandler)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task TC02_AppPreferences_DefaultsAndUpdate_PersistSyncStartupAndApplyRuntime()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();

        var startup = new FakeStartupRegistrationService(isSupported: true, initiallyEnabled: false);
        var runtimeSync = new FakeAppPreferencesRuntimeSync();

        var getHandler = new GetAppPreferencesHandler(_workspace.DbContextFactory, startup);
        var initial = await getHandler.HandleAsync(new GetAppPreferencesQuery());

        Assert.True(initial.IsSuccess);
        Assert.True(initial.Value!.MinimizeToTray);
        Assert.False(initial.Value.StartWithWindows);
        Assert.True(initial.Value.StartMaximized);
        Assert.True(initial.Value.IsStartupRegistrationSupported);

        var updateHandler = new UpdateAppPreferencesHandler(
            _workspace.DbContextFactory,
            _clock,
            startup,
            runtimeSync,
            _logBuffer,
            _stateNotifier);

        var updated = await updateHandler.HandleAsync(new UpdateAppPreferencesCommand(
            MinimizeToTray: false,
            StartWithWindows: true,
            StartMaximized: false));

        Assert.True(updated.IsSuccess);
        Assert.False(updated.Value!.MinimizeToTray);
        Assert.True(updated.Value.StartWithWindows);
        Assert.False(updated.Value.StartMaximized);
        Assert.True(startup.EnabledState);
        Assert.Single(startup.SetEnabledCalls, true);
        Assert.Equal(updated.Value, runtimeSync.LastApplied);

        // Verify persisted in SQLite AppSettings table
        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var rows = await db.AppSettings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value);
            Assert.Equal("false", rows[SievraConstants.AppSettingKeys.MinimizeToTray]);
            Assert.Equal("true", rows[SievraConstants.AppSettingKeys.StartWithWindows]);
            Assert.Equal("false", rows[SievraConstants.AppSettingKeys.StartMaximized]);
        }

        // Verify Get reconciles with external OS registry drift (e.g. user disabled in Task Manager)
        startup.EnabledState = false;
        var reconciled = await getHandler.HandleAsync(new GetAppPreferencesQuery());
        Assert.True(reconciled.IsSuccess);
        Assert.False(reconciled.Value!.MinimizeToTray);
        Assert.False(reconciled.Value.StartWithWindows);
        Assert.False(reconciled.Value.StartMaximized);
    }

    [Fact]
    public async Task TC02_UpdateAppPreferences_StartupRegistrationFailure_PreventsDatabaseDrift()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();

        var startup = new FakeStartupRegistrationService(isSupported: true, initiallyEnabled: false)
        {
            NextSetResult = Result.Failure(SievraConstants.ErrorCodes.AccessDenied, "Registry write blocked.")
        };
        var runtimeSync = new FakeAppPreferencesRuntimeSync();

        var updateHandler = new UpdateAppPreferencesHandler(
            _workspace.DbContextFactory,
            _clock,
            startup,
            runtimeSync,
            _logBuffer,
            _stateNotifier);

        var result = await updateHandler.HandleAsync(new UpdateAppPreferencesCommand(
            MinimizeToTray: false,
            StartWithWindows: true,
            StartMaximized: false));

        Assert.True(result.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.AccessDenied, result.Error!.Code);
        Assert.Empty(runtimeSync.Applied);

        // Database MUST remain untouched (zero drift)
        await using var db = await _workspace.DbContextFactory.CreateDbContextAsync();
        Assert.Equal(0, await db.AppSettings.CountAsync());
    }

    // -------------------------------------------------------------------------
    // 2. TogglePauseAllSyncPairsHandler
    // -------------------------------------------------------------------------

    [Fact]
    public async Task TC07_TogglePauseAllSyncPairs_PausesStopsActiveJobs_AndResumesWithRestoredStatuses()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();

        var remote = new StorageRemote
        {
            DisplayName = "USB",
            RcloneRemoteName = "usb-1",
            ProviderType = SievraConstants.ProviderTypes.Local,
            HostDisplay = _workspace.CreateSubFolder("usb")
        };

        var bisyncResyncPair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "BisyncNeedsResync",
            LocalPath = _workspace.CreateSubFolder("p1"),
            RemoteSubPath = "p1",
            Direction = SievraConstants.SyncDirections.Bisync,
            RequiresResync = true,
            IsEnabled = true,
            IsPaused = false,
            LastStatus = SievraConstants.SyncPairStatuses.ResyncRequired
        };

        var syncedPair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "SyncedPair",
            LocalPath = _workspace.CreateSubFolder("p2"),
            RemoteSubPath = "p2",
            Direction = SievraConstants.SyncDirections.Bisync,
            RequiresResync = false,
            IsEnabled = true,
            IsPaused = false,
            LastSyncedUtc = _clock.UtcNow.AddMinutes(-10),
            LastStatus = SievraConstants.SyncPairStatuses.Synced
        };

        var pendingPair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "PendingOneWay",
            LocalPath = _workspace.CreateSubFolder("p3"),
            RemoteSubPath = "p3",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            RequiresResync = false,
            IsEnabled = true,
            IsPaused = false,
            LastSyncedUtc = null,
            LastStatus = SievraConstants.SyncPairStatuses.Pending
        };

        var disabledPair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "DisabledPair",
            LocalPath = _workspace.CreateSubFolder("p4"),
            RemoteSubPath = "p4",
            Direction = SievraConstants.SyncDirections.UploadCopy,
            IsEnabled = false,
            IsPaused = false,
            LastStatus = SievraConstants.SyncPairStatuses.Pending
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.StorageRemotes.Add(remote);
            db.SyncPairs.AddRange(bisyncResyncPair, syncedPair, pendingPair, disabledPair);
            await db.SaveChangesAsync();
        }

        var orchestrator = new FakeSyncOrchestrator();
        var watcher = new FakeFileWatcherCoordinator();
        var handler = new TogglePauseAllSyncPairsHandler(
            _workspace.DbContextFactory,
            orchestrator,
            watcher,
            _logBuffer,
            _stateNotifier);

        // 1. Pause All
        var pauseResult = await handler.HandleAsync(new TogglePauseAllSyncPairsCommand(PauseAll: true));
        Assert.True(pauseResult.IsSuccess);
        Assert.Equal(3, pauseResult.Value);
        Assert.Equal(1, watcher.RefreshCount);
        Assert.Equal(3, orchestrator.StoppedPairs.Count);
        Assert.Contains(bisyncResyncPair.Id, orchestrator.StoppedPairs);
        Assert.Contains(syncedPair.Id, orchestrator.StoppedPairs);
        Assert.Contains(pendingPair.Id, orchestrator.StoppedPairs);
        Assert.DoesNotContain(disabledPair.Id, orchestrator.StoppedPairs);

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var rows = await db.SyncPairs.AsNoTracking().ToDictionaryAsync(p => p.Id);
            Assert.True(rows[bisyncResyncPair.Id].IsPaused);
            Assert.Equal(SievraConstants.SyncPairStatuses.Paused, rows[bisyncResyncPair.Id].LastStatus);
            Assert.True(rows[syncedPair.Id].IsPaused);
            Assert.True(rows[pendingPair.Id].IsPaused);
            Assert.False(rows[disabledPair.Id].IsPaused);
        }

        // Calling Pause All again is a no-op (0 affected, no extra watcher refresh)
        var repeatPause = await handler.HandleAsync(new TogglePauseAllSyncPairsCommand(PauseAll: true));
        Assert.True(repeatPause.IsSuccess);
        Assert.Equal(0, repeatPause.Value);
        Assert.Equal(1, watcher.RefreshCount);

        // 2. Resume All
        var resumeResult = await handler.HandleAsync(new TogglePauseAllSyncPairsCommand(PauseAll: false));
        Assert.True(resumeResult.IsSuccess);
        Assert.Equal(3, resumeResult.Value);
        Assert.Equal(2, watcher.RefreshCount);

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var rows = await db.SyncPairs.AsNoTracking().ToDictionaryAsync(p => p.Id);
            Assert.False(rows[bisyncResyncPair.Id].IsPaused);
            Assert.Equal(SievraConstants.SyncPairStatuses.ResyncRequired, rows[bisyncResyncPair.Id].LastStatus);

            Assert.False(rows[syncedPair.Id].IsPaused);
            Assert.Equal(SievraConstants.SyncPairStatuses.Synced, rows[syncedPair.Id].LastStatus);

            Assert.False(rows[pendingPair.Id].IsPaused);
            Assert.Equal(SievraConstants.SyncPairStatuses.Pending, rows[pendingPair.Id].LastStatus);
        }
    }

    // -------------------------------------------------------------------------
    // 3. RollingFileLogWriter & DaemonLogBuffer Mirroring
    // -------------------------------------------------------------------------

    [Fact]
    public void TC06_RollingFileLogWriter_ScrubsSecrets_RotatesAndCapsAtFiveFiles()
    {
        Assert.True(Directory.Exists(_workspace.AppPaths.LogsDir));
        Assert.Equal(2L * 1024L * 1024L, RollingFileLogWriter.DefaultMaxFileSizeBytes);
        Assert.Equal(5, RollingFileLogWriter.DefaultMaxRetainedFiles);

        var writer = new RollingFileLogWriter(
            _workspace.AppPaths,
            maxFileSizeBytes: 256,
            maxRetainedFiles: 5);
        var mirroredBuffer = new DaemonLogBuffer(_clock, writer);

        // Mirror through DaemonLogBuffer with embedded secrets
        mirroredBuffer.Add(
            SievraConstants.LogLevels.Info,
            """Synced {"access_token":"ya29.supersecret","refresh_token":"1//refreshtoken"} RCLONE_CONFIG_PASS=MyMasterKey123""");

        // Direct write to RollingFileLogWriter must ALSO defensively scrub secrets
        writer.Write(
            _clock.Now,
            SievraConstants.LogLevels.Warn,
            "Authorization: Bearer top-secret-bearer-token RCLONE_RC_PASS=rcpass999");

        // Force >= 10 rotations with padded lines to verify max 5 files retained
        var payload = new string('X', 160);
        for (var i = 0; i < 20; i++)
        {
            writer.Write(_clock.Now.AddSeconds(i), SievraConstants.LogLevels.Info, $"Batch line #{i:D2} {payload}");
        }

        var files = Directory.GetFiles(_workspace.AppPaths.LogsDir, "sievra-*.log");
        Assert.Equal(5, files.Length);

        var allText = string.Join('\n', files.Select(File.ReadAllText));
        Assert.DoesNotContain("ya29.supersecret", allText, StringComparison.Ordinal);
        Assert.DoesNotContain("1//refreshtoken", allText, StringComparison.Ordinal);
        Assert.DoesNotContain("MyMasterKey123", allText, StringComparison.Ordinal);
        Assert.DoesNotContain("top-secret-bearer-token", allText, StringComparison.Ordinal);
        Assert.DoesNotContain("rcpass999", allText, StringComparison.Ordinal);

        // Verify a fresh single-file write also contains [REDACTED] marker
        using var scrubWorkspace = new TempTestWorkspace();
        var singleWriter = new RollingFileLogWriter(scrubWorkspace.AppPaths);
        singleWriter.Write(
            new DateTime(2026, 12, 13, 15, 0, 0),
            SievraConstants.LogLevels.Error,
            "Failure with RCLONE_CONFIG_PASS=UltraSecretPass! and {\"password\":\"SmbPass!\"}");

        var singleLog = File.ReadAllText(Path.Combine(scrubWorkspace.AppPaths.LogsDir, "sievra-20261213.log"));
        Assert.Contains("[2026-12-13 15:00:00] [ERROR]", singleLog);
        Assert.Contains("[REDACTED]", singleLog);
        Assert.DoesNotContain("UltraSecretPass!", singleLog, StringComparison.Ordinal);
        Assert.DoesNotContain("SmbPass!", singleLog, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 4. RcloneDaemonService.NotifySystemResume
    // -------------------------------------------------------------------------

    [Fact]
    public void TC07_RcloneDaemonService_NotifySystemResume_GraceWindowAndWatchdogHelper()
    {
        var now = new DateTime(2026, 12, 13, 14, 30, 0, DateTimeKind.Utc);
        var graceUntilTicks = now.AddSeconds(30).Ticks;

        // Running process inside grace window -> defer restart
        Assert.True(RcloneDaemonService.ShouldDeferWatchdogRestartForResume(
            processRunning: true,
            utcNow: now.AddSeconds(10),
            resumeGraceUntilUtcTicks: graceUntilTicks));

        // Crashed/exited process inside grace window -> MUST NOT defer (restart immediately)
        Assert.False(RcloneDaemonService.ShouldDeferWatchdogRestartForResume(
            processRunning: false,
            utcNow: now.AddSeconds(10),
            resumeGraceUntilUtcTicks: graceUntilTicks));

        // Running process after grace window expired -> normal watchdog restart logic resumes
        Assert.False(RcloneDaemonService.ShouldDeferWatchdogRestartForResume(
            processRunning: true,
            utcNow: now.AddSeconds(31),
            resumeGraceUntilUtcTicks: graceUntilTicks));

        // Instance method extends grace window monotonically without shortening active window
        var services = new ServiceCollection();
        services.AddHttpClient();
        using var sp = services.BuildServiceProvider();
        using var daemon = new RcloneDaemonService(
            _workspace.AppPaths,
            new DpapiKeyStore(_workspace.AppPaths),
            _logBuffer,
            _stateNotifier,
            sp.GetRequiredService<IHttpClientFactory>(),
            NullLogger<RcloneDaemonService>.Instance);

        Assert.False(daemon.IsWithinResumeGraceWindow());

        daemon.NotifySystemResume(TimeSpan.FromSeconds(30));
        Assert.True(daemon.IsWithinResumeGraceWindow());

        // Shorter follow-up call must not shorten existing 30s grace window
        daemon.NotifySystemResume(TimeSpan.FromMilliseconds(1));
        Assert.True(daemon.IsWithinResumeGraceWindow(DateTime.UtcNow.AddSeconds(10)));
    }

    // -------------------------------------------------------------------------
    // 5. RclonePayloadBuilder.BuildDryRunCliArguments
    // -------------------------------------------------------------------------

    [Fact]
    public void TC03_BuildDryRunCliArguments_SupportsBisyncResyncMirrorAndCopy_WithZeroSecrets()
    {
        var configPath = _workspace.AppPaths.RcloneConfigPath;
        var filterPath = _workspace.AppPaths.GetFilterFilePath(Guid.NewGuid());
        var workDir = _workspace.AppPaths.BisyncWorkDir;

        var bisyncResyncArgs = RclonePayloadBuilder.BuildDryRunCliArguments(
            new SyncPayloadOptions(
                SyncPairId: Guid.NewGuid(),
                LocalPath: @"D:\Projects\Sievra",
                RcloneRemoteName: "gdrive-main",
                ProviderType: SievraConstants.ProviderTypes.Drive,
                HostDisplay: null,
                RemoteSubPath: "Backups/Sievra",
                Direction: SievraConstants.SyncDirections.Bisync,
                ConflictPolicy: SievraConstants.ConflictPolicies.Newer,
                InitialResyncMode: SievraConstants.ResyncModes.Path1,
                IsResync: true,
                FilterFilePath: filterPath,
                BisyncWorkDir: workDir,
                CheckAccess: true),
            configPath);

        Assert.Equal("bisync", bisyncResyncArgs[0]);
        Assert.Equal(@"D:\Projects\Sievra", bisyncResyncArgs[1]);
        Assert.Equal("gdrive-main:Backups/Sievra", bisyncResyncArgs[2]);
        Assert.Contains("--dry-run", bisyncResyncArgs);
        Assert.Contains("--use-json-log", bisyncResyncArgs);
        Assert.Contains("--filters-file", bisyncResyncArgs);
        Assert.Contains(filterPath, bisyncResyncArgs);
        Assert.Contains("--workdir", bisyncResyncArgs);
        Assert.Contains(workDir, bisyncResyncArgs);
        Assert.Contains("--ignore-case", bisyncResyncArgs);
        Assert.Contains("--resilient", bisyncResyncArgs);
        Assert.Contains("--recover", bisyncResyncArgs);
        Assert.Contains("--max-lock", bisyncResyncArgs);
        Assert.Contains("15m", bisyncResyncArgs);
        var resyncMaxDeleteIdx = bisyncResyncArgs.ToList().IndexOf("--max-delete");
        Assert.True(resyncMaxDeleteIdx >= 0 && resyncMaxDeleteIdx + 1 < bisyncResyncArgs.Count);
        Assert.Equal("50", bisyncResyncArgs[resyncMaxDeleteIdx + 1]);
        Assert.Contains("--conflict-resolve", bisyncResyncArgs);
        Assert.Contains("newer", bisyncResyncArgs);
        Assert.Contains("--check-access", bisyncResyncArgs);
        Assert.Contains("--resync", bisyncResyncArgs);
        Assert.Contains("--resync-mode", bisyncResyncArgs);
        Assert.Contains("path1", bisyncResyncArgs);
        Assert.DoesNotContain(bisyncResyncArgs, a => a.Contains("pass", StringComparison.OrdinalIgnoreCase));

        // Non-resync bisync omits --resync & --resync-mode
        var bisyncIncrementalArgs = RclonePayloadBuilder.BuildDryRunCliArguments(
            new SyncPayloadOptions(
                Guid.NewGuid(), @"D:\Projects\Sievra", "gdrive-main", SievraConstants.ProviderTypes.Drive,
                null, "Backups/Sievra", SievraConstants.SyncDirections.Bisync, SievraConstants.ConflictPolicies.None,
                SievraConstants.ResyncModes.Newer, IsResync: false, filterPath, workDir, CheckAccess: false),
            configPath);

        var incrementalMaxDeleteIdx = bisyncIncrementalArgs.ToList().IndexOf("--max-delete");
        Assert.True(incrementalMaxDeleteIdx >= 0 && incrementalMaxDeleteIdx + 1 < bisyncIncrementalArgs.Count);
        Assert.Equal("50", bisyncIncrementalArgs[incrementalMaxDeleteIdx + 1]);
        Assert.DoesNotContain("--resync", bisyncIncrementalArgs);
        Assert.DoesNotContain("--resync-mode", bisyncIncrementalArgs);
        Assert.DoesNotContain("--check-access", bisyncIncrementalArgs);

        // One-way upload-mirror uses "sync" + --filter-from
        var mirrorArgs = RclonePayloadBuilder.BuildDryRunCliArguments(
            new SyncPayloadOptions(
                Guid.NewGuid(), @"D:\Docs", "nas-smb", SievraConstants.ProviderTypes.Smb,
                @"\\192.168.1.50\Share", "Docs", SievraConstants.SyncDirections.UploadMirror,
                SievraConstants.ConflictPolicies.None, SievraConstants.ResyncModes.Newer,
                IsResync: false, filterPath, workDir, CheckAccess: false),
            configPath);

        Assert.Equal("sync", mirrorArgs[0]);
        Assert.Equal(@"D:\Docs", mirrorArgs[1]);
        Assert.Equal("nas-smb:Share/Docs", mirrorArgs[2]);
        Assert.Contains("--dry-run", mirrorArgs);
        Assert.Contains("--filter-from", mirrorArgs);
        Assert.Contains("--ignore-case", mirrorArgs);
        Assert.DoesNotContain("--filters-file", mirrorArgs);
        Assert.DoesNotContain("--max-delete", mirrorArgs);

        // One-way download-copy uses "copy" with remote -> local
        var copyArgs = RclonePayloadBuilder.BuildDryRunCliArguments(
            new SyncPayloadOptions(
                Guid.NewGuid(), @"D:\Docs", "usb-local", SievraConstants.ProviderTypes.Local,
                @"E:\Backup", "Docs", SievraConstants.SyncDirections.DownloadCopy,
                SievraConstants.ConflictPolicies.None, SievraConstants.ResyncModes.Newer,
                IsResync: false, filterPath, workDir, CheckAccess: false),
            configPath);

        Assert.Equal("copy", copyArgs[0]);
        Assert.Equal(@"E:\Backup\Docs", copyArgs[1]);
        Assert.Equal(@"D:\Docs", copyArgs[2]);
    }

    // -------------------------------------------------------------------------
    // 6. RcloneDryRunService.ParseDryRunJsonLines
    // -------------------------------------------------------------------------

    [Fact]
    public void TC03_ParseDryRunJsonLines_ClassifiesActionsParsesSizesScrubsWarningsAndCapsAt500()
    {
        var lines = new List<string>
        {
            "",
            "not valid json at all",
            "{malformed json",
            """{"level":"notice","msg":"Skipped copy as --dry-run is set (size 1.5Ki)","object":"src/new.cs"}""",
            """{"level":"notice","msg":"Skipped update modification time as --dry-run is set","object":"docs\\readme.md","size":2048}""",
            """{"level":"notice","msg":"Skipped delete as --dry-run is set (size 512)","object":"old/stale.txt","size":512}""",
            """{"level":"notice","msg":"Skipped move as --dry-run is set (size 100)","object":"renamed.txt","size":100}""",
            """{"level":"notice","msg":"Skipped make directory as --dry-run is set","object":"empty-dir","objectType":"*local.Dir"}""",
            """{"level":"notice","msg":"Unchanged skipping","object":"same.txt","size":999999}""",
            """{"level":"notice","msg":"Bisyncing with Comparison Hash"}""",
            """{"level":"warning","msg":"Skipping unreadable file RCLONE_CONFIG_PASS=Leak123","object":"locked.dat"}"""
        };

        var result = RcloneDryRunService.ParseDryRunJsonLines(lines);

        Assert.Equal(1, result.TotalCopies);
        Assert.Equal(1, result.TotalUpdates);
        Assert.Equal(1, result.TotalDeletes);
        Assert.Equal(2, result.TotalOther); // Move + Directory
        Assert.Equal(1536 + 2048 + 512 + 100, result.TotalBytes);
        Assert.False(result.ItemsTruncated);
        Assert.Equal(5, result.Items.Count);
        Assert.Equal(SievraConstants.DryRunActions.Copy, result.Items[0].Action);
        Assert.Equal(1536, result.Items[0].SizeBytes);
        Assert.Equal("docs/readme.md", result.Items[1].RelativePath);
        Assert.Equal(SievraConstants.DryRunActions.Update, result.Items[1].Action);
        Assert.Equal(SievraConstants.DryRunActions.Delete, result.Items[2].Action);
        Assert.Equal(SievraConstants.DryRunActions.Move, result.Items[3].Action);
        Assert.Equal(SievraConstants.DryRunActions.Directory, result.Items[4].Action);
        Assert.Single(result.Warnings);
        Assert.DoesNotContain("Leak123", result.Warnings[0], StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", result.Warnings[0], StringComparison.Ordinal);

        // Verify 500-item truncation preserves exact counters and total bytes
        var bulkLines = Enumerable.Range(1, 525)
            .Select(i => $$"""{"level":"notice","msg":"Skipped copy as --dry-run is set","object":"file-{{i:D4}}.bin","size":100}""");

        var bulkResult = RcloneDryRunService.ParseDryRunJsonLines(bulkLines, maxItems: 500);
        Assert.True(bulkResult.ItemsTruncated);
        Assert.Equal(500, bulkResult.Items.Count);
        Assert.Equal(525, bulkResult.TotalCopies);
        Assert.Equal(52_500L, bulkResult.TotalBytes);
    }

    // -------------------------------------------------------------------------
    // 7. RunDryRunPreviewHandler
    // -------------------------------------------------------------------------

    [Fact]
    public async Task TC03_TC05_RunDryRunPreviewHandler_HappyPath_AndValidationGuards()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();

        var localDir = _workspace.CreateSubFolder("dryrun-local");
        var usbDir = _workspace.CreateSubFolder("dryrun-usb");
        await File.WriteAllTextAsync(Path.Combine(localDir, ".gitignore"), "*.log\n");

        var remote = new StorageRemote
        {
            DisplayName = "USB Drive",
            RcloneRemoteName = "usb-dryrun",
            ProviderType = SievraConstants.ProviderTypes.Local,
            HostDisplay = usbDir
        };
        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "DryRunPair",
            LocalPath = localDir,
            RemoteSubPath = "backup",
            Direction = SievraConstants.SyncDirections.Bisync,
            RequiresResync = true
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.StorageRemotes.Add(remote);
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var orchestrator = new FakeSyncOrchestrator();
        var dryRunService = new FakeRcloneDryRunService();
        var handler = new RunDryRunPreviewHandler(
            _workspace.DbContextFactory,
            _workspace.AppPaths,
            _compiler,
            orchestrator,
            dryRunService,
            _logBuffer);

        // 1. Unknown pair -> NotFound
        var notFound = await handler.HandleAsync(new RunDryRunPreviewCommand(Guid.NewGuid()));
        Assert.True(notFound.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.NotFound, notFound.Error!.Code);

        // 2. Missing bundled rclone.exe -> DaemonOffline
        var missingBin = await handler.HandleAsync(new RunDryRunPreviewCommand(pair.Id));
        Assert.True(missingBin.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.DaemonOffline, missingBin.Error!.Code);

        // Create dummy bundled rclone.exe file for handler validation tests
        Directory.CreateDirectory(Path.GetDirectoryName(_workspace.AppPaths.BundledRclonePath)!);
        await File.WriteAllTextAsync(_workspace.AppPaths.BundledRclonePath, "stub");

        // 3. Pair currently running/queued -> ValidationFailed
        orchestrator.QueuedOrRunningPairs.Add(pair.Id);
        var busy = await handler.HandleAsync(new RunDryRunPreviewCommand(pair.Id));
        Assert.True(busy.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, busy.Error!.Code);
        orchestrator.QueuedOrRunningPairs.Clear();

        // 4. Happy path compiles filter atomically and invokes IRcloneDryRunService
        var ok = await handler.HandleAsync(new RunDryRunPreviewCommand(pair.Id, ForceResync: true));
        Assert.True(ok.IsSuccess);
        Assert.Equal(pair.Id, ok.Value!.SyncPairId);
        Assert.True(ok.Value.IsResync);
        Assert.Single(dryRunService.Calls);
        Assert.True(File.Exists(dryRunService.Calls[0].Options.FilterFilePath));
        Assert.Contains("- *.log", await File.ReadAllTextAsync(dryRunService.Calls[0].Options.FilterFilePath));
    }

    // -------------------------------------------------------------------------
    // 8. ConflictFileNameParser, GetSyncConflictsHandler, ResolveConflictHandler
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("foo.txt.conflict1", "foo.txt", "foo.txt", 1)]
    [InlineData("foo.conflict1.txt", "foo.txt", "foo.txt", 1)]
    [InlineData("Makefile.conflict1", "Makefile", "Makefile", 1)]
    [InlineData("docs/sub/report.conflict2.pdf", "docs/sub/report.pdf", "report.pdf", 2)]
    [InlineData(@"docs\sub\report.pdf.conflict12", "docs/sub/report.pdf", "report.pdf", 12)]
    [InlineData(".env.conflict1", ".env", ".env", 1)]
    [InlineData("archive.tar.conflict3.gz", "archive.tar.gz", "archive.tar.gz", 3)]
    public void TC04_ConflictFileNameParser_ParsesValidBisyncConflictPatterns(
        string input,
        string expectedBaseRel,
        string expectedBaseName,
        int expectedNumber)
    {
        var ok = ConflictFileNameParser.TryParse(input, out var parsed);

        Assert.True(ok);
        Assert.NotNull(parsed);
        Assert.Equal(expectedBaseRel, parsed!.BaseRelativePath);
        Assert.Equal(expectedBaseName, parsed.BaseFileName);
        Assert.Equal(expectedNumber, parsed.ConflictNumber);
    }

    [Theory]
    [InlineData("")]
    [InlineData("foo.txt")]
    [InlineData("conflict1.txt")]
    [InlineData(".conflict1")]
    [InlineData("foo.conflict.txt")]
    [InlineData("foo.conflict1bar.txt")]
    [InlineData("dir.conflict1/normal.txt")]
    public void TC04_ConflictFileNameParser_RejectsNonConflictFileNames(string input)
    {
        Assert.False(ConflictFileNameParser.TryParse(input, out var parsed));
        Assert.Null(parsed);
    }

    [Fact]
    public async Task TC04_ConflictResolution_KeepVariant_KeepOriginal_DeleteVariant_AndStatusClearing()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();

        var localDir = _workspace.CreateSubFolder("conflict-pair");
        var subDir = Path.Combine(localDir, "docs");
        Directory.CreateDirectory(subDir);

        // Group 1 (docs/spec.txt) has base + 2 conflict variants (both naming styles)
        var specBase = Path.Combine(subDir, "spec.txt");
        var specC1 = Path.Combine(subDir, "spec.txt.conflict1");
        var specC2 = Path.Combine(subDir, "spec.conflict2.txt");
        await File.WriteAllTextAsync(specBase, "original-spec");
        await File.WriteAllTextAsync(specC1, "variant-1-spec");
        await File.WriteAllTextAsync(specC2, "variant-2-spec");

        // Group 2 (notes.md) has base + 2 variants
        var notesBase = Path.Combine(localDir, "notes.md");
        var notesC1 = Path.Combine(localDir, "notes.conflict1.md");
        var notesC2 = Path.Combine(localDir, "notes.md.conflict2");
        await File.WriteAllTextAsync(notesBase, "original-notes");
        await File.WriteAllTextAsync(notesC1, "variant-1-notes");
        await File.WriteAllTextAsync(notesC2, "variant-2-notes");

        var remote = new StorageRemote
        {
            DisplayName = "Drive",
            RcloneRemoteName = "gdrive-c",
            ProviderType = SievraConstants.ProviderTypes.Drive
        };
        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "ConflictProject",
            LocalPath = localDir,
            RemoteSubPath = "ConflictProject",
            Direction = SievraConstants.SyncDirections.Bisync,
            RequiresResync = false,
            LastSyncedUtc = _clock.UtcNow.AddMinutes(-5),
            LastStatus = SievraConstants.SyncPairStatuses.Conflict,
            LastError = "Conflict file(s) detected"
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.StorageRemotes.Add(remote);
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var dirtyTracker = new DirtyPathTracker();
        var orchestrator = new FakeSyncOrchestrator();

        var getHandler = new GetSyncConflictsHandler(_workspace.DbContextFactory, _compiler);
        var resolveHandler = new ResolveConflictHandler(
            _workspace.DbContextFactory,
            _compiler,
            dirtyTracker,
            orchestrator,
            _logBuffer,
            _stateNotifier);

        // 1. Scan initial conflicts -> 2 groups, 4 conflict files
        var overview = await getHandler.HandleAsync(new GetSyncConflictsQuery());
        Assert.True(overview.IsSuccess);
        Assert.Equal(4, overview.Value!.TotalConflictFiles);
        Assert.Equal(1, overview.Value.AffectedPairCount);
        Assert.Equal(2, overview.Value.Groups.Count);

        var specGroup = overview.Value.Groups.Single(g => g.BaseRelativePath == "docs/spec.txt");
        Assert.True(specGroup.BaseExists);
        Assert.Equal(2, specGroup.Variants.Count);
        Assert.Equal(1, specGroup.Variants[0].ConflictNumber);
        Assert.Equal(2, specGroup.Variants[1].ConflictNumber);

        // 2. KeepVariant on docs/spec.txt (promote conflict2, auto-remove sibling conflict1)
        var keepVariantRes = await resolveHandler.HandleAsync(new ResolveConflictCommand(
            pair.Id,
            "docs/spec.txt",
            SievraConstants.ConflictResolutionActions.KeepVariant,
            "docs/spec.conflict2.txt"));

        Assert.True(keepVariantRes.IsSuccess);
        Assert.Equal("variant-2-spec", await File.ReadAllTextAsync(specBase));
        Assert.False(File.Exists(specC1));
        Assert.False(File.Exists(specC2));
        Assert.True(dirtyTracker.IsDirty(pair.Id, specBase));
        Assert.Equal(2, keepVariantRes.Value!.TotalConflictFiles);

        // Pair is still in Conflict because notes.md still has 2 conflicts
        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var current = await db.SyncPairs.AsNoTracking().SingleAsync(p => p.Id == pair.Id);
            Assert.Equal(SievraConstants.SyncPairStatuses.Conflict, current.LastStatus);
        }

        // 3. DeleteVariant on notes.conflict1.md (leaves notes.md.conflict2 intact)
        var deleteVarRes = await resolveHandler.HandleAsync(new ResolveConflictCommand(
            pair.Id,
            "notes.md",
            SievraConstants.ConflictResolutionActions.DeleteVariant,
            "notes.conflict1.md"));

        Assert.True(deleteVarRes.IsSuccess);
        Assert.False(File.Exists(notesC1));
        Assert.True(File.Exists(notesC2));
        Assert.Equal(1, deleteVarRes.Value!.TotalConflictFiles);

        // 4. KeepOriginal on notes.md (deletes remaining conflict2 and clears pair Conflict -> Synced)
        var keepOrigRes = await resolveHandler.HandleAsync(new ResolveConflictCommand(
            pair.Id,
            "notes.md",
            SievraConstants.ConflictResolutionActions.KeepOriginal));

        Assert.True(keepOrigRes.IsSuccess);
        Assert.Equal("original-notes", await File.ReadAllTextAsync(notesBase));
        Assert.False(File.Exists(notesC2));
        Assert.Equal(0, keepOrigRes.Value!.TotalConflictFiles);
        Assert.Equal(0, keepOrigRes.Value.AffectedPairCount);

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var finalPair = await db.SyncPairs.AsNoTracking().SingleAsync(p => p.Id == pair.Id);
            Assert.Equal(SievraConstants.SyncPairStatuses.Synced, finalPair.LastStatus);
            Assert.Null(finalPair.LastError);
        }
    }

    [Fact]
    public async Task TC05_TC06_ResolveConflict_BlocksTraversalInvalidActionAndReparsePoints()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();

        var localDir = _workspace.CreateSubFolder("safe-pair");
        var outsideDir = _workspace.CreateSubFolder("outside-secret");
        var outsideBase = Path.Combine(outsideDir, "secret.txt");
        var outsideVariant = Path.Combine(outsideDir, "secret.txt.conflict1");
        await File.WriteAllTextAsync(outsideBase, "do-not-touch-base");
        await File.WriteAllTextAsync(outsideVariant, "do-not-touch-variant");

        var remote = new StorageRemote
        {
            DisplayName = "Drive",
            RcloneRemoteName = "gdrive-sec",
            ProviderType = SievraConstants.ProviderTypes.Drive
        };
        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "SafePair",
            LocalPath = localDir,
            RemoteSubPath = "SafePair",
            Direction = SievraConstants.SyncDirections.Bisync,
            RequiresResync = false,
            LastStatus = SievraConstants.SyncPairStatuses.Conflict
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.StorageRemotes.Add(remote);
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var orchestrator = new FakeSyncOrchestrator();
        var handler = new ResolveConflictHandler(
            _workspace.DbContextFactory,
            _compiler,
            new DirtyPathTracker(),
            orchestrator,
            _logBuffer,
            _stateNotifier);

        // 0. Pair queued or running MUST reject conflict resolution cleanly without touching disk
        var queuedBase = Path.Combine(localDir, "queued.txt");
        var queuedVariant = Path.Combine(localDir, "queued.txt.conflict1");
        await File.WriteAllTextAsync(queuedBase, "base-queued");
        await File.WriteAllTextAsync(queuedVariant, "variant-queued");
        orchestrator.QueuedOrRunningPairs.Add(pair.Id);
        var queuedResult = await handler.HandleAsync(new ResolveConflictCommand(
            pair.Id,
            "queued.txt",
            SievraConstants.ConflictResolutionActions.KeepVariant,
            "queued.txt.conflict1"));
        Assert.True(queuedResult.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, queuedResult.Error!.Code);
        Assert.Equal("base-queued", await File.ReadAllTextAsync(queuedBase));
        Assert.True(File.Exists(queuedVariant));
        orchestrator.QueuedOrRunningPairs.Clear();

        // 1. Path traversal rejected
        var traversal = await handler.HandleAsync(new ResolveConflictCommand(
            pair.Id,
            "../outside-secret/secret.txt",
            SievraConstants.ConflictResolutionActions.KeepVariant,
            "../outside-secret/secret.txt.conflict1"));
        Assert.True(traversal.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, traversal.Error!.Code);

        // 2. Unknown action rejected
        var badAction = await handler.HandleAsync(new ResolveConflictCommand(
            pair.Id,
            "secret.txt",
            "DestroyEverything"));
        Assert.True(badAction.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, badAction.Error!.Code);

        // 3. Mismatched variant rejected
        var mismatched = await handler.HandleAsync(new ResolveConflictCommand(
            pair.Id,
            "a.txt",
            SievraConstants.ConflictResolutionActions.DeleteVariant,
            "b.txt.conflict1"));
        Assert.True(mismatched.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, mismatched.Error!.Code);

        // 4. Missing variant rejected with NotFound
        var missingVar = await handler.HandleAsync(new ResolveConflictCommand(
            pair.Id,
            "missing.txt",
            SievraConstants.ConflictResolutionActions.DeleteVariant,
            "missing.txt.conflict1"));
        Assert.True(missingVar.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.NotFound, missingVar.Error!.Code);

        // 5. Reparse point / symlink guard MUST block both parent directory junctions and file symlinks
        var simulatedJunctionDir = Path.Combine(localDir, "linked-dir");
        var simulatedFileInJunction = Path.Combine(simulatedJunctionDir, "secret.txt.conflict1");
        var junctionValidation = ResolveConflictHandler.ValidatePathSafety(
            localDir,
            simulatedFileInJunction,
            path => string.Equals(path, simulatedJunctionDir, StringComparison.OrdinalIgnoreCase)
                ? FileAttributes.Directory | FileAttributes.ReparsePoint
                : FileAttributes.Normal);
        Assert.True(junctionValidation.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, junctionValidation.Error!.Code);

        var simulatedFileSymlink = Path.Combine(localDir, "evil.txt.conflict1");
        var fileSymlinkValidation = ResolveConflictHandler.ValidatePathSafety(
            localDir,
            simulatedFileSymlink,
            path => string.Equals(path, simulatedFileSymlink, StringComparison.OrdinalIgnoreCase)
                ? FileAttributes.Normal | FileAttributes.ReparsePoint
                : FileAttributes.Directory);
        Assert.True(fileSymlinkValidation.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, fileSymlinkValidation.Error!.Code);

        // Directory leaf must also be rejected
        var dirLeafValidation = ResolveConflictHandler.ValidatePathSafety(
            localDir,
            Path.Combine(localDir, "folder.conflict1"),
            _ => FileAttributes.Directory);
        Assert.True(dirLeafValidation.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, dirLeafValidation.Error!.Code);

        // When OS permits creating real NTFS junctions/symlinks (non-sandboxed Windows), verify end-to-end too
        if (OperatingSystem.IsWindows())
        {
            var junctionPath = Path.Combine(localDir, "linked-dir-os");
            if (TryCreateDirectoryJunction(junctionPath, outsideDir))
            {
                try
                {
                    var junctionResult = await handler.HandleAsync(new ResolveConflictCommand(
                        pair.Id,
                        "linked-dir-os/secret.txt",
                        SievraConstants.ConflictResolutionActions.KeepVariant,
                        "linked-dir-os/secret.txt.conflict1"));

                    Assert.True(junctionResult.IsFailure);
                    Assert.Equal(SievraConstants.ErrorCodes.ValidationFailed, junctionResult.Error!.Code);
                    Assert.Equal("do-not-touch-base", await File.ReadAllTextAsync(outsideBase));
                    Assert.True(File.Exists(outsideVariant));
                }
                finally
                {
                    if (Directory.Exists(junctionPath))
                    {
                        Directory.Delete(junctionPath, recursive: false);
                    }
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // 9. Tray Notification Hooks & WatchedPairState Safe Disposal
    // -------------------------------------------------------------------------

    [Fact]
    public async Task TC07_SyncQueueWorker_NotifiesTrayOnConflictAndError_AndFileWatcherDisposesSafely()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();

        var localDir = _workspace.CreateSubFolder("tray-alert-pair");
        await File.WriteAllTextAsync(Path.Combine(localDir, "report.txt"), "base");
        await File.WriteAllTextAsync(Path.Combine(localDir, "report.txt.conflict1"), "conflict");

        var remote = new StorageRemote
        {
            DisplayName = "Drive",
            RcloneRemoteName = "gdrive-tray",
            ProviderType = SievraConstants.ProviderTypes.Drive
        };
        var pair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "TrayAlertPair",
            LocalPath = localDir,
            RemoteSubPath = "TrayAlertPair",
            Direction = SievraConstants.SyncDirections.Bisync,
            RequiresResync = true,
            LastStatus = SievraConstants.SyncPairStatuses.ResyncRequired
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.StorageRemotes.Add(remote);
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var tray = new FakeTrayNotificationService();
        var rcClient = new FakeRcloneRcClient();
        var daemon = new FakeRcloneDaemonService(isRunning: true);

        await using (var worker = new SyncQueueWorker(
            _workspace.DbContextFactory,
            _workspace.AppPaths,
            _clock,
            _compiler,
            daemon,
            rcClient,
            new DirtyPathTracker(),
            _logBuffer,
            _stateNotifier,
            NullLogger<SyncQueueWorker>.Instance,
            tray))
        {
            await worker.StartAsync();

            // 1. Automatic sync skipped due to RequiresResync -> emits Resync Required tray alert
            await worker.EnqueueAsync(pair.Id, forceResync: false);
            await WaitUntilAsync(() => tray.Alerts.Any(a => a.Title == "Resync Required"));
            Assert.Contains(tray.Alerts, a => a.Title == "Resync Required" && !a.IsError);

            // 2. Force resync completes with local .conflict1 -> emits Sync Conflict Detected tray alert
            await worker.EnqueueAsync(pair.Id, forceResync: true);
            await WaitUntilAsync(() => tray.Alerts.Any(a => a.Title == "Sync Conflict Detected"));
            Assert.Contains(tray.Alerts, a => a.Title == "Sync Conflict Detected" && a.IsError);

            await worker.StopAsync();
        }

        // 3. FileWatcherCoordinator handles rapid .gitignore edit + immediate Dispose without ObjectDisposedException
        var watcherTray = new FakeTrayNotificationService();
        var watcher = new FileWatcherCoordinator(
            _workspace.DbContextFactory,
            _compiler,
            new DirtyPathTracker(),
            new FakeSyncOrchestrator(),
            _logBuffer,
            _stateNotifier,
            _clock,
            NullLogger<FileWatcherCoordinator>.Instance,
            watcherTray);

        await watcher.RefreshWatchersAsync();
        await File.WriteAllTextAsync(Path.Combine(localDir, ".gitignore"), "*.tmp\n");
        await Task.Delay(50);
        watcher.Dispose();
        await Task.Delay(400); // Let any in-flight HandleIgnoreFileChangedAsync finish exiting cleanly
    }

    // -------------------------------------------------------------------------
    // 10. Infrastructure DI Registration Smoke Check
    // -------------------------------------------------------------------------

    [Fact]
    public void ServiceCollectionExtensions_RegistersV104ServicesAndDefaultNoOpPlatformServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_workspace.AppPaths);
        services.AddSingleton(_workspace.DbContextFactory);
        services.AddLogging();
        services.AddSievraInfrastructure();
        services.AddCustomMediator(typeof(GetDrivesHandler).Assembly);

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var scoped = scope.ServiceProvider;

        Assert.NotNull(sp.GetRequiredService<IRollingFileLogWriter>());
        Assert.NotNull(sp.GetRequiredService<IRcloneDryRunService>());
        Assert.NotNull(sp.GetRequiredService<IStartupRegistrationService>());
        Assert.NotNull(sp.GetRequiredService<IShellExplorerService>());
        Assert.NotNull(sp.GetRequiredService<ITrayNotificationService>());
        Assert.NotNull(sp.GetRequiredService<IAppPreferencesRuntimeSync>());
        Assert.False(sp.GetRequiredService<IStartupRegistrationService>().IsSupported);

        // All 6 new v1.0.4 CQRS handlers resolve cleanly via custom mediator scanning
        Assert.NotNull(scoped.GetRequiredService<IRequestHandler<GetAppPreferencesQuery, Result<AppPreferencesDto>>>());
        Assert.NotNull(scoped.GetRequiredService<IRequestHandler<UpdateAppPreferencesCommand, Result<AppPreferencesDto>>>());
        Assert.NotNull(scoped.GetRequiredService<IRequestHandler<TogglePauseAllSyncPairsCommand, Result<int>>>());
        Assert.NotNull(scoped.GetRequiredService<IRequestHandler<RunDryRunPreviewCommand, Result<DryRunPreviewDto>>>());
        Assert.NotNull(scoped.GetRequiredService<IRequestHandler<GetSyncConflictsQuery, Result<ConflictOverviewDto>>>());
        Assert.NotNull(scoped.GetRequiredService<IRequestHandler<ResolveConflictCommand, Result<ConflictOverviewDto>>>());
    }

    // -------------------------------------------------------------------------
    // 11. Bisync Stale-Lock Recovery & ANSI Escape Stripping Regression Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task AnsiEscapeStripping_CleansDaemonLogBuffer_RcloneRcClient_DryRun_AndDiagnostics()
    {
        const string lockPathWithSpaces = @"C:\Users\Kevin Pratama\AppData\Local\Sievra\bisync-workdir\D__Work..gdrive_Docs.lck";
        var rawAnsiError = $"\u001b[31mprior lock file found: {lockPathWithSpaces}\u001b[0m";

        // 1. DaemonLogBuffer.StripAnsiEscapeCodes & Add (strips ANSI BEFORE secret scrubbing)
        Assert.Equal(string.Empty, DaemonLogBuffer.StripAnsiEscapeCodes(null));
        Assert.Equal($"prior lock file found: {lockPathWithSpaces}", DaemonLogBuffer.StripAnsiEscapeCodes(rawAnsiError));

        var ansiSecret = "\u001b[31mRCLONE_CONFIG_PASS\u001b[0m=SuperSecretMasterKey123";
        _logBuffer.Add(SievraConstants.LogLevels.Error, ansiSecret);
        var lastLog = _logBuffer.GetLogs().Last().Message;
        Assert.DoesNotContain("\u001b[", lastLog, StringComparison.Ordinal);
        Assert.DoesNotContain("SuperSecretMasterKey123", lastLog, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", lastLog, StringComparison.Ordinal);

        // 2. RcloneEncryptionPromptDriver.SanitizeDiagnosticOutput strips ANSI + masterKey
        var cleanDiag = RcloneEncryptionPromptDriver.SanitizeDiagnosticOutput(
            $"\u001b[31mError with secret123: {lockPathWithSpaces}\u001b[0m",
            "secret123");
        Assert.DoesNotContain("\u001b[", cleanDiag, StringComparison.Ordinal);
        Assert.DoesNotContain("secret123", cleanDiag, StringComparison.Ordinal);
        Assert.Contains(lockPathWithSpaces, cleanDiag, StringComparison.Ordinal);

        // 3. RcloneDryRunService.ParseDryRunJsonLines strips ANSI from msg & warnings
        var dryRunLine = JsonSerializer.Serialize(new
        {
            level = "error",
            msg = rawAnsiError
        });
        var parsedDryRun = RcloneDryRunService.ParseDryRunJsonLines([dryRunLine]);
        Assert.Single(parsedDryRun.Warnings);
        Assert.Equal($"prior lock file found: {lockPathWithSpaces}", parsedDryRun.Warnings[0]);
        Assert.DoesNotContain("\u001b[", parsedDryRun.Warnings[0], StringComparison.Ordinal);

        // 4. RcloneRcClient strips ANSI on /job/status error AND non-2xx HTTP error body
        var jobStatusJson = JsonSerializer.Serialize(new
        {
            finished = true,
            success = false,
            error = rawAnsiError,
            duration = 0.25
        });
        var httpErrorJson = JsonSerializer.Serialize(new
        {
            error = rawAnsiError
        });

        using var httpClient = new HttpClient(new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/job/status")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(jobStatusJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent(httpErrorJson, Encoding.UTF8, "application/json")
            };
        }));

        var rcClient = new RcloneRcClient(httpClient, new FakeRcloneDaemonService(isRunning: true));

        var statusResult = await rcClient.GetJobStatusAsync(42);
        Assert.True(statusResult.IsSuccess);
        Assert.Equal($"prior lock file found: {lockPathWithSpaces}", statusResult.Value!.Error);
        Assert.DoesNotContain("\u001b[", statusResult.Value.Error!, StringComparison.Ordinal);

        var postErrorResult = await rcClient.PostAsync("/sync/bisync", new { });
        Assert.True(postErrorResult.IsFailure);
        Assert.Equal($"prior lock file found: {lockPathWithSpaces}", postErrorResult.Error!.Message);
        Assert.DoesNotContain("\u001b[", postErrorResult.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bootstrapper_StartAsync_CleansStaleBisyncLockFilesBeforeDaemonStart_AndPreservesListingFiles()
    {
        var lock1 = Path.Combine(_workspace.AppPaths.BisyncWorkDir, "pair1..remote.lck");
        var lock2 = Path.Combine(_workspace.AppPaths.BisyncWorkDir, "pair2..remote.lck");
        var lstFile = Path.Combine(_workspace.AppPaths.BisyncWorkDir, "pair1..remote.path1.lst");
        await File.WriteAllTextAsync(lock1, "stale-lock-1");
        await File.WriteAllTextAsync(lock2, "stale-lock-2");
        await File.WriteAllTextAsync(lstFile, "keep-listing");

        var lockCountWhenDaemonStarted = -1;
        var daemon = new CallbackRcloneDaemonService(() =>
        {
            lockCountWhenDaemonStarted = Directory.GetFiles(_workspace.AppPaths.BisyncWorkDir, "*.lck").Length;
        });

        var orchestrator = new FakeSyncOrchestrator();
        var watcher = new FakeFileWatcherCoordinator();
        using var scheduler = new PeriodicSyncScheduler(
            _workspace.DbContextFactory,
            orchestrator,
            daemon,
            _logBuffer,
            _clock,
            NullLogger<PeriodicSyncScheduler>.Instance);

        await using var bootstrapper = new SievraRuntimeBootstrapper(
            _workspace.DatabaseInitializer,
            _workspace.DbContextFactory,
            _clock,
            daemon,
            orchestrator,
            watcher,
            scheduler,
            _logBuffer,
            _stateNotifier,
            NullLogger<SievraRuntimeBootstrapper>.Instance,
            _workspace.AppPaths);

        await bootstrapper.StartAsync();

        // Stale *.lck files MUST already be gone BEFORE daemonService.StartAsync ran
        Assert.Equal(0, lockCountWhenDaemonStarted);
        Assert.False(File.Exists(lock1));
        Assert.False(File.Exists(lock2));
        Assert.True(File.Exists(lstFile));
        Assert.Contains(
            _logBuffer.GetLogs(SievraConstants.LogLevels.Warn),
            entry => entry.Message.Contains("Removed 2 stale bisync lock file(s)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SyncQueueWorker_TryExtractSafeBisyncLockFilePath_ValidatesContainmentAndAnsiWithSpaces()
    {
        var spacedWorkDir = _workspace.CreateSubFolder("Kevin Pratama", "Sievra", "bisync-workdir");
        var validLock = Path.Combine(spacedWorkDir, "D__Projects_App..gdrive_Backup.lck");
        var nonLock = Path.Combine(spacedWorkDir, "D__Projects_App..gdrive_Backup.lst");
        var outsideLock = Path.Combine(Directory.GetParent(spacedWorkDir)!.FullName, "outside.lck");
        var nestedDir = Directory.CreateDirectory(Path.Combine(spacedWorkDir, "nested")).FullName;
        var nestedLock = Path.Combine(nestedDir, "nested.lck");

        await File.WriteAllTextAsync(validLock, "lock");
        await File.WriteAllTextAsync(nonLock, "lst");
        await File.WriteAllTextAsync(outsideLock, "outside");
        await File.WriteAllTextAsync(nestedLock, "nested");

        // 1. Valid ANSI-colored error message with spaces in user folder
        var ansiMsg = $"\u001b[31mprior lock file found: {validLock}\u001b[0m";
        Assert.True(SyncQueueWorker.TryExtractSafeBisyncLockFilePath(ansiMsg, spacedWorkDir, out var extracted));
        Assert.Equal(Path.GetFullPath(validLock), extracted);

        // 2. Quoted path with trailing explanation
        var quotedMsg = $"ERROR : prior lock file found: \"{validLock}\" (please delete if stale)";
        Assert.True(SyncQueueWorker.TryExtractSafeBisyncLockFilePath(quotedMsg, spacedWorkDir, out var extractedQuoted));
        Assert.Equal(Path.GetFullPath(validLock), extractedQuoted);

        // 3. Path traversal ../outside.lck -> REJECTED
        var traversalPath = Path.Combine(spacedWorkDir, "..", "outside.lck");
        Assert.False(SyncQueueWorker.TryExtractSafeBisyncLockFilePath($"prior lock file found: {traversalPath}", spacedWorkDir, out _));

        // 4. Different directory -> REJECTED
        Assert.False(SyncQueueWorker.TryExtractSafeBisyncLockFilePath($"prior lock file found: {outsideLock}", spacedWorkDir, out _));

        // 5. Nested subdirectory inside workdir -> REJECTED (top-level only)
        Assert.False(SyncQueueWorker.TryExtractSafeBisyncLockFilePath($"prior lock file found: {nestedLock}", spacedWorkDir, out _));

        // 6. Non-.lck file -> REJECTED
        Assert.False(SyncQueueWorker.TryExtractSafeBisyncLockFilePath($"prior lock file found: {nonLock}", spacedWorkDir, out _));

        // 7. Missing file -> REJECTED
        var missingLock = Path.Combine(spacedWorkDir, "does-not-exist.lck");
        Assert.False(SyncQueueWorker.TryExtractSafeBisyncLockFilePath($"prior lock file found: {missingLock}", spacedWorkDir, out _));
    }

    [Fact]
    public async Task SyncQueueWorker_ExplicitResync_AutoDeletesStaleLockAndRetriesOnce_WhileNonResyncDoesNot()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();

        var localDir = _workspace.CreateSubFolder("resync-lock-local");
        var remote = new StorageRemote
        {
            DisplayName = "Drive",
            RcloneRemoteName = "gdrive-lock",
            ProviderType = SievraConstants.ProviderTypes.Drive
        };
        var resyncPair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "ResyncLockPair",
            LocalPath = localDir,
            RemoteSubPath = "ResyncLockPair",
            Direction = SievraConstants.SyncDirections.Bisync,
            RequiresResync = true,
            LastStatus = SievraConstants.SyncPairStatuses.ResyncRequired
        };

        var normalDir = _workspace.CreateSubFolder("normal-lock-local");
        var normalCompiled = _compiler.Compile(
            normalDir,
            autoWatchIgnoreFiles: true,
            enabledIgnoreTypes: SievraConstants.SupportedIgnoreFiles,
            enabledPresets: [],
            customRules: []);
        var normalPair = new SyncPair
        {
            StorageRemoteId = remote.Id,
            Name = "NormalLockPair",
            LocalPath = normalDir,
            RemoteSubPath = "NormalLockPair",
            Direction = SievraConstants.SyncDirections.Bisync,
            RequiresResync = false,
            SavedFilterHash = normalCompiled.Hash,
            LastStatus = SievraConstants.SyncPairStatuses.Synced
        };

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.StorageRemotes.Add(remote);
            db.SyncPairs.AddRange(resyncPair, normalPair);
            await db.SaveChangesAsync();
        }

        var resyncLockFile = Path.Combine(_workspace.AppPaths.BisyncWorkDir, "resync-pair..gdrive.lck");
        var normalLockFile = Path.Combine(_workspace.AppPaths.BisyncWorkDir, "normal-pair..gdrive.lck");
        await File.WriteAllTextAsync(resyncLockFile, "stale-resync-lock");
        await File.WriteAllTextAsync(normalLockFile, "stale-normal-lock");

        var rcClient = new FakeRcloneRcClient();
        var resyncAttempts = 0;
        rcClient.GetJobStatusHandler = (jobId, _) =>
        {
            // Jobs 1 & 2 belong to resyncPair; Job 3 belongs to normalPair
            if (jobId == 1)
            {
                resyncAttempts++;
                return Task.FromResult(Result<RcloneJobStatus>.Success(new RcloneJobStatus(
                    jobId,
                    Finished: true,
                    Success: false,
                    Error: $"\u001b[31mprior lock file found: {resyncLockFile}\u001b[0m",
                    DurationSeconds: 0.1)));
            }

            if (jobId == 2)
            {
                resyncAttempts++;
                return Task.FromResult(Result<RcloneJobStatus>.Success(new RcloneJobStatus(
                    jobId,
                    Finished: true,
                    Success: true,
                    Error: null,
                    DurationSeconds: 0.2)));
            }

            return Task.FromResult(Result<RcloneJobStatus>.Success(new RcloneJobStatus(
                jobId,
                Finished: true,
                Success: false,
                Error: $"\u001b[31mprior lock file found: {normalLockFile}\u001b[0m",
                DurationSeconds: 0.1)));
        };

        await using var worker = new SyncQueueWorker(
            _workspace.DbContextFactory,
            _workspace.AppPaths,
            _clock,
            _compiler,
            new FakeRcloneDaemonService(isRunning: true),
            rcClient,
            new DirtyPathTracker(),
            _logBuffer,
            _stateNotifier,
            NullLogger<SyncQueueWorker>.Instance);

        await worker.StartAsync();

        // 1. Explicit forceResync: true -> deletes stale lock, retries once with fresh group, ends Synced with 1 SyncLog
        await worker.EnqueueAsync(resyncPair.Id, forceResync: true);
        await WaitUntilAsync(() => !worker.IsPairQueuedOrRunning(resyncPair.Id) && rcClient.StartedJobs.Count >= 2);

        Assert.Equal(2, resyncAttempts);
        Assert.False(File.Exists(resyncLockFile));
        Assert.Equal(2, rcClient.DeletedStatsGroups.Count);
        Assert.NotEqual(rcClient.DeletedStatsGroups[0], rcClient.DeletedStatsGroups[1]);

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var refreshed = await db.SyncPairs.AsNoTracking().SingleAsync(p => p.Id == resyncPair.Id);
            Assert.Equal(SievraConstants.SyncPairStatuses.Synced, refreshed.LastStatus);
            Assert.False(refreshed.RequiresResync);
            Assert.Null(refreshed.LastError);

            var logs = await db.SyncLogs.AsNoTracking().Where(l => l.SyncPairId == resyncPair.Id).ToListAsync();
            Assert.Single(logs);
            Assert.Equal(SievraConstants.SyncLogStatuses.Success, logs[0].Status);
        }

        // 2. Non-resync (forceResync: false) -> MUST NOT delete lock file or retry, and strips ANSI from saved error
        await worker.EnqueueAsync(normalPair.Id, forceResync: false);
        await WaitUntilAsync(() => !worker.IsPairQueuedOrRunning(normalPair.Id) && rcClient.StartedJobs.Count >= 3);

        Assert.Equal(3, rcClient.StartedJobs.Count);
        Assert.True(File.Exists(normalLockFile));

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var refreshed = await db.SyncPairs.AsNoTracking().SingleAsync(p => p.Id == normalPair.Id);
            Assert.Equal(SievraConstants.SyncPairStatuses.Error, refreshed.LastStatus);
            Assert.NotNull(refreshed.LastError);
            Assert.DoesNotContain("\u001b[", refreshed.LastError!, StringComparison.Ordinal);
            Assert.Equal($"prior lock file found: {normalLockFile}", refreshed.LastError);

            var log = await db.SyncLogs.AsNoTracking().SingleAsync(l => l.SyncPairId == normalPair.Id);
            Assert.Equal(SievraConstants.SyncLogStatuses.Failed, log.Status);
            Assert.Equal($"prior lock file found: {normalLockFile}", log.Message);
        }

        await worker.StopAsync();
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class CallbackRcloneDaemonService(Action onStart) : IRcloneDaemonService
    {
        public bool IsRunning { get; private set; }
        public bool IsRcloneBinaryPresent => true;
        public string? RcloneVersion => "v1.68.2";
        public string? EndpointUrl => "http://127.0.0.1:55777";
        public string? EndpointDisplay => "127.0.0.1:55777";
        public int? ProcessId => 12345;
        public string? StartupError => null;
        public string? BasicAuthHeaderValue => "dGVzdDp0ZXN0";

        public Task<Result> StartAsync(CancellationToken ct = default)
        {
            onStart();
            IsRunning = true;
            return Task.FromResult(Result.Success());
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            IsRunning = false;
            return Task.FromResult(Result.Success());
        }

        public void NotifySystemResume(TimeSpan gracePeriod) { }
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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

    private static bool TryCreateDirectoryJunction(string junctionPath, string targetPath)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (proc is null)
            {
                return false;
            }

            proc.WaitForExit(5000);
            return proc.ExitCode == 0
                && Directory.Exists(junctionPath)
                && (File.GetAttributes(junctionPath) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose() => _workspace.Dispose();
}
