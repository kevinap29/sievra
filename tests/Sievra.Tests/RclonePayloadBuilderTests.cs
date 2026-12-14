using Sievra.Contracts;
using Sievra.Infrastructure.Rclone;
using Sievra.Infrastructure.Security;
using Sievra.Infrastructure.Sync;

namespace Sievra.Tests;

public sealed class RclonePayloadBuilderTests
{
    [Fact]
    public void BuildSyncPayload_Bisync_IncludesAsyncGroupFiltersWorkdirAndConditionalResyncMode()
    {
        var pairId = Guid.Parse("11111111-2222-3333-4444-555555555555");

        var initialResync = RclonePayloadBuilder.BuildSyncPayload(new SyncPayloadOptions(
            SyncPairId: pairId,
            LocalPath: @"D:\Projects\Sievra",
            RcloneRemoteName: "gdrive-utama",
            ProviderType: SievraConstants.ProviderTypes.Drive,
            HostDisplay: "user@gmail.com",
            RemoteSubPath: "Backup/Sievra",
            Direction: SievraConstants.SyncDirections.Bisync,
            ConflictPolicy: SievraConstants.ConflictPolicies.None,
            InitialResyncMode: SievraConstants.ResyncModes.Newer,
            IsResync: true,
            FilterFilePath: @"C:\AppData\filters-1111.txt",
            BisyncWorkDir: @"C:\AppData\bisync-workdir",
            CheckAccess: false));

        Assert.Equal("/sync/bisync", initialResync.Endpoint);
        Assert.Equal("job/11111111-2222-3333-4444-555555555555", initialResync.GroupName);
        Assert.Equal("gdrive-utama:Backup/Sievra", initialResync.RemoteFullPath);
        Assert.Equal(true, initialResync.Body["_async"]);
        Assert.Equal(initialResync.GroupName, initialResync.Body["_group"]);
        Assert.Equal(@"C:\AppData\filters-1111.txt", initialResync.Body["filtersFile"]);
        Assert.Equal(@"C:\AppData\bisync-workdir", initialResync.Body["workdir"]);
        Assert.Equal(true, initialResync.Body["resilient"]);
        Assert.Equal(true, initialResync.Body["recover"]);
        Assert.Equal("15m", initialResync.Body["maxLock"]);
        Assert.Equal(50, initialResync.Body["maxDelete"]);
        Assert.Equal(true, initialResync.Body["resync"]);
        Assert.Equal("newer", initialResync.Body["resyncMode"]);
        var bisyncFilter = Assert.IsType<Dictionary<string, object?>>(initialResync.Body["_filter"]);
        Assert.Equal(true, bisyncFilter["IgnoreCase"]);
        Assert.False(bisyncFilter.ContainsKey("FilterFrom"));
        Assert.False(bisyncFilter.ContainsKey("FilterRule"));

        // Normal bisync (IsResync = false) must omit resyncMode to avoid rclone CLI flag conflict
        var incremental = RclonePayloadBuilder.BuildSyncPayload(new SyncPayloadOptions(
            SyncPairId: pairId,
            LocalPath: @"D:\Projects\Sievra",
            RcloneRemoteName: "usb-backup",
            ProviderType: SievraConstants.ProviderTypes.Local,
            HostDisplay: @"E:\Backups",
            RemoteSubPath: "Sievra",
            Direction: SievraConstants.SyncDirections.Bisync,
            ConflictPolicy: SievraConstants.ConflictPolicies.Newer,
            InitialResyncMode: SievraConstants.ResyncModes.Newer,
            IsResync: false,
            FilterFilePath: @"C:\AppData\filters-1111.txt",
            BisyncWorkDir: @"C:\AppData\bisync-workdir",
            CheckAccess: true));

        Assert.Equal(false, incremental.Body["resync"]);
        Assert.Equal(50, incremental.Body["maxDelete"]);
        Assert.False(incremental.Body.ContainsKey("resyncMode"));
        Assert.Equal(true, incremental.Body["checkAccess"]);
        Assert.Equal(@"E:\Backups\Sievra", incremental.RemoteFullPath);
        Assert.Equal(@"E:\Backups\Sievra", incremental.Body["path2"]);
    }

