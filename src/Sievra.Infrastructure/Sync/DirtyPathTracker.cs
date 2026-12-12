using System.Collections.Concurrent;

namespace Sievra.Infrastructure.Sync;

public interface IDirtyPathTracker
{
    void MarkDirty(Guid syncPairId, string fullPath);
    bool IsDirty(Guid syncPairId, string fullPath);
    void ClearPair(Guid syncPairId);
}

public sealed class DirtyPathTracker : IDirtyPathTracker
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, byte>> _dirtyByPair = new();

    public void MarkDirty(Guid syncPairId, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        var normalized = Normalize(fullPath);
        var set = _dirtyByPair.GetOrAdd(syncPairId, static _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
        set[normalized] = 0;
    }

    public bool IsDirty(Guid syncPairId, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        if (!_dirtyByPair.TryGetValue(syncPairId, out var set))
        {
            return false;
        }

        var normalized = Normalize(fullPath);
        if (set.ContainsKey(normalized))
        {
            return true;
        }

        // Also treat a directory as dirty if any descendant file is marked dirty
        var prefix = normalized.EndsWith(Path.DirectorySeparatorChar)
            ? normalized
            : normalized + Path.DirectorySeparatorChar;

        foreach (var dirtyPath in set.Keys)
        {
            if (dirtyPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public void ClearPair(Guid syncPairId)
    {
        _dirtyByPair.TryRemove(syncPairId, out _);
    }

    private static string Normalize(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            trimmed += Path.DirectorySeparatorChar;
        }

        try
        {
            var full = Path.GetFullPath(trimmed);
            return full.Length > 3
                ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return trimmed;
        }
    }
}
