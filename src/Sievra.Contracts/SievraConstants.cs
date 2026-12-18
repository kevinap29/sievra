namespace Sievra.Contracts;

public static class SievraConstants
{
    public const int MaxSyncLogsPerPair = 200;
    public const int MaxDaemonLogEntries = 1000;
    public const int WatcherDebounceSeconds = 5;

    public static class ProviderTypes
    {
        public const string Drive = "drive";
        public const string Smb = "smb";
        public const string Local = "local";

        public static readonly IReadOnlySet<string> All =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Drive, Smb, Local };

        public static string GetLabel(string providerType) => providerType?.ToLowerInvariant() switch
        {
            Drive => "Google Drive (OAuth2)",
            Smb => "NAS SMB",
            Local => "Local / USB Drive",
            _ => providerType ?? "Unknown"
        };
    }

    public static class SyncDirections
    {
        public const string Bisync = "bisync";
        public const string UploadCopy = "upload-copy";
        public const string UploadMirror = "upload-mirror";
        public const string DownloadCopy = "download-copy";
        public const string DownloadMirror = "download-mirror";

        public static readonly IReadOnlySet<string> All =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Bisync, UploadCopy, UploadMirror, DownloadCopy, DownloadMirror
            };
    }

    public static class ConflictPolicies
    {
        public const string None = "none";
        public const string Newer = "newer";
        public const string Larger = "larger";
        public const string Path1 = "path1";

        public static readonly IReadOnlySet<string> All =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { None, Newer, Larger, Path1 };
    }

    public static class ResyncModes
    {
        public const string Newer = "newer";
        public const string Path1 = "path1";
        public const string Path2 = "path2";

        public static readonly IReadOnlySet<string> All =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Newer, Path1, Path2 };
    }

    public static class RemoteStatuses
    {
        public const string Connected = "Connected";
        public const string Disconnected = "Disconnected";
        public const string Error = "Error";
    }

    public static class SyncPairStatuses
    {
        public const string Pending = "Pending";
        public const string Synced = "Synced";
        public const string Syncing = "Syncing";
        public const string ResyncRequired = "ResyncRequired";
        public const string Paused = "Paused";
        public const string Error = "Error";
        public const string Conflict = "Conflict";
    }

    public static class SyncLogStatuses
    {
        public const string Running = "Running";
        public const string Success = "Success";
        public const string Failed = "Failed";
        public const string Conflict = "Conflict";
        public const string Cancelled = "Cancelled";
    }

    public static class FileItemStatuses
    {
        public const string Synced = "Synced";
        public const string Modified = "Modified";
        public const string Ignored = "Ignored";
        public const string Conflict = "Conflict";
        public const string AccessDenied = "Access Denied";
        public const string LocalOnly = "Local Only";
    }

    public static class IgnoreRuleSources
    {
        public const string Preset = "Preset";
        public const string Manual = "Manual";
    }

    public static class LogLevels
    {
        public const string Info = "Info";
        public const string Warn = "Warn";
        public const string Error = "Error";
    }

    public static class AppSettingKeys
    {
        public const string MinimizeToTray = "minimize_to_tray";
        public const string StartWithWindows = "start_with_windows";
        public const string StartMaximized = "start_maximized";
    }

    public static class DryRunActions
    {
        public const string Copy = "Copy";
        public const string Update = "Update";
        public const string Delete = "Delete";
        public const string Move = "Move";
        public const string Directory = "Directory";
        public const string Other = "Other";
    }

    public static class ConflictResolutionActions
    {
        public const string KeepVariant = "KeepVariant";
        public const string KeepOriginal = "KeepOriginal";
        public const string DeleteVariant = "DeleteVariant";

        public static readonly IReadOnlySet<string> All =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                KeepVariant, KeepOriginal, DeleteVariant
            };
    }

    public static readonly IReadOnlyList<string> SupportedIgnoreFiles =
    [
        ".gitignore",
        ".dockerignore",
        ".eslintignore",
        ".prettierignore",
        ".npmignore",
        ".gdignore"
    ];

    public static readonly IReadOnlyList<string> DevPresets =
    [
        "node_modules/**",
        ".git/**",
        "bin/**",
        "obj/**",
        "dist/**",
        "*.tmp"
    ];

    public static class Support
    {
        public const string KoFiUrl = "https://ko-fi.com/kevinap29";
        public const string TrakteerUrl = "https://trakteer.id/kevinap29";
        public const string LicenseName = "GPL-3.0";
        public const string CopyrightNotice = "Copyright (c) 2026 mainapidev and Sievra Contributors";
    }

    public static class ErrorCodes
    {
        public const string NotFound = "NotFound";
        public const string ValidationFailed = "ValidationFailed";
        public const string ConflictOverlap = "ConflictOverlap";
        public const string RemoteInUse = "RemoteInUse";
        public const string DaemonOffline = "DaemonOffline";
        public const string RcloneError = "RcloneError";
        public const string OAuthCancelled = "OAuthCancelled";
        public const string AccessDenied = "AccessDenied";
    }
}
