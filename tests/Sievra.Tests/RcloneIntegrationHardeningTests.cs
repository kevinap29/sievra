using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sievra.Contracts;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Sync;

namespace Sievra.Tests;

public sealed class RcloneIntegrationHardeningTests
{
    [Fact]
    public async Task RcloneRcClient_CreateConfigAsync_SendsExactApplicationJsonWithoutCharsetOrBom()
    {
        var capturedContentType = string.Empty;
        string? capturedCharSet = "unexpected";
        byte[]? capturedBodyBytes = null;
        Uri? capturedUri = null;

        using var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedContentType = req.Content?.Headers.ContentType?.ToString() ?? string.Empty;
            capturedCharSet = req.Content?.Headers.ContentType?.CharSet;
            capturedBodyBytes = req.Content is not null
                ? await req.Content.ReadAsByteArrayAsync(ct)
                : null;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = RcloneRcClient.CreateJsonContent("{}")
            };
        });

        using var httpClient = new HttpClient(handler);
        var daemon = new FakeRcloneDaemonService(isRunning: true);
        var rcClient = new RcloneRcClient(httpClient, daemon);

        var tokenJson = """{"access_token":"dummy-token","token_type":"Bearer"}""";
        var payload = RclonePayloadBuilder.BuildDriveConfigCreatePayload(
            "gdrive-main",
            tokenJson,
            customClientId: null,
            customClientSecret: null);

        var result = await rcClient.CreateConfigAsync(payload);

        Assert.True(result.IsSuccess);
        Assert.NotNull(capturedUri);
        Assert.Equal("/config/create", capturedUri!.AbsolutePath);

        // rclone RC HTTP server requires exact "application/json" without "; charset=utf-8"
        Assert.Equal("application/json", capturedContentType);
        Assert.Null(capturedCharSet);

        Assert.NotNull(capturedBodyBytes);
        Assert.True(capturedBodyBytes!.Length > 0);
        // Must NOT begin with UTF-8 BOM (0xEF, 0xBB, 0xBF)
        Assert.False(
            capturedBodyBytes.Length >= 3
            && capturedBodyBytes[0] == 0xEF
            && capturedBodyBytes[1] == 0xBB
            && capturedBodyBytes[2] == 0xBF);

        using var doc = JsonDocument.Parse(capturedBodyBytes);
        Assert.Equal("gdrive-main", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal("drive", doc.RootElement.GetProperty("type").GetString());
        var parameters = doc.RootElement.GetProperty("parameters");
        Assert.Equal("drive", parameters.GetProperty("scope").GetString());
        Assert.Equal(tokenJson, parameters.GetProperty("token").GetString());
    }

    [Fact]
    public async Task RcloneRcClient_ListFoldersAndJobStatus_HandlesNonBooleanJsonFieldsWithoutThrowing()
    {
        var responseJson = """
            {
              "list": [
                { "IsDir": null, "Name": "NullDir", "Path": "NullDir" },
                { "IsDir": "true", "Name": "StringDir", "Path": "StringDir" },
                { "IsDir": false, "Name": "readme.md", "Path": "readme.md" },
                { "IsDir": true, "Name": "Projects", "Path": "Work/Projects" },
                { "IsDir": true, "Name": 12345, "Path": "InvalidName" }
              ]
            }
            """;

        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/operations/list")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = RcloneRcClient.CreateJsonContent(responseJson)
                });
            }

            if (req.RequestUri.AbsolutePath == "/job/status")
            {
                const string malformedStatus = """
                    {
                      "finished": null,
                      "success": "true",
                      "error": 404,
                      "duration": "not-a-number"
                    }
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = RcloneRcClient.CreateJsonContent(malformedStatus)
                });
            }

            if (req.RequestUri.AbsolutePath == "/core/stats")
            {
                const string malformedStats = """
                    {
                      "bytes": 1024,
                      "totalBytes": 2048,
                      "speed": "fast",
                      "transfers": 1,
                      "totalTransfers": 2,
                      "errors": 0,
                      "transferring": [
                        { "name": 999 },
                        { "name": null },
                        { "name": "video.mp4" }
                      ]
                    }
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = RcloneRcClient.CreateJsonContent(malformedStats)
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var httpClient = new HttpClient(handler);
        var rcClient = new RcloneRcClient(httpClient, new FakeRcloneDaemonService(isRunning: true));

        var foldersResult = await rcClient.ListFoldersAsync("gdrive:", "Work");
        Assert.True(foldersResult.IsSuccess);
        var folder = Assert.Single(foldersResult.Value!);
        Assert.Equal("Projects", folder.Name);
        Assert.Equal("Work/Projects", folder.Path);

        var statusResult = await rcClient.GetJobStatusAsync(42);
        Assert.True(statusResult.IsSuccess);
        Assert.Equal(42, statusResult.Value!.JobId);
        Assert.False(statusResult.Value.Finished);
        Assert.False(statusResult.Value.Success);
        Assert.Null(statusResult.Value.Error);
        Assert.Equal(0d, statusResult.Value.DurationSeconds);

        var statsResult = await rcClient.GetCoreStatsAsync("job/test");
        Assert.True(statsResult.IsSuccess);
        Assert.Equal(1024, statsResult.Value!.Bytes);
        Assert.Equal(2048, statsResult.Value.TotalBytes);
        Assert.Equal(0d, statsResult.Value.SpeedBytesPerSecond);
        Assert.Equal("video.mp4", statsResult.Value.CurrentFile);
    }

    [Fact]
    public async Task RcloneRcClient_MakeDirectoryAsync_NormalizesBackslashesAndLeadingTrailingSlashes()
    {
        string? capturedRemote = null;
        string? capturedContentType = null;

        using var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedContentType = req.Content?.Headers.ContentType?.ToString();
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            capturedRemote = doc.RootElement.GetProperty("remote").GetString();

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = RcloneRcClient.CreateJsonContent("{}")
            };
        });

        using var httpClient = new HttpClient(handler);
        var rcClient = new RcloneRcClient(httpClient, new FakeRcloneDaemonService(isRunning: true));

        var result = await rcClient.MakeDirectoryAsync("gdrive:", @"\Backup\2026\Sievra\");

        Assert.True(result.IsSuccess);
        Assert.Equal("application/json", capturedContentType);
        Assert.Equal("Backup/2026/Sievra", capturedRemote);
    }

    [Fact]
    public void RclonePayloadBuilder_BuildGroupNameAndNestedSmbShares_WorkAsExpected()
    {
        var pairId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var run1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var run2 = Guid.Parse("22222222-2222-2222-2222-222222222222");

        // Backward-compatible default (no RunId)
        Assert.Equal($"job/{pairId:D}", RclonePayloadBuilder.BuildGroupName(pairId));

        // Unique per-run group prevents /core/stats accumulation across repeated runs
        var group1 = RclonePayloadBuilder.BuildGroupName(pairId, run1);
        var group2 = RclonePayloadBuilder.BuildGroupName(pairId, run2);
        Assert.Equal($"job/{pairId:D}/{run1:N}", group1);
        Assert.Equal($"job/{pairId:D}/{run2:N}", group2);
        Assert.NotEqual(group1, group2);

        var payload = RclonePayloadBuilder.BuildSyncPayload(new SyncPayloadOptions(
            SyncPairId: pairId,
            LocalPath: @"D:\Projects\Sievra",
            RcloneRemoteName: "nas-smb",
            ProviderType: SievraConstants.ProviderTypes.Smb,
            HostDisplay: @"\\192.168.1.50\Backups/Projects",
            RemoteSubPath: "Sievra",
            Direction: SievraConstants.SyncDirections.UploadCopy,
            ConflictPolicy: SievraConstants.ConflictPolicies.None,
            InitialResyncMode: SievraConstants.ResyncModes.Newer,
            IsResync: false,
            FilterFilePath: @"C:\filters.txt",
            BisyncWorkDir: @"C:\work",
            CheckAccess: false,
            RunId: run1));

        Assert.Equal(group1, payload.GroupName);
        Assert.Equal(group1, payload.Body["_group"]);
        Assert.Equal("nas-smb:Backups/Projects/Sievra", payload.RemoteFullPath);

        // Nested SMB share preservation + deduplication
        Assert.Equal("Backups/Projects", RclonePayloadBuilder.ExtractSmbShareName(@"\\192.168.1.50\Backups\Projects"));
        Assert.Equal("Backups/Projects", RclonePayloadBuilder.ExtractSmbShareName(@"\\192.168.1.50\Backups/Projects"));
        Assert.Equal(
            "nas-smb:Backups/Projects",
            RclonePayloadBuilder.BuildRemoteFullPath("nas-smb", SievraConstants.ProviderTypes.Smb, @"\\192.168.1.50\Backups/Projects", ""));
        Assert.Equal(
            "nas-smb:Backups/Projects/Sievra",
            RclonePayloadBuilder.BuildRemoteFullPath("nas-smb", SievraConstants.ProviderTypes.Smb, @"\\192.168.1.50\Backups/Projects", "Backups/Projects/Sievra"));
    }

    [Fact]
    public async Task SyncQueueWorker_LocalUsbBisync_CheckAccessFollowsRcloneTestMarkerAndUsesUniqueGroupPerRun()
    {
        using var workspace = new TempTestWorkspace();
        await workspace.DatabaseInitializer.InitializeAsync();

        var clock = new FakeClock(new DateTime(2026, 12, 12, 6, 30, 0, DateTimeKind.Utc));
        var logBuffer = new DaemonLogBuffer(clock);
        var notifier = new DaemonStateNotifier();
        var dirtyTracker = new DirtyPathTracker();
        var compiler = new GitignoreToRcloneCompiler(workspace.AppPaths);

        var localDir = workspace.CreateSubFolder("LocalProject");
        var usbRoot = workspace.CreateSubFolder("UsbDrive");
        var expectedRemoteDir = Path.Combine(usbRoot, "Mirror", "LocalProject");

        var remote = new StorageRemote
        {
            DisplayName = "USB Mirror",
            RcloneRemoteName = "usb-mirror",
            ProviderType = SievraConstants.ProviderTypes.Local,
            HostDisplay = usbRoot
        };

        var pair = new SyncPair
        {
            StorageRemote = remote,
            Name = "LocalProject -> USB",
            LocalPath = localDir,
            RemoteSubPath = "Mirror/LocalProject",
            Direction = SievraConstants.SyncDirections.Bisync,
            ConflictPolicy = SievraConstants.ConflictPolicies.Newer,
            InitialResyncMode = SievraConstants.ResyncModes.Newer,
            RequiresResync = true,
            LastStatus = SievraConstants.SyncPairStatuses.Pending
        };

        await using (var db = await workspace.DbContextFactory.CreateDbContextAsync())
        {
            db.StorageRemotes.Add(remote);
            db.SyncPairs.Add(pair);
            await db.SaveChangesAsync();
        }

        var rcClient = new FakeRcloneRcClient();
        var daemon = new FakeRcloneDaemonService(isRunning: true);
        await using var worker = new SyncQueueWorker(
            workspace.DbContextFactory,
            workspace.AppPaths,
            clock,
            compiler,
            daemon,
            rcClient,
            dirtyTracker,
            logBuffer,
            notifier,
            NullLogger<SyncQueueWorker>.Instance);

        await worker.StartAsync();

        // Run #1: Neither side has RCLONE_TEST -> checkAccess MUST be false (avoids bisync abort)
        await RunSingleSyncAndWaitAsync(worker, pair.Id, forceResync: true);
        var run1 = Assert.Single(rcClient.StartedJobs);
        Assert.Equal("/sync/bisync", run1.Endpoint);
        Assert.Equal(false, run1.Payload["checkAccess"]);
        var group1 = Assert.IsType<string>(run1.Payload["_group"]);
        Assert.StartsWith($"job/{pair.Id:D}/", group1, StringComparison.Ordinal);
        Assert.True(Directory.Exists(expectedRemoteDir));

        // Run #2: RCLONE_TEST only on local side -> checkAccess MUST still be false; _group MUST be unique
        await File.WriteAllTextAsync(Path.Combine(localDir, "RCLONE_TEST"), "marker");
        await RunSingleSyncAndWaitAsync(worker, pair.Id, forceResync: false);
        Assert.Equal(2, rcClient.StartedJobs.Count);
        var run2 = rcClient.StartedJobs[1];
        Assert.Equal(false, run2.Payload["checkAccess"]);
        var group2 = Assert.IsType<string>(run2.Payload["_group"]);
        Assert.StartsWith($"job/{pair.Id:D}/", group2, StringComparison.Ordinal);
        Assert.NotEqual(group1, group2);

        // Run #3: RCLONE_TEST present on BOTH sides -> checkAccess MUST be true; _group MUST be unique
        await File.WriteAllTextAsync(Path.Combine(expectedRemoteDir, "RCLONE_TEST"), "marker");
        await RunSingleSyncAndWaitAsync(worker, pair.Id, forceResync: false);
        Assert.Equal(3, rcClient.StartedJobs.Count);
        var run3 = rcClient.StartedJobs[2];
        Assert.Equal(true, run3.Payload["checkAccess"]);
        var group3 = Assert.IsType<string>(run3.Payload["_group"]);
        Assert.StartsWith($"job/{pair.Id:D}/", group3, StringComparison.Ordinal);
        Assert.NotEqual(group1, group3);
        Assert.NotEqual(group2, group3);

        await worker.StopAsync();

        // Verify SyncLogs persisted for all 3 runs and match the unique RunId suffix in _group
        await using var verifyDb = await workspace.DbContextFactory.CreateDbContextAsync();
        var logIds = await verifyDb.SyncLogs
            .AsNoTracking()
            .Where(l => l.SyncPairId == pair.Id)
            .Select(l => l.Id)
            .ToListAsync();
        Assert.Equal(3, logIds.Count);
        Assert.Contains(logIds, id => group1 == $"job/{pair.Id:D}/{id:N}");
        Assert.Contains(logIds, id => group2 == $"job/{pair.Id:D}/{id:N}");
        Assert.Contains(logIds, id => group3 == $"job/{pair.Id:D}/{id:N}");
    }

    [Fact]
    public void RcloneOAuthService_SanitizeOAuthProcessEnvironment_RemovesDriveAndConfigVarsCaseInsensitively()
    {
        Assert.Throws<ArgumentNullException>(() => RcloneOAuthService.SanitizeOAuthProcessEnvironment(null!));

        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["RCLONE_DRIVE_CLIENT_ID"] = "host-client-id",
            ["rclone_drive_client_secret"] = "host-client-secret",
            ["RCLONE_CONFIG_PASS"] = "host-config-pass",
            ["rclone_password_command"] = "pass show rclone",
            ["Rclone_Config_Pass_File"] = @"C:\secrets\pass.txt",
            ["RCLONE_PASSWORD_CHANGE"] = "1",
            ["PATH"] = @"C:\Windows\System32",
            ["TEMP"] = @"C:\Temp"
        };

        RcloneOAuthService.SanitizeOAuthProcessEnvironment(env);

        Assert.DoesNotContain(env.Keys, k => k.Equals("RCLONE_DRIVE_CLIENT_ID", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(env.Keys, k => k.Equals("RCLONE_DRIVE_CLIENT_SECRET", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(env.Keys, k => k.Equals("RCLONE_CONFIG_PASS", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(env.Keys, k => k.Equals("RCLONE_PASSWORD_COMMAND", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(env.Keys, k => k.Equals("RCLONE_CONFIG_PASS_FILE", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(env.Keys, k => k.Equals("RCLONE_PASSWORD_CHANGE", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(@"C:\Windows\System32", env["PATH"]);
        Assert.Equal(@"C:\Temp", env["TEMP"]);
    }

    [Fact]
    public async Task RcloneOAuthService_ReadBoundedStreamAsync_CapsOversizedOutputAndDrainsToEof()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            RcloneOAuthService.ReadBoundedStreamAsync(null!, 128));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            RcloneOAuthService.ReadBoundedStreamAsync(new StringReader("abc"), -1));

        // 1. Small stream under budget returns verbatim
        const string smallText = "--->{\"access_token\":\"ok\"}<---End paste";
        var smallResult = await RcloneOAuthService.ReadBoundedStreamAsync(new StringReader(smallText), 1024);
        Assert.Equal(smallText, smallResult);

        // 2. Oversized stream caps captured bytes cleanly and drains full reader to EOF
        var oversized = new string('A', 20_000);
        using var reader = new StringReader(oversized);
        var capped = await RcloneOAuthService.ReadBoundedStreamAsync(reader, 256);

        Assert.Equal(256, System.Text.Encoding.UTF8.GetByteCount(capped));
        Assert.Equal(-1, reader.Peek()); // Fully drained to EOF
    }

    private static async Task RunSingleSyncAndWaitAsync(SyncQueueWorker worker, Guid pairId, bool forceResync)
    {
        var tcs = new TaskCompletionSource<PairSyncStateChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(PairSyncStateChangedEventArgs args)
        {
            if (args.SyncPairId == pairId)
            {
                tcs.TrySetResult(args);
            }
        }

        worker.PairSyncStateChanged += Handler;
        try
        {
            await worker.EnqueueAsync(pairId, forceResync);
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            worker.PairSyncStateChanged -= Handler;
        }
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> sendAsync) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => sendAsync(request, cancellationToken);
    }
}
