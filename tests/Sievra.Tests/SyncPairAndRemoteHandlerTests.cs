using System.Net;
using System.Text;
using Sievra.Contracts;
using Sievra.Contracts.DiskExplorer;
using Sievra.Contracts.IgnoreRules;
using Sievra.Contracts.Remotes;
using Sievra.Contracts.SyncPairs;
using Sievra.Features.DiskExplorer;
using Sievra.Features.IgnoreRules;
using Sievra.Features.Remotes;
using Sievra.Features.SyncPairs;
using Sievra.Infrastructure.Disk;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Tests;

public sealed class SyncPairAndRemoteHandlerTests : IDisposable
{
    private readonly TempTestWorkspace _workspace = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 12, 1, 0, 0, DateTimeKind.Utc));
    private readonly DaemonLogBuffer _logBuffer;
    private readonly DaemonStateNotifier _notifier = new();
    private readonly GitignoreToRcloneCompiler _compiler;

    public SyncPairAndRemoteHandlerTests()
    {
        _logBuffer = new DaemonLogBuffer(_clock);
        _compiler = new GitignoreToRcloneCompiler(_workspace.AppPaths);
    }

    [Fact]
    public async Task TC04_CreateSyncPair_BlocksExactParentAndChildOverlap_AllowsSibling()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-main", "drive");

        var projectsDir = _workspace.CreateSubFolder("Projects");
        var sievraDir = _workspace.CreateSubFolder("Projects", "Sievra");
        var sievraSrcDir = _workspace.CreateSubFolder("Projects", "Sievra", "src");
        var siblingDir = _workspace.CreateSubFolder("Projects", "Sievra2");

        var watcher = new FakeFileWatcherCoordinator();
        var orchestrator = new FakeSyncOrchestrator();
        var handler = new CreateSyncPairHandler(
            _workspace.DbContextFactory,
            _compiler,
            watcher,
            orchestrator,
            _logBuffer,
            _notifier,
            _clock);

        var created = await handler.HandleAsync(new CreateSyncPairCommand(
            remote.Id, sievraDir, "Backup/Sievra", "bisync", "none", "newer", 15, false));
        Assert.True(created.IsSuccess);

        // Exact duplicate (case-different)
        var exactDup = await handler.HandleAsync(new CreateSyncPairCommand(
            remote.Id, sievraDir.ToLowerInvariant(), "Backup/Dup", "bisync", "none", "newer", 15, false));
        Assert.True(exactDup.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ConflictOverlap, exactDup.Error!.Code);

        // Parent folder wrapping existing pair
        var parentOverlap = await handler.HandleAsync(new CreateSyncPairCommand(
            remote.Id, projectsDir, "Backup/Projects", "bisync", "none", "newer", 15, false));
        Assert.True(parentOverlap.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ConflictOverlap, parentOverlap.Error!.Code);

        // Child folder nested inside existing pair
        var childOverlap = await handler.HandleAsync(new CreateSyncPairCommand(
            remote.Id, sievraSrcDir, "Backup/Src", "bisync", "none", "newer", 15, false));
        Assert.True(childOverlap.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.ConflictOverlap, childOverlap.Error!.Code);

        // Sibling with shared prefix ("Sievra2" vs "Sievra") MUST succeed
        var siblingResult = await handler.HandleAsync(new CreateSyncPairCommand(
            remote.Id, siblingDir, "Backup/Sievra2", "bisync", "none", "newer", 15, false));
        Assert.True(siblingResult.IsSuccess);
    }

    [Fact]
    public async Task TC05_DeleteRemote_BlockedWhenActivePairExists_NeverCallsRcloneDelete()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("nas-synology", "smb");
        var folder = _workspace.CreateSubFolder("Work");

        var rcClient = new FakeRcloneRcClient();
        var daemon = new FakeRcloneDaemonService(isRunning: true);
        var watcher = new FakeFileWatcherCoordinator();
        var orchestrator = new FakeSyncOrchestrator();

        var createPair = new CreateSyncPairHandler(
            _workspace.DbContextFactory, _compiler, watcher, orchestrator, _logBuffer, _notifier, _clock);
        var pairResult = await createPair.HandleAsync(new CreateSyncPairCommand(
            remote.Id, folder, "Dev/Work", "bisync", "none", "newer", 15, false));
        Assert.True(pairResult.IsSuccess);

        var deleteRemote = new DeleteRemoteHandler(
            _workspace.DbContextFactory, daemon, rcClient, _logBuffer, _notifier);

        var blocked = await deleteRemote.HandleAsync(new DeleteRemoteCommand(remote.Id));
        Assert.True(blocked.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.RemoteInUse, blocked.Error!.Code);
        Assert.Equal(0, rcClient.DeleteConfigCallCount);

        // After deleting the SyncPair, deleting the remote succeeds and calls /config/delete
        var deletePair = new DeleteSyncPairHandler(
            _workspace.DbContextFactory, _compiler, orchestrator, watcher, new DirtyPathTracker(), _logBuffer, _notifier);
        var delPairRes = await deletePair.HandleAsync(new DeleteSyncPairCommand(pairResult.Value!.Id));
        Assert.True(delPairRes.IsSuccess);

        var allowed = await deleteRemote.HandleAsync(new DeleteRemoteCommand(remote.Id));
        Assert.True(allowed.IsSuccess);
        Assert.Equal(1, rcClient.DeleteConfigCallCount);
    }

    [Fact]
    public async Task TC06_TestRemoteConnection_FallsBackGracefullyToSupportsQuotaFalse()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("s3-vault", "smb");
        var daemon = new FakeRcloneDaemonService(isRunning: true);

        // Stub HTTP client where /operations/about returns HTTP 500 (unsupported),
        // and /operations/fsinfo returns HTTP 200.
        var stubHttp = new HttpClient(new StubAboutFallbackHandler());
        var realRcClient = new RcloneRcClient(stubHttp, daemon);

        var testHandler = new TestRemoteConnectionHandler(
            _workspace.DbContextFactory, daemon, realRcClient, _logBuffer, _notifier, _clock);

        var result = await testHandler.HandleAsync(new TestRemoteConnectionCommand(remote.Id));
        Assert.True(result.IsSuccess);
        Assert.False(result.Value!.SupportsQuota);
        Assert.Null(result.Value.QuotaTotalBytes);
        Assert.Null(result.Value.QuotaUsedBytes);
        Assert.Equal(SievraConstants.RemoteStatuses.Connected, result.Value.Status);
    }

    [Fact]
    public async Task TC06_DiskExplorer_EvaluatesStatuses_NullFolderSizes_AndHandlesInaccessiblePathsGracefully()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-main", "drive");
        var pairFolder = _workspace.CreateSubFolder("AppRepo");
        var binDir = _workspace.CreateSubFolder("AppRepo", "bin");
        _ = binDir;

        await File.WriteAllTextAsync(Path.Combine(pairFolder, ".gitignore"), "bin/\n*.tmp\n");
        await File.WriteAllTextAsync(Path.Combine(pairFolder, "debug.tmp"), "temp");
        await File.WriteAllTextAsync(Path.Combine(pairFolder, "README.conflict1.md"), "conflict");
        var syncedFile = Path.Combine(pairFolder, "Program.cs");
        await File.WriteAllTextAsync(syncedFile, "Console.WriteLine();");
        File.SetLastWriteTimeUtc(syncedFile, _clock.UtcNow.AddMinutes(-10));

        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.SyncPairs.Add(new SyncPair
            {
                StorageRemoteId = remote.Id,
                Name = "AppRepo",
                LocalPath = pairFolder,
                RemoteSubPath = "Backup/AppRepo",
                LastSyncedUtc = _clock.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var explorerHandler = new GetDirectoryContentsHandler(
            _workspace.DbContextFactory,
            new DiskExplorerService(),
            _compiler,
            new DirtyPathTracker());

        var contents = await explorerHandler.HandleAsync(new GetDirectoryContentsQuery(pairFolder));
        Assert.True(contents.IsSuccess);
        Assert.NotNull(contents.Value!.ActivePairId);

        var binEntry = contents.Value.Entries.Single(e => e.Name == "bin");
        Assert.True(binEntry.IsDirectory);
        Assert.Null(binEntry.SizeBytes); // Anti UI-freeze: folders never return computed size
        Assert.Equal(SievraConstants.FileItemStatuses.Ignored, binEntry.Status);
        Assert.Equal(".gitignore", binEntry.IgnoredBySource);

        var tmpEntry = contents.Value.Entries.Single(e => e.Name == "debug.tmp");
        Assert.Equal(SievraConstants.FileItemStatuses.Ignored, tmpEntry.Status);

        var conflictEntry = contents.Value.Entries.Single(e => e.Name == "README.conflict1.md");
        Assert.Equal(SievraConstants.FileItemStatuses.Conflict, conflictEntry.Status);

        var syncedEntry = contents.Value.Entries.Single(e => e.Name == "Program.cs");
        Assert.Equal(SievraConstants.FileItemStatuses.Synced, syncedEntry.Status);

        // Non-existent folder returns clean Result.Failure instead of throwing
        var missing = await explorerHandler.HandleAsync(new GetDirectoryContentsQuery(Path.Combine(_workspace.RootDir, "does-not-exist")));
        Assert.True(missing.IsFailure);
        Assert.Equal(SievraConstants.ErrorCodes.NotFound, missing.Error!.Code);

        // Unpaired directory marks entries as Local Only
        var unpairedDir = _workspace.CreateSubFolder("Unpaired");
        await File.WriteAllTextAsync(Path.Combine(unpairedDir, "notes.txt"), "hello");
        var unpairedRes = await explorerHandler.HandleAsync(new GetDirectoryContentsQuery(unpairedDir));
        Assert.True(unpairedRes.IsSuccess);
        Assert.Null(unpairedRes.Value!.ActivePairId);
        Assert.Equal(SievraConstants.FileItemStatuses.LocalOnly, unpairedRes.Value.Entries.Single().Status);
    }

    [Fact]
    public async Task IgnoreRulesHandlers_UpdateRules_MarksResyncRequired_AndEvaluatesTestFilterPath()
    {
        await _workspace.DatabaseInitializer.InitializeAsync();
        var remote = await SeedRemoteAsync("gdrive-rules", "drive");
        var folder = _workspace.CreateSubFolder("RuleProject");
        await File.WriteAllTextAsync(Path.Combine(folder, ".gitignore"), "*.env\n!keep.env\nbin/\nMakefile\n");

        var watcher = new FakeFileWatcherCoordinator();
        var orchestrator = new FakeSyncOrchestrator();
        var createPair = new CreateSyncPairHandler(
            _workspace.DbContextFactory, _compiler, watcher, orchestrator, _logBuffer, _notifier, _clock);
        var created = await createPair.HandleAsync(new CreateSyncPairCommand(
            remote.Id, folder, "Backup/RuleProject", "bisync", "none", "newer", 15, false));
        Assert.True(created.IsSuccess);
        var pairId = created.Value!.Id;

        // Simulate completed sync so SavedFilterHash is locked and RequiresResync is false
        await using (var db = await _workspace.DbContextFactory.CreateDbContextAsync())
        {
            var entity = await db.SyncPairs.FindAsync(pairId);
            entity!.SavedFilterHash = created.Value.CurrentFilterHash;
            entity.RequiresResync = false;
            entity.LastStatus = SievraConstants.SyncPairStatuses.Synced;
            await db.SaveChangesAsync();
        }

        // TestFilterPathHandler verifies TC-02 end-to-end through SQLite + compiler
        var tester = new TestFilterPathHandler(_workspace.DbContextFactory, _compiler);
        Assert.False((await tester.HandleAsync(new TestFilterPathQuery(pairId, "keep.env"))).Value!.IsIgnored);
        Assert.True((await tester.HandleAsync(new TestFilterPathQuery(pairId, "secret.env"))).Value!.IsIgnored);
        Assert.True((await tester.HandleAsync(new TestFilterPathQuery(pairId, "Makefile"))).Value!.IsIgnored);

        // UpdateIgnoreRulesHandler changes hash -> marks HashChanged = true and RequiresResync = true
        var updater = new UpdateIgnoreRulesHandler(
            _workspace.DbContextFactory, _compiler, watcher, _logBuffer, _notifier);
        var updated = await updater.HandleAsync(new UpdateIgnoreRulesCommand(
            pairId,
            AutoWatchIgnoreFiles: true,
            EnabledIgnoreTypes: [".gitignore"],
            EnabledPresets: ["*.tmp"],
            CustomRulesText: "secrets.txt\n!important.tmp"));
        Assert.True(updated.IsSuccess);
        Assert.True(updated.Value!.HashChanged);
        Assert.False((await tester.HandleAsync(new TestFilterPathQuery(pairId, "important.tmp"))).Value!.IsIgnored);
        Assert.True((await tester.HandleAsync(new TestFilterPathQuery(pairId, "other.tmp"))).Value!.IsIgnored);
        Assert.True((await tester.HandleAsync(new TestFilterPathQuery(pairId, "secrets.txt"))).Value!.IsIgnored);

        // QuickToggleIgnoreItemHandler toggles item ignore state cleanly
        var quickToggle = new QuickToggleIgnoreItemHandler(
            _workspace.DbContextFactory, _compiler, watcher, _logBuffer, _notifier);
        var toggledIgnore = await quickToggle.HandleAsync(new QuickToggleIgnoreItemCommand(pairId, "scratch.md", false));
        Assert.True(toggledIgnore.IsSuccess);
        Assert.True((await tester.HandleAsync(new TestFilterPathQuery(pairId, "scratch.md"))).Value!.IsIgnored);

        var toggledBack = await quickToggle.HandleAsync(new QuickToggleIgnoreItemCommand(pairId, "scratch.md", false));
        Assert.True(toggledBack.IsSuccess);
        Assert.False((await tester.HandleAsync(new TestFilterPathQuery(pairId, "scratch.md"))).Value!.IsIgnored);
    }

    private async Task<StorageRemote> SeedRemoteAsync(string rcloneName, string providerType)
    {
        var remote = new StorageRemote
        {
            DisplayName = rcloneName,
            RcloneRemoteName = rcloneName,
            ProviderType = providerType,
            HostDisplay = providerType == "smb" ? @"\\192.168.1.50\Backups" : "user@example.com"
        };

        await using var db = await _workspace.DbContextFactory.CreateDbContextAsync();
        db.StorageRemotes.Add(remote);
        await db.SaveChangesAsync();
        return remote;
    }

    public void Dispose() => _workspace.Dispose();

    private sealed class StubAboutFallbackHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/operations/about", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"error":"About call failed: not supported by backend"}""", Encoding.UTF8, "application/json")
                });
            }

            if (path.EndsWith("/operations/fsinfo", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"Name":"s3-vault","Root":"","Features":{"About":false}}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