    [Fact]
    public void BuildSyncPayload_OneWayDirections_UseCorrectEndpointsAndFilterFrom()
    {
        var pairId = Guid.NewGuid();
        var filterFile = @"C:\filters.txt";

        var uploadCopy = RclonePayloadBuilder.BuildSyncPayload(new SyncPayloadOptions(
            pairId, @"D:\Docs", "nas-smb", "smb", @"\\192.168.1.50\Backups", "Docs",
            SievraConstants.SyncDirections.UploadCopy, "none", "newer", false, filterFile, @"C:\work", false));

        Assert.Equal("/sync/copy", uploadCopy.Endpoint);
        Assert.Equal(@"D:\Docs", uploadCopy.Body["srcFs"]);
        Assert.Equal("nas-smb:Backups/Docs", uploadCopy.Body["dstFs"]);
        Assert.Equal(true, uploadCopy.Body["_async"]);
        var copyFilter = Assert.IsType<Dictionary<string, object?>>(uploadCopy.Body["_filter"]);
        var filterFrom = Assert.IsType<string[]>(copyFilter["FilterFrom"]);
        Assert.Single(filterFrom, filterFile);
        Assert.Equal(true, copyFilter["IgnoreCase"]);

        var uploadMirror = RclonePayloadBuilder.BuildSyncPayload(new SyncPayloadOptions(
            pairId, @"D:\Docs", "gdrive-1", "drive", null, "Docs",
            SievraConstants.SyncDirections.UploadMirror, "none", "newer", false, filterFile, @"C:\work", false));

        Assert.Equal("/sync/sync", uploadMirror.Endpoint);
        Assert.Equal(@"D:\Docs", uploadMirror.Body["srcFs"]);
        Assert.Equal("gdrive-1:Docs", uploadMirror.Body["dstFs"]);

        var downloadMirror = RclonePayloadBuilder.BuildSyncPayload(new SyncPayloadOptions(
            pairId, @"D:\Docs", "gdrive-1", "drive", null, "Docs",
            SievraConstants.SyncDirections.DownloadMirror, "none", "newer", false, filterFile, @"C:\work", false));

        Assert.Equal("/sync/sync", downloadMirror.Endpoint);
        Assert.Equal("gdrive-1:Docs", downloadMirror.Body["srcFs"]);
        Assert.Equal(@"D:\Docs", downloadMirror.Body["dstFs"]);
    }

    [Fact]
    public void TC07_SecurityGuards_SmbObscure_NoCliSecrets_NoRcNoAuth_AndLogScrubbing()
    {
        // 1. SMB config/create includes opt.obscure = true
        var smbPayload = RclonePayloadBuilder.BuildSmbConfigCreatePayload(
            "nas-synology", "192.168.1.50", 445, "backupuser", "SuperSecretPass!", "WORKGROUP");

        var opt = Assert.IsType<Dictionary<string, object?>>(smbPayload["opt"]);
        Assert.Equal(true, opt["obscure"]);
        var parameters = Assert.IsType<Dictionary<string, object?>>(smbPayload["parameters"]);
        Assert.Equal("192.168.1.50", parameters["host"]);
        Assert.Equal("WORKGROUP", parameters["domain"]);

        // 2. rcd CLI args bind 127.0.0.1:<port>, NEVER pass --rc-no-auth or credentials
        var args = RclonePayloadBuilder.BuildRcdStartArguments(54321, @"C:\Users\Test\AppData\Local\Sievra\rclone.conf");
        Assert.Contains("rcd", args);
        Assert.Contains("127.0.0.1:54321", args);
        Assert.DoesNotContain(args, a => a.Contains("no-auth", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(args, a => a.Contains("rc-pass", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(args, a => a.Contains("rc-user", StringComparison.OrdinalIgnoreCase));

        // 3. DaemonLogBuffer scrubs accidental secret patterns
        var buffer = new DaemonLogBuffer(new FakeClock(DateTime.UtcNow));
        buffer.Add("Info", """token={"access_token":"ya29.secret","refresh_token":"1//secret"} RCLONE_RC_PASS=mysecret""");
        var logged = buffer.GetLogs().Single().Message;
        Assert.DoesNotContain("ya29.secret", logged);
        Assert.DoesNotContain("1//secret", logged);
        Assert.DoesNotContain("mysecret", logged);
    }

    [Fact]
    public async Task TC07_DpapiKeyStore_ProtectsMasterKeyOnWindows_AndRoundTrips()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var workspace = new TempTestWorkspace();
        var store = new DpapiKeyStore(workspace.AppPaths);

        var key1 = await store.GetOrCreateMasterKeyAsync();
        var key2 = await store.GetOrCreateMasterKeyAsync();

        Assert.False(string.IsNullOrWhiteSpace(key1));
        Assert.Equal(key1, key2);
        Assert.True(File.Exists(workspace.AppPaths.MasterKeyPath));

        // Stored bytes must be DPAPI-encrypted, NOT plaintext master key
        var rawFileText = await File.ReadAllTextAsync(workspace.AppPaths.MasterKeyPath);
        Assert.DoesNotContain(key1, rawFileText, StringComparison.Ordinal);
    }
}
