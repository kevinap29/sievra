using Sievra.Contracts;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Features.SyncPairs;

public static class PathOverlapValidator
{
    public static Result ValidateNoOverlap(
        string candidatePath,
        IEnumerable<(string Name, string LocalPath)> existingPairs)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return Result.Failure(SievraConstants.ErrorCodes.ValidationFailed, "Local folder path is required.");
        }

        var candidate = NormalizePath(candidatePath);

        foreach (var (existingName, existingRawPath) in existingPairs)
        {
            if (string.IsNullOrWhiteSpace(existingRawPath))
            {
                continue;
            }

            var existing = NormalizePath(existingRawPath);

            // 1. Exact duplicate (case-insensitive on Windows)
            if (string.Equals(candidate, existing, StringComparison.OrdinalIgnoreCase))
            {
                return Result.Failure(
                    SievraConstants.ErrorCodes.ConflictOverlap,
                    $"Folder '{candidate}' is already paired by '{existingName}'.");
            }

            // 2. Candidate is a child inside an existing paired folder
            var existingPrefix = EnsureTrailingSeparator(existing);
            if (candidate.StartsWith(existingPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return Result.Failure(
                    SievraConstants.ErrorCodes.ConflictOverlap,
                    $"Folder '{candidate}' cannot be nested inside existing sync pair '{existingName}' ({existing}).");
            }

            // 3. Candidate is a parent wrapping an existing paired folder
            var candidatePrefix = EnsureTrailingSeparator(candidate);
            if (existing.StartsWith(candidatePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return Result.Failure(
                    SievraConstants.ErrorCodes.ConflictOverlap,
                    $"Folder '{candidate}' cannot wrap existing sync pair '{existingName}' ({existing}).");
            }
        }

        return Result.Success();
    }

    public static string NormalizePath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return trimmed + @"\";
        }

        var full = Path.GetFullPath(trimmed);
        return full.Length > 3
            ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : full;
    }

    private static string EnsureTrailingSeparator(string normalizedPath)
        => normalizedPath.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedPath
            : normalizedPath + Path.DirectorySeparatorChar;
}
