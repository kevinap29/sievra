using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Sievra.Contracts;
using Sievra.Contracts.IgnoreRules;
using Sievra.Shared.Kernel.Paths;

namespace Sievra.Infrastructure.Filtering;

public sealed record CompiledRuleEntry(
    string RawPattern,
    string RcloneRule,
    string PatternBody,
    bool IsInclude,
    string Source);

public sealed record CompiledFilterDocument(
    string FilterText,
    string Hash,
    IReadOnlyList<CompiledRuleEntry> Rules,
    IReadOnlyList<DetectedIgnoreFileDto> DetectedFiles);

public interface IGitignoreToRcloneCompiler
{
    ConvertedRuleDto? ConvertLine(string rawLine);

    IReadOnlyList<DetectedIgnoreFileDto> ScanFolderRootIgnoreFiles(
        string localPath,
        IReadOnlySet<string>? enabledTypes = null);

    CompiledFilterDocument Compile(
        string localPath,
        bool autoWatchIgnoreFiles,
        IReadOnlyCollection<string> enabledIgnoreTypes,
        IReadOnlyCollection<string> enabledPresets,
        IReadOnlyCollection<string> customRules);

    CompiledFilterDocument CompileCached(
        string localPath,
        bool autoWatchIgnoreFiles,
        IReadOnlyCollection<string> enabledIgnoreTypes,
        IReadOnlyCollection<string> enabledPresets,
        IReadOnlyCollection<string> customRules);

    void InvalidatePathCache(string localPath);

    CompiledFilterDocument CompileFromRawSources(
        IReadOnlyList<(string SourceName, bool IsTypeEnabled, IReadOnlyList<string> RawLines)> autoFiles,
        bool autoWatchIgnoreFiles,
        IReadOnlyCollection<string> enabledPresets,
        IReadOnlyCollection<string> customRules);

    string ComputeFilterHash(string compiledFilterText);

    PathTestResultDto EvaluatePath(
        CompiledFilterDocument compiled,
        string targetPath,
        bool? isDirectory = null);

    Task<string> WriteFilterFileAtomicallyAsync(
        Guid syncPairId,
        string compiledFilterText,
        CancellationToken ct = default);

    void DeleteFilterFileIfExists(Guid syncPairId);
}

public sealed class GitignoreToRcloneCompiler(AppPaths appPaths) : IGitignoreToRcloneCompiler
{
    private const int MaxScanDepth = 8;
    private const int MaxDiscoveredIgnoreFiles = 64;
    private const int MaxInteriorDoubleStarExpansions = 16;
    private const int MaxCompiledPatternCacheEntries = 4096;
    private const int MaxCompilationCacheEntries = 128;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan CompilationCacheTtl = TimeSpan.FromSeconds(5);

    public static IReadOnlySet<string> DefaultSkippedScanDirectories { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git",
            "node_modules",
            "bin",
            "obj",
            ".vs",
            ".venv",
            "venv",
            "__pycache__",
            "target",
            "vendor",
            ".next",
            ".nuxt",
            ".svelte-kit",
            ".gradle",
            ".idea",
            ".turbo",
            ".cache"
        };

    private static readonly ConcurrentDictionary<string, CompiledPatternMatcher> CompiledPatternCache =
        new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, CachedCompilationEntry> _compilationCache =
        new(StringComparer.Ordinal);

    private readonly SemaphoreSlim[] _filterWriteLocks =
        Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public ConvertedRuleDto? ConvertLine(string rawLine)
        => ConvertLineCore(rawLine, nestedScopeDir: null, allowExplicitRcloneSyntax: true);

    public IReadOnlyList<DetectedIgnoreFileDto> ScanFolderRootIgnoreFiles(
        string localPath,
        IReadOnlySet<string>? enabledTypes = null)
    {
        var discovered = DiscoverIgnoreFiles(localPath);
        if (discovered.Count == 0)
        {
            return [];
        }

        var detected = new List<DetectedIgnoreFileDto>(discovered.Count);
        foreach (var (relativePath, _, ignoreFileName, rawLines, _, _) in discovered)
        {
            var isEnabled = enabledTypes is null || enabledTypes.Contains(ignoreFileName);
            var scopeDir = ExtractNestedScopeDir(relativePath);
            var rules = ConvertLines(rawLines, scopeDir);
            detected.Add(new DetectedIgnoreFileDto(relativePath, isEnabled, rules));
        }

        return detected;
    }

