namespace Sievra.Shared.Kernel.Paths;

public sealed class AppPaths
{
    public AppPaths()
        : this(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Sievra"),
            Path.Combine(AppContext.BaseDirectory, "tools", "rclone", "rclone.exe"))
    {
    }

    public AppPaths(string dataRoot, string? bundledRclonePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        DataRoot = Path.GetFullPath(dataRoot);
        BundledRclonePath = string.IsNullOrWhiteSpace(bundledRclonePath)
            ? Path.Combine(AppContext.BaseDirectory, "tools", "rclone", "rclone.exe")
            : Path.GetFullPath(bundledRclonePath);
    }

    public string DataRoot { get; }
    public string DatabasePath => Path.Combine(DataRoot, "sievra.db");
    public string RcloneConfigPath => Path.Combine(DataRoot, "rclone.conf");
    public string MasterKeyPath => Path.Combine(DataRoot, "master.key");
    public string FiltersDir => Path.Combine(DataRoot, "filters");
    public string BisyncWorkDir => Path.Combine(DataRoot, "bisync-workdir");
    public string LogsDir => Path.Combine(DataRoot, "logs");
    public string BundledRclonePath { get; }

    public string GetFilterFilePath(Guid syncPairId)
        => Path.Combine(FiltersDir, $"filters-{syncPairId:D}.txt");

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(FiltersDir);
        Directory.CreateDirectory(BisyncWorkDir);
        Directory.CreateDirectory(LogsDir);
    }
}
