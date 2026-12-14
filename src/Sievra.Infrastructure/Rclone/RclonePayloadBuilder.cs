using System.Globalization;
using Sievra.Contracts;

namespace Sievra.Infrastructure.Rclone;

public sealed record SyncPayloadOptions(
    Guid SyncPairId,
    string LocalPath,
    string RcloneRemoteName,
    string ProviderType,
    string? HostDisplay,
    string RemoteSubPath,
    string Direction,
    string ConflictPolicy,
    string InitialResyncMode,
    bool IsResync,
    string FilterFilePath,
    string BisyncWorkDir,
    bool CheckAccess,
    Guid? RunId = null);

public sealed record RcloneSyncRequestPayload(
    string Endpoint,
    string GroupName,
    string RemoteFullPath,
    Dictionary<string, object?> Body);

public static class RclonePayloadBuilder
{
    public const int DefaultBisyncMaxDeletePercent = 50;

    public static string BuildGroupName(Guid syncPairId, Guid? runId = null) =>
        runId.HasValue
            ? $"job/{syncPairId:D}/{runId.Value:N}"
            : $"job/{syncPairId:D}";

    public static string BuildRemoteFullPath(
        string rcloneRemoteName,
        string providerType,
        string? hostDisplay,
        string? remoteSubPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rcloneRemoteName);

        var cleanedSub = (remoteSubPath ?? string.Empty).Replace('\\', '/').Trim('/');

        // For Local / USB remotes, address the filesystem path directly so remotes added while
        // rclone rcd was offline work seamlessly without requiring an rclone.conf alias section.
        if (string.Equals(providerType, SievraConstants.ProviderTypes.Local, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(hostDisplay))
        {
            var baseDir = hostDisplay.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (baseDir.Length == 2 && char.IsLetter(baseDir[0]) && baseDir[1] == ':')
            {
                baseDir += Path.DirectorySeparatorChar;
            }

            if (string.IsNullOrEmpty(cleanedSub))
            {
                return baseDir;
            }

            if (cleanedSub.IndexOfAny(['\0', ':', '*', '?', '"', '<', '>', '|']) >= 0
                || cleanedSub.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(s => s.Trim() is "." or ".."))
            {
                throw new ArgumentException(
                    $"Remote subfolder path '{remoteSubPath}' is invalid or attempts path traversal.",
                    nameof(remoteSubPath));
            }

            var subOsPath = cleanedSub.Replace('/', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(subOsPath))
            {
                throw new ArgumentException(
                    $"Remote subfolder path '{remoteSubPath}' must be relative.",
                    nameof(remoteSubPath));
            }

            return Path.Combine(baseDir, subOsPath);
        }

        // For SMB remotes, rclone uses "remoteName:ShareName/SubPath".
        // Extract ShareName from HostDisplay ("\\host\ShareName") if not already prefixed.
        if (string.Equals(providerType, SievraConstants.ProviderTypes.Smb, StringComparison.OrdinalIgnoreCase))
        {
            var shareName = ExtractSmbShareName(hostDisplay);
            if (!string.IsNullOrEmpty(shareName))
            {
                if (string.IsNullOrEmpty(cleanedSub))
                {
                    cleanedSub = shareName;
                }
                else if (!cleanedSub.Equals(shareName, StringComparison.OrdinalIgnoreCase)
                         && !cleanedSub.StartsWith(shareName + "/", StringComparison.OrdinalIgnoreCase))
                {
                    cleanedSub = $"{shareName}/{cleanedSub}";
                }
            }
        }

        return string.IsNullOrEmpty(cleanedSub)
            ? $"{rcloneRemoteName}:"
            : $"{rcloneRemoteName}:{cleanedSub}";
    }

    public static string BuildRemoteRootFsSpec(
        string rcloneRemoteName,
        string providerType,
        string? hostDisplay)
        => BuildRemoteFullPath(rcloneRemoteName, providerType, hostDisplay, string.Empty);