    public CompiledFilterDocument Compile(
        string localPath,
        bool autoWatchIgnoreFiles,
        IReadOnlyCollection<string> enabledIgnoreTypes,
        IReadOnlyCollection<string> enabledPresets,
        IReadOnlyCollection<string> customRules)
    {
        var enabledSet = new HashSet<string>(enabledIgnoreTypes, StringComparer.OrdinalIgnoreCase);
        var discovered = DiscoverIgnoreFiles(localPath);
        var autoSources = new List<(string SourceName, bool IsTypeEnabled, IReadOnlyList<string> RawLines)>(discovered.Count);
        var stamps = new List<IgnoreFileStamp>(discovered.Count);

        foreach (var (relativePath, fullPath, ignoreFileName, rawLines, length, lastWriteTicks) in discovered)
        {
            autoSources.Add((relativePath, enabledSet.Contains(ignoreFileName), rawLines));
            stamps.Add(new IgnoreFileStamp(fullPath, length, lastWriteTicks));
        }

        var compiled = CompileFromRawSources(autoSources, autoWatchIgnoreFiles, enabledPresets, customRules);

        if (!string.IsNullOrWhiteSpace(localPath))
        {
            var normalizedLocalPath = NormalizeCacheLocalPath(localPath);
            var cacheKey = BuildCacheKey(normalizedLocalPath, autoWatchIgnoreFiles, enabledIgnoreTypes, enabledPresets, customRules);
            StoreCacheEntry(
                cacheKey,
                new CachedCompilationEntry(
                    normalizedLocalPath,
                    compiled,
                    DateTime.UtcNow,
                    TryGetDirectoryLastWriteTicks(normalizedLocalPath),
                    stamps));
        }

        return compiled;
    }

    public CompiledFilterDocument CompileCached(
        string localPath,
        bool autoWatchIgnoreFiles,
        IReadOnlyCollection<string> enabledIgnoreTypes,
        IReadOnlyCollection<string> enabledPresets,
        IReadOnlyCollection<string> customRules)
    {
        if (string.IsNullOrWhiteSpace(localPath))
        {
            return Compile(localPath, autoWatchIgnoreFiles, enabledIgnoreTypes, enabledPresets, customRules);
        }

        var normalizedLocalPath = NormalizeCacheLocalPath(localPath);
        var cacheKey = BuildCacheKey(normalizedLocalPath, autoWatchIgnoreFiles, enabledIgnoreTypes, enabledPresets, customRules);

        if (_compilationCache.TryGetValue(cacheKey, out var cached) && IsCacheEntryValid(cached))
        {
            return cached.Document;
        }

        return Compile(localPath, autoWatchIgnoreFiles, enabledIgnoreTypes, enabledPresets, customRules);
    }

