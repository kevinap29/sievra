using System.Text.RegularExpressions;
using Sievra.Contracts;
using Sievra.Contracts.DiskExplorer;
using Sievra.Contracts.IgnoreRules;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Infrastructure.Disk;

public sealed record ActivePairExplorerContext(
    Guid SyncPairId,
    string LocalRootPath,
    string RemoteDisplay,
    bool RequiresResync,
    DateTime? LastSyncedUtc,
    Func<string, bool, PathTestResultDto> EvaluateFilter,
    Func<string, bool> IsPathDirty);

public interface IDiskExplorerService
{
    IReadOnlyList<DriveInfoDto> GetReadyDrives();

    Result<DirectoryContentsDto> ReadDirectory(
        string path,
        ActivePairExplorerContext? activePair = null);
}

public sealed class DiskExplorerService : IDiskExplorerService
{
    private static readonly Regex BisyncConflictFileRegex = new(
        @"\.conflict\d*(?:\.|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public IReadOnlyList<DriveInfoDto> GetReadyDrives()
    {
        var drives = new List<DriveInfoDto>();

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady)
                {
                    continue;
                }

                var id = drive.Name.TrimEnd('\\');
                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                    ? (drive.DriveType == DriveType.Removable ? $"Removable Disk ({id})" : $"Local Disk ({id})")
                    : $"{drive.VolumeLabel} ({id})";

                drives.Add(new DriveInfoDto(
                    Id: id,
                    Label: label,
                    FileSystem: drive.DriveFormat,
                    FreeBytes: drive.AvailableFreeSpace,
                    TotalBytes: drive.TotalSize,
                    IsRemovable: drive.DriveType == DriveType.Removable));
            }
            catch (IOException)
            {
                // Skip unready or disconnected removable drives safely.
            }
            catch (UnauthorizedAccessException)
            {
                // Skip drives we cannot query.
            }
        }

        return drives;
    }

    public Result<DirectoryContentsDto> ReadDirectory(
        string path,
        ActivePairExplorerContext? activePair = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Result<DirectoryContentsDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Directory path cannot be empty.");
        }

        string normalizedPath;
        try
        {
            normalizedPath = NormalizeDirectoryPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Result<DirectoryContentsDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                $"Directory path '{path}' is invalid.");
        }

        var dirInfo = new DirectoryInfo(normalizedPath);

        if (!dirInfo.Exists)
        {
            return Result<DirectoryContentsDto>.Failure(
                SievraConstants.ErrorCodes.NotFound,
                $"Directory '{normalizedPath}' does not exist.");
        }

        FileSystemInfo[] rawEntries;
        try
        {
            rawEntries = dirInfo.GetFileSystemInfos();
        }
        catch (UnauthorizedAccessException)
        {
            return Result<DirectoryContentsDto>.Failure(
                SievraConstants.ErrorCodes.AccessDenied,
                $"Access denied to '{normalizedPath}'.");
        }
        catch (DirectoryNotFoundException)
        {
            return Result<DirectoryContentsDto>.Failure(
                SievraConstants.ErrorCodes.NotFound,
                $"Directory '{normalizedPath}' could not be found.");
        }
        catch (IOException ex)
        {
            return Result<DirectoryContentsDto>.Failure(
                SievraConstants.ErrorCodes.AccessDenied,
                $"Cannot read '{normalizedPath}': {ex.Message}");
        }

        var entries = new List<FileSystemEntryDto>(rawEntries.Length);

        foreach (var item in rawEntries)
        {
            var isDirectory = item is DirectoryInfo;
            var isProtected = false;
            long? sizeBytes = null;
            DateTime? modifiedUtc = null;
            string? extension = null;

            try
            {
                modifiedUtc = item.LastWriteTimeUtc;
            }
            catch (UnauthorizedAccessException)
            {
                isProtected = true;
            }
            catch (IOException)
            {
                isProtected = true;
            }

            if (isDirectory)
            {
                // Anti UI-freeze: SizeBytes is always null for folders; never recurse synchronously.
                sizeBytes = null;
                if (!isProtected)
                {
                    isProtected = !CanAccessDirectory((DirectoryInfo)item);
                }
            }
            else if (item is FileInfo fileInfo)
            {
                extension = fileInfo.Extension.TrimStart('.');
                if (string.IsNullOrEmpty(extension))
                {
                    extension = null;
                }

                try
                {
                    sizeBytes = fileInfo.Length;
                }
                catch (UnauthorizedAccessException)
                {
                    isProtected = true;
                }
                catch (IOException)
                {
                    // File might be locked or inaccessible; keep size null without crashing.
                }
            }

            var (status, ignoredBySource) = EvaluateEntryStatus(
                item.Name,
                item.FullName,
                isDirectory,
                isProtected,
                modifiedUtc,
                activePair);

            entries.Add(new FileSystemEntryDto(
                Name: item.Name,
                FullPath: item.FullName,
                IsDirectory: isDirectory,
                IsProtected: isProtected,
                SizeBytes: sizeBytes,
                ModifiedUtc: modifiedUtc,
                Status: status,
                IgnoredBySource: ignoredBySource,
                Extension: extension));
        }

        // Directories first, then files; alphabetical case-insensitive within each group
        entries.Sort(static (a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory)
            {
                return a.IsDirectory ? -1 : 1;
            }

            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        return Result<DirectoryContentsDto>.Success(new DirectoryContentsDto(
            CurrentPath: normalizedPath,
            ActivePairId: activePair?.SyncPairId,
            ActivePairRemoteDisplay: activePair?.RemoteDisplay,
            PairRequiresResync: activePair?.RequiresResync ?? false,
            Entries: entries));
    }

    private static (string Status, string? IgnoredBySource) EvaluateEntryStatus(
        string name,
        string fullPath,
        bool isDirectory,
        bool isProtected,
        DateTime? modifiedUtc,
        ActivePairExplorerContext? activePair)
    {
        // Priority 1: Access Denied
        if (isProtected)
        {
            return (SievraConstants.FileItemStatuses.AccessDenied, null);
        }

        // Priority 2: Not part of any SyncPair -> Local Only
        if (activePair is null)
        {
            return (SievraConstants.FileItemStatuses.LocalOnly, null);
        }

        // Priority 3: Ignored by compiled filter
        var relativePath = Path.GetRelativePath(activePair.LocalRootPath, fullPath).Replace('\\', '/');
        if (!relativePath.StartsWith("..", StringComparison.Ordinal))
        {
            var filterResult = activePair.EvaluateFilter(relativePath, isDirectory);
            if (filterResult.IsIgnored)
            {
                return (SievraConstants.FileItemStatuses.Ignored, filterResult.MatchedSource);
            }
        }

        // Priority 4: Conflict marker (.conflict*)
        if (!isDirectory && BisyncConflictFileRegex.IsMatch(name))
        {
            return (SievraConstants.FileItemStatuses.Conflict, null);
        }

        // Priority 5: Modified (dirty tracker or newer than LastSyncedUtc)
        if (activePair.IsPathDirty(fullPath))
        {
            return (SievraConstants.FileItemStatuses.Modified, null);
        }

        if (!isDirectory && activePair.LastSyncedUtc.HasValue && modifiedUtc.HasValue
            && modifiedUtc.Value > activePair.LastSyncedUtc.Value)
        {
            return (SievraConstants.FileItemStatuses.Modified, null);
        }

        // Priority 6: Synced (if pair has synced at least once) else Local Only / pending
        return activePair.LastSyncedUtc.HasValue
            ? (SievraConstants.FileItemStatuses.Synced, null)
            : (SievraConstants.FileItemStatuses.Modified, null);
    }

    private static bool CanAccessDirectory(DirectoryInfo directory)
    {
        try
        {
            using var enumerator = directory.EnumerateFileSystemInfos().GetEnumerator();
            _ = enumerator.MoveNext();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static string NormalizeDirectoryPath(string path)
    {
        var trimmed = path.Trim();
        // Handle bare Windows drive letter like "C:" -> "C:\"
        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return trimmed + @"\";
        }

        return Path.GetFullPath(trimmed);
    }
}
