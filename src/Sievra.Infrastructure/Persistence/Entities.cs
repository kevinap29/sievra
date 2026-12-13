namespace Sievra.Infrastructure.Persistence;

public sealed class StorageRemote
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string DisplayName { get; set; }
    public required string RcloneRemoteName { get; set; }
    public string? BaseRcloneRemoteName { get; set; }
    public string? CryptSubPath { get; set; }
    public required string ProviderType { get; set; }
    public string? HostDisplay { get; set; }
    public bool SupportsQuota { get; set; } = true;
    public long? QuotaTotalBytes { get; set; }
    public long? QuotaUsedBytes { get; set; }
    public bool IsEncrypted { get; set; }
    public string Status { get; set; } = "Connected";
    public string? LastError { get; set; }
    public DateTime? LastCheckedUtc { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public List<SyncPair> SyncPairs { get; set; } = [];
}

public sealed class SyncPair
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StorageRemoteId { get; set; }
    public StorageRemote StorageRemote { get; set; } = null!;

    public required string Name { get; set; }
    public required string LocalPath { get; set; }
    public required string RemoteSubPath { get; set; }
    public string Direction { get; set; } = "bisync";
    public string ConflictPolicy { get; set; } = "none";
    public string InitialResyncMode { get; set; } = "newer";
    public bool AutoWatchIgnoreFiles { get; set; } = true;
    public string EnabledIgnoreTypesJson { get; set; } =
        """[".gitignore",".dockerignore",".eslintignore",".prettierignore",".npmignore",".gdignore"]""";
    public int SyncIntervalMinutes { get; set; } = 15;
    public bool IsEnabled { get; set; } = true;
    public bool IsPaused { get; set; }
    public bool RequiresResync { get; set; } = true;
    public string? SavedFilterHash { get; set; }
    public string LastStatus { get; set; } = "Pending";
    public string? LastError { get; set; }
    public DateTime? LastSyncedUtc { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public List<IgnoreRule> IgnoreRules { get; set; } = [];
    public List<SyncLog> Logs { get; set; } = [];
}

public sealed class IgnoreRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SyncPairId { get; set; }
    public SyncPair SyncPair { get; set; } = null!;

    public required string Pattern { get; set; }
    public string Source { get; set; } = "Manual";
    public bool IsActive { get; set; } = true;
}

public sealed class SyncLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SyncPairId { get; set; }
    public SyncPair SyncPair { get; set; } = null!;

    public required string Direction { get; set; }
    public bool IsResync { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public required string Status { get; set; }
    public int FilesTransferred { get; set; }
    public long BytesTransferred { get; set; }
    public string? Message { get; set; }
}

public sealed class AppSetting
{
    public required string Key { get; set; }
    public required string Value { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