    public static RcloneSyncRequestPayload BuildSyncPayload(SyncPayloadOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var group = BuildGroupName(options.SyncPairId, options.RunId);
        var remoteFull = BuildRemoteFullPath(
            options.RcloneRemoteName,
            options.ProviderType,
            options.HostDisplay,
            options.RemoteSubPath);

        var direction = options.Direction.ToLowerInvariant();

        if (direction == SievraConstants.SyncDirections.Bisync)
        {
            var body = new Dictionary<string, object?>
            {
                ["path1"] = options.LocalPath,
                ["path2"] = remoteFull,
                ["filtersFile"] = options.FilterFilePath,
                ["workdir"] = options.BisyncWorkDir,
                ["resilient"] = true,
                ["recover"] = true,
                ["maxLock"] = "15m",
                ["maxDelete"] = DefaultBisyncMaxDeletePercent,
                ["conflictResolve"] = options.ConflictPolicy,
                ["resync"] = options.IsResync,
                ["checkAccess"] = options.CheckAccess,
                ["_filter"] = new Dictionary<string, object?>
                {
                    ["IgnoreCase"] = true
                },
                ["_async"] = true,
                ["_group"] = group
            };

            if (options.IsResync)
            {
                body["resyncMode"] = options.InitialResyncMode;
            }

            return new RcloneSyncRequestPayload("/sync/bisync", group, remoteFull, body);
        }

        var (endpoint, srcFs, dstFs) = direction switch
        {
            SievraConstants.SyncDirections.UploadCopy => ("/sync/copy", options.LocalPath, remoteFull),
            SievraConstants.SyncDirections.UploadMirror => ("/sync/sync", options.LocalPath, remoteFull),
            SievraConstants.SyncDirections.DownloadCopy => ("/sync/copy", remoteFull, options.LocalPath),
            SievraConstants.SyncDirections.DownloadMirror => ("/sync/sync", remoteFull, options.LocalPath),
            _ => throw new ArgumentOutOfRangeException(nameof(options), $"Unsupported sync direction '{options.Direction}'.")
        };

        var oneWayBody = new Dictionary<string, object?>
        {
            ["srcFs"] = srcFs,
            ["dstFs"] = dstFs,
            ["_filter"] = new Dictionary<string, object?>
            {
                ["FilterFrom"] = new[] { options.FilterFilePath },
                ["IgnoreCase"] = true
            },
            ["_async"] = true,
            ["_group"] = group
        };

        return new RcloneSyncRequestPayload(endpoint, group, remoteFull, oneWayBody);
    }