    public void InvalidatePathCache(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath))
        {
            return;
        }

        var normalizedLocalPath = NormalizeCacheLocalPath(localPath);
        foreach (var kvp in _compilationCache)
        {
            if (string.Equals(kvp.Value.NormalizedLocalPath, normalizedLocalPath, StringComparison.OrdinalIgnoreCase))
            {
                _compilationCache.TryRemove(kvp.Key, out _);
            }
        }
    }

    public CompiledFilterDocument CompileFromRawSources(
        IReadOnlyList<(string SourceName, bool IsTypeEnabled, IReadOnlyList<string> RawLines)> autoFiles,
        bool autoWatchIgnoreFiles,
        IReadOnlyCollection<string> enabledPresets,
        IReadOnlyCollection<string> customRules)
    {
        var detectedDtos = new List<DetectedIgnoreFileDto>(autoFiles.Count);

        // 1. Custom Rules (highest precedence; reverse declaration order so later rules win)
        var customEntries = ResolveSingleSourceReverseOrder(
            customRules,
            sourceName: "Custom Rules",
            nestedScopeDir: null,
            allowExplicitRcloneSyntax: true);

        // 2. Dev Presets (beats auto-imported ignore files)
        var presetEntries = ResolveSingleSourceReverseOrder(
            enabledPresets,
            sourceName: "Dev Preset",
            nestedScopeDir: null,
            allowExplicitRcloneSyntax: true);

        // 3. Auto-Imported Ignore Files:
        //    - Build UI DetectedFiles list in caller/BFS order (root first).
        //    - Emit compiled rules deepest nested directory first -> root last,
        //      and reverse declaration order within each file (exact inverse of .gitignore last-match-wins).
        foreach (var (sourceName, isTypeEnabled, rawLines) in autoFiles)
        {
            var scopeDir = ExtractNestedScopeDir(sourceName);
            var converted = ConvertLines(rawLines, scopeDir);
            detectedDtos.Add(new DetectedIgnoreFileDto(sourceName, isTypeEnabled, converted));
        }

        var autoEntries = new List<CompiledRuleEntry>();
        if (autoWatchIgnoreFiles)
        {
            var orderedAutoFiles = autoFiles
                .Where(f => f.IsTypeEnabled)
                .OrderByDescending(f => GetSourceDepth(f.SourceName))
                .ThenBy(f => f.SourceName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var (sourceName, _, rawLines) in orderedAutoFiles)
            {
                var scopeDir = ExtractNestedScopeDir(sourceName);
                var resolved = ResolveSingleSourceReverseOrder(
                    rawLines,
                    sourceName,
                    nestedScopeDir: scopeDir,
                    allowExplicitRcloneSyntax: false);
                autoEntries.AddRange(resolved);
            }
        }

        // Deduplicate exact identical RcloneRule lines preserving FIRST occurrence across precedence blocks:
        // Block 1: Custom Rules
        // Block 2: Dev Presets (-)
        // Block 3: Auto-Imported Ignore Files (deepest nested -> root, reverse order within each file)
        var seenRules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var finalCustom = Deduplicate(customEntries, seenRules);
        var finalPresets = Deduplicate(presetEntries, seenRules);
        var finalAuto = Deduplicate(autoEntries, seenRules);

        var allRules = new List<CompiledRuleEntry>(finalCustom.Count + finalPresets.Count + finalAuto.Count);
        allRules.AddRange(finalCustom);
        allRules.AddRange(finalPresets);
        allRules.AddRange(finalAuto);

        var sections = new List<string>();
        if (finalCustom.Count > 0)
        {
            sections.Add("# --- Custom Rules ---\n" + string.Join('\n', finalCustom.Select(r => r.RcloneRule)));
        }

        if (finalPresets.Count > 0)
        {
            sections.Add("# --- Dev Presets (-) ---\n" + string.Join('\n', finalPresets.Select(r => r.RcloneRule)));
        }

        if (finalAuto.Count > 0)
        {
            var grouped = finalAuto.GroupBy(r => r.Source);
            var autoLines = new List<string> { "# --- Auto-Imported Ignore Files ---" };
            foreach (var group in grouped)
            {
                autoLines.Add($"# Source: {group.Key}");
                autoLines.AddRange(group.Select(r => r.RcloneRule));
            }

            sections.Add(string.Join('\n', autoLines));
        }

        var filterText = sections.Count > 0
            ? string.Join("\n\n", sections)
            : "# No active ignore rules";

        var hash = ComputeFilterHash(filterText);
        return new CompiledFilterDocument(filterText, hash, allRules, detectedDtos);
    }

    public string ComputeFilterHash(string compiledFilterText)
    {
        var bytes = Utf8NoBom.GetBytes(compiledFilterText ?? string.Empty);
        var digest = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(digest);
    }

    public PathTestResultDto EvaluatePath(
        CompiledFilterDocument compiled,
        string targetPath,
        bool? isDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(compiled);

        var rawInput = targetPath ?? string.Empty;
        var normalized = NormalizeTargetPath(rawInput, out var hadTrailingSlash);
        var treatAsDirectory = isDirectory ?? hadTrailingSlash;

        if (string.IsNullOrEmpty(normalized))
        {
            return new PathTestResultDto(rawInput, false, null, null);
        }

        // First-match-wins evaluation matching rclone --filters-file semantics
        foreach (var rule in compiled.Rules)
        {
            if (MatchesRclonePattern(rule.PatternBody, normalized, treatAsDirectory))
            {
                return new PathTestResultDto(
                    rawInput,
                    IsIgnored: !rule.IsInclude,
                    MatchedRule: rule.RcloneRule,
                    MatchedSource: rule.Source);
            }
        }

        return new PathTestResultDto(rawInput, IsIgnored: false, MatchedRule: null, MatchedSource: null);
    }

    public async Task<string> WriteFilterFileAtomicallyAsync(
        Guid syncPairId,
        string compiledFilterText,
        CancellationToken ct = default)
    {
        appPaths.EnsureDirectoriesExist();
        var finalPath = appPaths.GetFilterFilePath(syncPairId);
        var writeLock = _filterWriteLocks[(syncPairId.GetHashCode() & 0x7FFFFFFF) % _filterWriteLocks.Length];
        await writeLock.WaitAsync(ct).ConfigureAwait(false);
        var tempPath = $"{finalPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, compiledFilterText, Utf8NoBom, ct).ConfigureAwait(false);
            File.Move(tempPath, finalPath, overwrite: true);
            return finalPath;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore best-effort temp file cleanup errors.
            }

            throw;
        }
        finally
        {
            writeLock.Release();
        }
    }

    public void DeleteFilterFileIfExists(Guid syncPairId)
    {
        var path = appPaths.GetFilterFilePath(syncPairId);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private void StoreCacheEntry(string cacheKey, CachedCompilationEntry entry)
    {
        if (_compilationCache.Count >= MaxCompilationCacheEntries && !_compilationCache.ContainsKey(cacheKey))
        {
            _compilationCache.Clear();
        }

        _compilationCache[cacheKey] = entry;
    }

    private static bool IsCacheEntryValid(CachedCompilationEntry entry)
    {
        if (DateTime.UtcNow - entry.CachedAtUtc > CompilationCacheTtl)
        {
            return false;
        }

        if (TryGetDirectoryLastWriteTicks(entry.NormalizedLocalPath) != entry.RootDirLastWriteUtcTicks)
        {
            return false;
        }

        foreach (var stamp in entry.FileStamps)
        {
            try
            {
                var info = new FileInfo(stamp.FullPath);
                if (!info.Exists
                    || info.Length != stamp.Length
                    || info.LastWriteTimeUtc.Ticks != stamp.LastWriteUtcTicks)
                {
                    return false;
                }
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        return true;
    }

    private static string NormalizeCacheLocalPath(string localPath)
    {
        try
        {
            var full = Path.GetFullPath(localPath.Trim());
            return full.Length > 3
                ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : full;
        }
        catch
        {
            return localPath.Trim();
        }
    }

    private static long TryGetDirectoryLastWriteTicks(string directoryPath)
    {
        try
        {
            return Directory.Exists(directoryPath)
                ? Directory.GetLastWriteTimeUtc(directoryPath).Ticks
                : -1;
        }
        catch
        {
            return -1;
        }
    }

    private static string BuildCacheKey(
        string normalizedLocalPath,
        bool autoWatchIgnoreFiles,
        IReadOnlyCollection<string> enabledIgnoreTypes,
        IReadOnlyCollection<string> enabledPresets,
        IReadOnlyCollection<string> customRules)
    {
        var sb = new StringBuilder(256);
        sb.Append(normalizedLocalPath.ToUpperInvariant());
        sb.Append('|').Append(autoWatchIgnoreFiles ? '1' : '0');
        sb.Append('|');

        foreach (var type in enabledIgnoreTypes.OrderBy(static x => x, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(type.ToLowerInvariant()).Append('\u001f');
        }

        sb.Append('|');
        foreach (var preset in enabledPresets)
        {
            sb.Append(preset).Append('\u001f');
        }

        sb.Append('|');
        foreach (var rule in customRules)
        {
            sb.Append(rule).Append('\u001f');
        }

        return sb.ToString();
    }

    private static List<(string RelativePath, string FullPath, string IgnoreFileName, IReadOnlyList<string> RawLines, long Length, long LastWriteUtcTicks)> DiscoverIgnoreFiles(string localPath)
    {
        var discovered = new List<(string RelativePath, string FullPath, string IgnoreFileName, IReadOnlyList<string> RawLines, long Length, long LastWriteUtcTicks)>();
        if (string.IsNullOrWhiteSpace(localPath) || !Directory.Exists(localPath))
        {
            return discovered;
        }

        // BFS guarantees root ignore files (depth 0) are always discovered before nested files
        var queue = new Queue<(string FullPath, string RelDir, int Depth)>();
        queue.Enqueue((localPath, string.Empty, 0));

        while (queue.Count > 0 && discovered.Count < MaxDiscoveredIgnoreFiles)
        {
            var (currentDir, relDir, depth) = queue.Dequeue();

            foreach (var fileName in SievraConstants.SupportedIgnoreFiles)
            {
                if (discovered.Count >= MaxDiscoveredIgnoreFiles)
                {
                    break;
                }

                var fullPath = Path.Combine(currentDir, fileName);
                if (!File.Exists(fullPath))
                {
                    continue;
                }

                try
                {
                    var fileInfo = new FileInfo(fullPath);
                    var lines = File.ReadAllLines(fullPath);
                    var relativePath = string.IsNullOrEmpty(relDir) ? fileName : $"{relDir}/{fileName}";
                    discovered.Add((relativePath, fullPath, fileName, lines, fileInfo.Length, fileInfo.LastWriteTimeUtc.Ticks));
                }
                catch (IOException)
                {
                    // Skip unreadable ignore file safely.
                }
                catch (UnauthorizedAccessException)
                {
                    // Skip inaccessible ignore file safely.
                }
            }

            if (depth >= MaxScanDepth || discovered.Count >= MaxDiscoveredIgnoreFiles)
            {
                continue;
            }

            string[] subDirs;
            try
            {
                subDirs = Directory.GetDirectories(currentDir);
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            Array.Sort(subDirs, StringComparer.OrdinalIgnoreCase);
            foreach (var subDir in subDirs)
            {
                var dirName = Path.GetFileName(subDir);
                if (string.IsNullOrEmpty(dirName) || DefaultSkippedScanDirectories.Contains(dirName))
                {
                    continue;
                }

                try
                {
                    var attributes = File.GetAttributes(subDir);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                }
                catch (IOException)
                {
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }

                var nextRelDir = string.IsNullOrEmpty(relDir) ? dirName : $"{relDir}/{dirName}";
                queue.Enqueue((subDir, nextRelDir, depth + 1));
            }
        }

        return discovered;
    }

    private static List<ConvertedRuleDto> ConvertLines(IEnumerable<string> rawLines, string? nestedScopeDir)
    {
        var list = new List<ConvertedRuleDto>();
        foreach (var line in rawLines)
        {
            var converted = ConvertLineCore(line, nestedScopeDir, allowExplicitRcloneSyntax: false);
            if (converted is not null)
            {
                list.Add(converted);
            }
        }

        return list;
    }

    private static ConvertedRuleDto? ConvertLineCore(
        string rawLine,
        string? nestedScopeDir,
        bool allowExplicitRcloneSyntax)
    {
        var parsed = ParseAndExpandLine(rawLine, nestedScopeDir, allowExplicitRcloneSyntax);
        if (parsed is null || parsed.Value.Bodies.Count == 0)
        {
            return null;
        }

        var (trimmedRaw, isInclude, bodies) = parsed.Value;
        var primaryRule = $"{(isInclude ? '+' : '-')} {bodies[0]}";
        return new ConvertedRuleDto(trimmedRaw, primaryRule, isInclude);
    }

    private static List<CompiledRuleEntry> ResolveSingleSourceReverseOrder(
        IEnumerable<string> rawLines,
        string sourceName,
        string? nestedScopeDir,
        bool allowExplicitRcloneSyntax)
    {
        // Reverse line order converts .gitignore last-match-wins into exact rclone first-match-wins,
        // while keeping each line's expanded rules (e.g. file + companion dir rule) grouped together.
        var lines = rawLines as IList<string> ?? rawLines.ToList();
        var entries = new List<CompiledRuleEntry>();

        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var parsed = ParseAndExpandLine(lines[i], nestedScopeDir, allowExplicitRcloneSyntax);
            if (parsed is null)
            {
                continue;
            }

            var (trimmedRaw, isInclude, bodies) = parsed.Value;
            var prefix = isInclude ? "+ " : "- ";
            foreach (var body in bodies)
            {
                entries.Add(new CompiledRuleEntry(
                    trimmedRaw,
                    prefix + body,
                    body,
                    isInclude,
                    sourceName));
            }
        }

        return entries;
    }

    private static (string TrimmedRaw, bool IsInclude, List<string> Bodies)? ParseAndExpandLine(
        string rawLine,
        string? nestedScopeDir,
        bool allowExplicitRcloneSyntax)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            return null;
        }

        var trimmed = rawLine.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith('#'))
        {
            return null;
        }

        // Preserve explicit rclone syntax ("+ pattern" or "- pattern") verbatim in Custom Rules / Dev Presets
        if (allowExplicitRcloneSyntax
            && (trimmed.StartsWith("+ ", StringComparison.Ordinal) || trimmed.StartsWith("- ", StringComparison.Ordinal))
            && trimmed.Length > 2)
        {
            var explicitInclude = trimmed[0] == '+';
            var explicitBody = NormalizeSlashes(trimmed[2..].Trim());
            if (string.IsNullOrWhiteSpace(explicitBody))
            {
                return null;
            }

            return (trimmed, explicitInclude, [explicitBody]);
        }

        var isInclude = false;
        var pattern = trimmed;

        if (pattern.StartsWith('!'))
        {
            isInclude = true;
            pattern = pattern[1..].Trim();
            if (string.IsNullOrEmpty(pattern))
            {
                return null;
            }
        }
        else if (pattern.StartsWith(@"\#", StringComparison.Ordinal) || pattern.StartsWith(@"\!", StringComparison.Ordinal))
        {
            pattern = pattern[1..];
        }

        pattern = NormalizeSlashes(pattern);

        if (pattern.StartsWith("./", StringComparison.Ordinal))
        {
            pattern = "/" + pattern[2..];
        }

        while (pattern.Contains("//", StringComparison.Ordinal))
        {
            pattern = pattern.Replace("//", "/", StringComparison.Ordinal);
        }

        if (pattern is "/" or "")
        {
            return null;
        }

        var bodies = ExpandPatternToRcloneBodies(pattern, nestedScopeDir);
        return bodies.Count > 0 ? (trimmed, isInclude, bodies) : null;
    }

    private static List<string> ExpandPatternToRcloneBodies(string pattern, string? nestedScopeDir)
    {
        // Strip leading "**/" because in real rclone fs/filter/glob.go, unanchored patterns already
        // compile with "(^|/)" and leading "**/" forces a mandatory '/' that breaks root matching.
        var hadLeadingDoubleStar = false;
        while (pattern.StartsWith("**/", StringComparison.Ordinal))
        {
            hadLeadingDoubleStar = true;
            pattern = pattern[3..];
        }

        if (pattern.Length == 0)
        {
            // Pattern was "**/" alone
            return ScopeSingleBody("**", isAnchored: false, nestedScopeDir);
        }

        if (pattern is "**" or "/**")
        {
            return ScopeSingleBody(pattern == "/**" ? "/**" : "**", isAnchored: pattern == "/**", nestedScopeDir);
        }

        var isDirectoryOnly = pattern.EndsWith('/');
        var isExplicitRecursiveDir = !isDirectoryOnly && pattern.EndsWith("/**", StringComparison.Ordinal);

        string core;
        if (isDirectoryOnly)
        {
            core = pattern[..^1];
            while (core.EndsWith("/**", StringComparison.Ordinal))
            {
                core = core[..^3];
            }
        }
        else if (isExplicitRecursiveDir)
        {
            core = pattern[..^3];
            while (core.EndsWith("/**", StringComparison.Ordinal))
            {
                core = core[..^3];
            }
        }
        else
        {
            core = pattern;
        }

        var isAnchored = false;
        if (!hadLeadingDoubleStar)
        {
            if (core.StartsWith('/'))
            {
                isAnchored = true;
                core = core[1..];
            }
            else if (core.Contains('/'))
            {
                // Per .gitignore spec: an interior slash anchors the pattern to the ignore file's directory
                isAnchored = true;
            }
        }
        else
        {
            core = core.TrimStart('/');
        }

        if (string.IsNullOrEmpty(core))
        {
            return [];
        }

        var coreVariants = ExpandInteriorDoubleStar(core);
        var bodies = new List<string>(coreVariants.Count * 2);

        if (isDirectoryOnly || isExplicitRecursiveDir)
        {
            foreach (var variant in coreVariants)
            {
                var unScoped = isAnchored ? $"/{variant}/**" : $"{variant}/**";
                AddUnique(bodies, ScopeSingleBody(unScoped, isAnchored, nestedScopeDir));
            }

            return bodies;
        }

        // Unslashed .gitignore pattern matches BOTH files AND directories (plus all contents inside them).
        // Emit primary file rule first (so ConvertLine displays the file rule, e.g. "- Makefile")
        // followed by companion directory-contents rule ("- Makefile/**", "- node_modules/**", "- /dist/**")
        // unless the pattern is bare unanchored "*" or already ends with "**".
        foreach (var variant in coreVariants)
        {
            var fileBody = isAnchored ? $"/{variant}" : variant;
            AddUnique(bodies, ScopeSingleBody(fileBody, isAnchored, nestedScopeDir));

            var skipCompanionDirRule =
                (!isAnchored && variant == "*")
                || variant == "**"
                || variant.EndsWith("/**", StringComparison.Ordinal);

            if (!skipCompanionDirRule)
            {
                var dirBody = $"{fileBody}/**";
                AddUnique(bodies, ScopeSingleBody(dirBody, isAnchored, nestedScopeDir));
            }
        }

        return bodies;
    }

    private static List<string> ScopeSingleBody(string unScopedBody, bool isAnchored, string? nestedScopeDir)
    {
        if (string.IsNullOrEmpty(nestedScopeDir))
        {
            return [unScopedBody];
        }

        var trimmedBody = unScopedBody.TrimStart('/');
        if (isAnchored)
        {
            return [$"/{nestedScopeDir}/{trimmedBody}"];
        }

        // Unanchored rule in a nested ignore file applies both directly inside nestedScopeDir (depth 0)
        // and inside any descendant directory beneath nestedScopeDir (depth >= 1).
        return
        [
            $"/{nestedScopeDir}/{trimmedBody}",
            $"/{nestedScopeDir}/**/{trimmedBody}"
        ];
    }

    private static List<string> ExpandInteriorDoubleStar(string core)
    {
        if (!core.Contains("/**/", StringComparison.Ordinal))
        {
            return [core];
        }

        // Emit zero-directory collapsed variants alongside original "/**/" forms so e.g. "a/**/b"
        // matches BOTH "a/b" and "a/x/y/b" under rclone's globToRegexp.
        var results = new List<string> { core };
        var idx = 0;
        while (idx < results.Count && results.Count < MaxInteriorDoubleStarExpansions)
        {
            var current = results[idx++];
            var searchStart = 0;
            while (results.Count < MaxInteriorDoubleStarExpansions)
            {
                var pos = current.IndexOf("/**/", searchStart, StringComparison.Ordinal);
                if (pos < 0)
                {
                    break;
                }

                var collapsed = string.Concat(current.AsSpan(0, pos), "/", current.AsSpan(pos + 4));
                if (!results.Contains(collapsed))
                {
                    results.Add(collapsed);
                }

                searchStart = pos + 1;
            }
        }

        return results;
    }

    private static void AddUnique(List<string> destination, IEnumerable<string> items)
    {
        foreach (var item in items)
        {
            if (!destination.Contains(item))
            {
                destination.Add(item);
            }
        }
    }

    private static string? ExtractNestedScopeDir(string sourceName)
    {
        if (string.IsNullOrWhiteSpace(sourceName))
        {
            return null;
        }

        var normalized = NormalizeSlashes(sourceName.Trim()).Trim('/');
        var lastSlash = normalized.LastIndexOf('/');
        return lastSlash > 0 ? normalized[..lastSlash] : null;
    }

    private static int GetSourceDepth(string sourceName)
    {
        var scopeDir = ExtractNestedScopeDir(sourceName);
        if (string.IsNullOrEmpty(scopeDir))
        {
            return 0;
        }

        return scopeDir.Count(c => c == '/') + 1;
    }

    private static List<CompiledRuleEntry> Deduplicate(
        IEnumerable<CompiledRuleEntry> entries,
        HashSet<string> seenRules)
    {
        var result = new List<CompiledRuleEntry>();
        foreach (var entry in entries)
        {
            if (seenRules.Add(entry.RcloneRule))
            {
                result.Add(entry);
            }
        }

        return result;
    }

    private static string NormalizeSlashes(string value)
        => value.Replace('\\', '/');

    private static string NormalizeTargetPath(string targetPath, out bool hadTrailingSlash)
    {
        var normalized = NormalizeSlashes(targetPath.Trim());
        hadTrailingSlash = normalized.EndsWith('/');

        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        normalized = normalized.Trim('/');

        while (normalized.Contains("//", StringComparison.Ordinal))
        {
            normalized = normalized.Replace("//", "/", StringComparison.Ordinal);
        }

        return normalized;
    }

    private static bool MatchesRclonePattern(string patternBody, string normalizedPath, bool isDirectory)
    {
        if (string.IsNullOrEmpty(patternBody))
        {
            return false;
        }

        if (CompiledPatternCache.TryGetValue(patternBody, out var matcher))
        {
            return matcher.IsMatch(normalizedPath, isDirectory);
        }

        if (CompiledPatternCache.Count >= MaxCompiledPatternCacheEntries)
        {
            CompiledPatternCache.Clear();
        }

        matcher = CompiledPatternCache.GetOrAdd(patternBody, static body => CompiledPatternMatcher.Create(body));
        return matcher.IsMatch(normalizedPath, isDirectory);
    }

    private static string GlobToRegexFragment(string glob)
    {
        var sb = new StringBuilder(glob.Length * 2);
        var i = 0;
        while (i < glob.Length)
        {
            // Match real rclone fs/filter/glob.go: "**" -> ".*" (any '/' after "**" remains a mandatory literal '/')
            if (i + 1 < glob.Length && glob[i] == '*' && glob[i + 1] == '*')
            {
                sb.Append(".*");
                i += 2;
                continue;
            }

            var ch = glob[i];
            switch (ch)
            {
                case '*':
                    sb.Append("[^/]*");
                    break;
                case '?':
                    sb.Append("[^/]");
                    break;
                case '[':
                    var closeIdx = glob.IndexOf(']', i + 1);
                    if (closeIdx > i + 1)
                    {
                        var charClass = glob[(i + 1)..closeIdx];
                        if (charClass.StartsWith('!'))
                        {
                            charClass = "^" + charClass[1..];
                        }

                        sb.Append('[').Append(charClass).Append(']');
                        i = closeIdx + 1;
                        continue;
                    }

                    sb.Append(@"\[");
                    break;
                default:
                    sb.Append(Regex.Escape(ch.ToString()));
                    break;
            }

            i++;
        }

        return sb.ToString();
    }

    private sealed record IgnoreFileStamp(string FullPath, long Length, long LastWriteUtcTicks);

    private sealed record CachedCompilationEntry(
        string NormalizedLocalPath,
        CompiledFilterDocument Document,
        DateTime CachedAtUtc,
        long RootDirLastWriteUtcTicks,
        IReadOnlyList<IgnoreFileStamp> FileStamps);

    private sealed class CompiledPatternMatcher
    {
        private static readonly CompiledPatternMatcher Never = new(matchAll: false, null, null);
        private static readonly CompiledPatternMatcher Always = new(matchAll: true, null, null);

        private readonly bool _matchAll;
        private readonly Regex? _fileRegex;
        private readonly Regex? _dirRegex;

        private CompiledPatternMatcher(bool matchAll, Regex? fileRegex, Regex? dirRegex)
        {
            _matchAll = matchAll;
            _fileRegex = fileRegex;
            _dirRegex = dirRegex;
        }

        public static CompiledPatternMatcher Create(string patternBody)
        {
            if (string.IsNullOrEmpty(patternBody))
            {
                return Never;
            }

            if (patternBody is "**" or "/**")
            {
                return Always;
            }

            // Mirror rclone fs/filter/glob.go anchoring:
            // Leading '/' anchors to root (^); otherwise unanchored ((?:^|/)).
            var anchored = patternBody.StartsWith('/');
            var body = anchored ? patternBody[1..] : patternBody;
            var anchorPrefix = anchored ? "^" : "(?:^|/)";

            // Directory pattern ending with '/' (e.g., "bin/", "/build/", "**/bin/")
            if (body.EndsWith('/'))
            {
                var dirCore = body.TrimEnd('/');
                if (dirCore.Length == 0)
                {
                    return Always;
                }

                var coreRegex = GlobToRegexFragment(dirCore);
                return new CompiledPatternMatcher(
                    matchAll: false,
                    fileRegex: TryCompileRegex($"{anchorPrefix}{coreRegex}/.*$"),
                    dirRegex: TryCompileRegex($"{anchorPrefix}{coreRegex}(?:/.*)?$"));
            }

            // Recursive directory pattern ending with '/**' (e.g., "node_modules/**", "/build/**", "/src/ui/**/dist/**")
            if (body.EndsWith("/**", StringComparison.Ordinal))
            {
                var dirCore = body[..^3];
                if (dirCore.Length == 0)
                {
                    return Always;
                }

                var coreRegex = GlobToRegexFragment(dirCore);
                return new CompiledPatternMatcher(
                    matchAll: false,
                    fileRegex: TryCompileRegex($"{anchorPrefix}{coreRegex}/.*$"),
                    dirRegex: TryCompileRegex($"{anchorPrefix}{coreRegex}(?:/.*)?$"));
            }

            // Standard file/path pattern (e.g., "Makefile", "*.env", "/dist", "/src/temp/*.log")
            var standardRegex = TryCompileRegex($"{anchorPrefix}{GlobToRegexFragment(body)}$");
            return new CompiledPatternMatcher(matchAll: false, standardRegex, standardRegex);
        }

        public bool IsMatch(string normalizedPath, bool isDirectory)
        {
            if (_matchAll)
            {
                return true;
            }

            var regex = isDirectory ? _dirRegex : _fileRegex;
            if (regex is null)
            {
                return false;
            }

            try
            {
                return regex.IsMatch(normalizedPath);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        private static Regex? TryCompileRegex(string pattern)
        {
            try
            {
                return new Regex(
                    pattern,
                    RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    RegexMatchTimeout);
            }
            catch (RegexParseException)
            {
                return null;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }
    }
}
