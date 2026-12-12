using Microsoft.EntityFrameworkCore;
using Sievra.Contracts;
using Sievra.Contracts.Remotes;
using Sievra.Features.SyncPairs;
using Sievra.Infrastructure.Persistence;
using Sievra.Infrastructure.Rclone;
using Sievra.Shared.Kernel.Mediator;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.Remotes;

public sealed class BrowseRemoteFoldersHandler(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IRcloneDaemonService daemonService,
    IRcloneRcClient rcClient)
    : IRequestHandler<BrowseRemoteFoldersQuery, Result<IReadOnlyList<RemoteFolderDto>>>,
      IRequestHandler<CreateRemoteFolderCommand, Result<RemoteFolderDto>>
{
    public async Task<Result<IReadOnlyList<RemoteFolderDto>>> HandleAsync(
        BrowseRemoteFoldersQuery request,
        CancellationToken ct = default)
    {
        if (PathOverlapValidator.HasTraversalSegments(request.SubPath))
        {
            return Result<IReadOnlyList<RemoteFolderDto>>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Remote subfolder path cannot contain '.' or '..' traversal segments.");
        }

        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var remote = await db.StorageRemotes
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == request.RemoteId, ct)
            .ConfigureAwait(false);

        if (remote is null)
        {
            return Result<IReadOnlyList<RemoteFolderDto>>.Failure(SievraConstants.ErrorCodes.NotFound, "Destination remote not found.");
        }

        if (string.Equals(remote.ProviderType, SievraConstants.ProviderTypes.Local, StringComparison.OrdinalIgnoreCase)
            && !daemonService.IsRunning)
        {
            return BrowseLocalFolders(remote.HostDisplay, request.SubPath);
        }

        var fsSpec = RclonePayloadBuilder.BuildRemoteRootFsSpec(
            remote.RcloneRemoteName,
            remote.ProviderType,
            remote.HostDisplay);

        return await rcClient.ListFoldersAsync(fsSpec, request.SubPath ?? string.Empty, ct).ConfigureAwait(false);
    }

    public async Task<Result<RemoteFolderDto>> HandleAsync(
        CreateRemoteFolderCommand request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.FolderName))
        {
            return Result<RemoteFolderDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, "Folder name is required.");
        }

        var sanitizedName = request.FolderName.Trim().Trim('/', '\\');
        if (string.IsNullOrWhiteSpace(sanitizedName)
            || sanitizedName.Contains("..", StringComparison.Ordinal)
            || sanitizedName.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
        {
            return Result<RemoteFolderDto>.Failure(SievraConstants.ErrorCodes.ValidationFailed, "Folder name contains invalid characters.");
        }

        if (PathOverlapValidator.HasTraversalSegments(request.SubPath))
        {
            return Result<RemoteFolderDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Remote subfolder path cannot contain '.' or '..' traversal segments.");
        }

        await using var db = await dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var remote = await db.StorageRemotes
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == request.RemoteId, ct)
            .ConfigureAwait(false);

        if (remote is null)
        {
            return Result<RemoteFolderDto>.Failure(SievraConstants.ErrorCodes.NotFound, "Destination remote not found.");
        }

        var normalizedSub = (request.SubPath ?? string.Empty).Replace('\\', '/').Trim('/');
        var newRemotePath = string.IsNullOrEmpty(normalizedSub) ? sanitizedName : $"{normalizedSub}/{sanitizedName}";

        if (string.Equals(remote.ProviderType, SievraConstants.ProviderTypes.Local, StringComparison.OrdinalIgnoreCase)
            && !daemonService.IsRunning)
        {
            return CreateLocalFolder(remote.HostDisplay, newRemotePath, sanitizedName);
        }

        var fsSpec = RclonePayloadBuilder.BuildRemoteRootFsSpec(
            remote.RcloneRemoteName,
            remote.ProviderType,
            remote.HostDisplay);

        var mkdirResult = await rcClient.MakeDirectoryAsync(fsSpec, newRemotePath, ct).ConfigureAwait(false);
        if (mkdirResult.IsFailure)
        {
            return Result<RemoteFolderDto>.Failure(mkdirResult.Error!);
        }

        return Result<RemoteFolderDto>.Success(new RemoteFolderDto(sanitizedName, newRemotePath));
    }

    private static Result<IReadOnlyList<RemoteFolderDto>> BrowseLocalFolders(string? basePath, string? subPath)
    {
        if (string.IsNullOrWhiteSpace(basePath) || !Directory.Exists(basePath))
        {
            return Result<IReadOnlyList<RemoteFolderDto>>.Failure(
                SievraConstants.ErrorCodes.NotFound,
                "Local/USB destination folder is not available.");
        }

        var normalizedSub = (subPath ?? string.Empty).Replace('\\', '/').Trim('/');
        var target = ResolveSafeLocalPath(basePath, normalizedSub);
        if (target is null || !Directory.Exists(target))
        {
            return Result<IReadOnlyList<RemoteFolderDto>>.Failure(
                SievraConstants.ErrorCodes.NotFound,
                "Target remote subfolder does not exist.");
        }

        var folders = new List<RemoteFolderDto>();
        try
        {
            foreach (var dir in new DirectoryInfo(target).EnumerateDirectories())
            {
                var relPath = string.IsNullOrEmpty(normalizedSub) ? dir.Name : $"{normalizedSub}/{dir.Name}";
                folders.Add(new RemoteFolderDto(dir.Name, relPath));
            }
        }
        catch (UnauthorizedAccessException)
        {
            return Result<IReadOnlyList<RemoteFolderDto>>.Failure(
                SievraConstants.ErrorCodes.AccessDenied,
                "Access denied reading local destination folders.");
        }

        folders.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return Result<IReadOnlyList<RemoteFolderDto>>.Success(folders);
    }

    private static Result<RemoteFolderDto> CreateLocalFolder(string? basePath, string newRemotePath, string folderName)
    {
        if (string.IsNullOrWhiteSpace(basePath) || !Directory.Exists(basePath))
        {
            return Result<RemoteFolderDto>.Failure(
                SievraConstants.ErrorCodes.NotFound,
                "Local/USB destination folder is not available.");
        }

        var target = ResolveSafeLocalPath(basePath, newRemotePath);
        if (target is null)
        {
            return Result<RemoteFolderDto>.Failure(
                SievraConstants.ErrorCodes.ValidationFailed,
                "Invalid subfolder path.");
        }

        try
        {
            Directory.CreateDirectory(target);
            return Result<RemoteFolderDto>.Success(new RemoteFolderDto(folderName, newRemotePath));
        }
        catch (Exception ex)
        {
            return Result<RemoteFolderDto>.Failure(
                SievraConstants.ErrorCodes.AccessDenied,
                $"Could not create folder: {ex.Message}");
        }
    }

    public static string? ResolveSafeLocalPath(string basePath, string relativeSubPath)
    {
        if (PathOverlapValidator.HasTraversalSegments(relativeSubPath))
        {
            return null;
        }

        var trimmedBase = basePath.Trim();
        if (trimmedBase.Length == 2 && char.IsLetter(trimmedBase[0]) && trimmedBase[1] == ':')
        {
            trimmedBase += Path.DirectorySeparatorChar;
        }

        var rawFullBase = Path.GetFullPath(trimmedBase);
        var fullBase = rawFullBase.Length > 3
            ? rawFullBase.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : rawFullBase;

        var cleanedRelative = (relativeSubPath ?? string.Empty).Replace('\\', '/').Trim('/');
        var combined = string.IsNullOrWhiteSpace(cleanedRelative)
            ? fullBase
            : Path.GetFullPath(Path.Combine(fullBase, cleanedRelative.Replace('/', Path.DirectorySeparatorChar)));

        if (string.Equals(combined, fullBase, StringComparison.OrdinalIgnoreCase))
        {
            return combined;
        }

        var prefix = fullBase.EndsWith(Path.DirectorySeparatorChar)
            ? fullBase
            : fullBase + Path.DirectorySeparatorChar;
        return combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? combined : null;
    }
}