    public static Dictionary<string, object?> BuildSmbConfigCreatePayload(
        string remoteName,
        string host,
        int port,
        string username,
        string password,
        string? domain)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteName);
        ArgumentException.ThrowIfNullOrWhiteSpace(host);

        var parameters = new Dictionary<string, object?>
        {
            ["host"] = host.Trim(),
            ["port"] = (port > 0 ? port : 445).ToString(),
            ["user"] = username.Trim(),
            ["pass"] = password
        };

        if (!string.IsNullOrWhiteSpace(domain))
        {
            parameters["domain"] = domain.Trim();
        }

        return new Dictionary<string, object?>
        {
            ["name"] = remoteName,
            ["type"] = "smb",
            ["parameters"] = parameters,
            ["opt"] = new Dictionary<string, object?>
            {
                ["obscure"] = true
            }
        };
    }

    public static Dictionary<string, object?> BuildDriveConfigCreatePayload(
        string remoteName,
        string tokenJson,
        string? customClientId,
        string? customClientSecret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteName);
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenJson);

        var parameters = new Dictionary<string, object?>
        {
            ["scope"] = "drive",
            ["token"] = tokenJson
        };

        if (!string.IsNullOrWhiteSpace(customClientId))
        {
            parameters["client_id"] = customClientId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(customClientSecret))
        {
            parameters["client_secret"] = customClientSecret.Trim();
        }

        return new Dictionary<string, object?>
        {
            ["name"] = remoteName,
            ["type"] = "drive",
            ["parameters"] = parameters
        };
    }

    public static Dictionary<string, object?> BuildLocalAliasConfigCreatePayload(
        string remoteName,
        string folderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteName);
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);

        return new Dictionary<string, object?>
        {
            ["name"] = remoteName,
            ["type"] = "alias",
            ["parameters"] = new Dictionary<string, object?>
            {
                ["remote"] = folderPath
            }
        };
    }

    /// <summary>
    /// Builds safe CLI arguments for short-lived <c>rclone --dry-run --use-json-log</c> preview invocations.
    /// NEVER includes credentials or secrets (RCLONE_CONFIG_PASS is passed strictly via ProcessStartInfo.Environment).
    /// </summary>
    public static IReadOnlyList<string> BuildDryRunCliArguments(
        SyncPayloadOptions options,
        string rcloneConfigPath)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(rcloneConfigPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.LocalPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.FilterFilePath);

        var remoteFull = BuildRemoteFullPath(
            options.RcloneRemoteName,
            options.ProviderType,
            options.HostDisplay,
            options.RemoteSubPath);

        var direction = options.Direction.ToLowerInvariant();

        if (direction == SievraConstants.SyncDirections.Bisync)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(options.BisyncWorkDir);

            var args = new List<string>
            {
                "bisync",
                options.LocalPath,
                remoteFull,
                "--dry-run",
                "--use-json-log",
                "--log-level", "NOTICE",
                "--stats", "0",
                "--config", rcloneConfigPath,
                "--filters-file", options.FilterFilePath,
                "--workdir", options.BisyncWorkDir,
                "--ignore-case",
                "--resilient",
                "--recover",
                "--max-lock", "15m",
                "--max-delete", DefaultBisyncMaxDeletePercent.ToString(CultureInfo.InvariantCulture),
                "--conflict-resolve", options.ConflictPolicy
            };

            if (options.CheckAccess)
            {
                args.Add("--check-access");
            }

            if (options.IsResync)
            {
                args.Add("--resync");
                if (!string.IsNullOrWhiteSpace(options.InitialResyncMode))
                {
                    args.Add("--resync-mode");
                    args.Add(options.InitialResyncMode);
                }
            }

            return args;
        }

        var (subcommand, srcFs, dstFs) = direction switch
        {
            SievraConstants.SyncDirections.UploadCopy => ("copy", options.LocalPath, remoteFull),
            SievraConstants.SyncDirections.UploadMirror => ("sync", options.LocalPath, remoteFull),
            SievraConstants.SyncDirections.DownloadCopy => ("copy", remoteFull, options.LocalPath),
            SievraConstants.SyncDirections.DownloadMirror => ("sync", remoteFull, options.LocalPath),
            _ => throw new ArgumentOutOfRangeException(nameof(options), $"Unsupported sync direction '{options.Direction}'.")
        };

        return
        [
            subcommand,
            srcFs,
            dstFs,
            "--dry-run",
            "--use-json-log",
            "--log-level", "NOTICE",
            "--stats", "0",
            "--config", rcloneConfigPath,
            "--filter-from", options.FilterFilePath,
            "--ignore-case"
        ];
    }

    /// <summary>
    /// Builds safe CLI arguments for rclone rcd.
    /// NEVER includes --rc-no-auth or credentials/secrets (those go strictly via ProcessStartInfo.Environment).
    /// </summary>
    public static IReadOnlyList<string> BuildRcdStartArguments(int port, string rcloneConfigPath)
    {
        if (port is <= 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 1 and 65535.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(rcloneConfigPath);

        return
        [
            "rcd",
            "--rc-addr",
            $"127.0.0.1:{port}",
            "--config",
            rcloneConfigPath
        ];
    }

    public static string? ExtractSmbShareName(string? hostDisplay)
    {
        if (string.IsNullOrWhiteSpace(hostDisplay))
        {
            return null;
        }

        var normalized = hostDisplay.Replace('\\', '/').Trim('/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 2 ? string.Join('/', segments.Skip(1)) : null;
    }
}
