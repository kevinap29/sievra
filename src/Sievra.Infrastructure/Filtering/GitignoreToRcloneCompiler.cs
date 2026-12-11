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
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(250);

    public ConvertedRuleDto? ConvertLine(string rawLine)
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

        // Allow direct rclone syntax in custom rules ("+ pattern" or "- pattern")
        if ((trimmed.StartsWith("+ ", StringComparison.Ordinal) || trimmed.StartsWith("- ", StringComparison.Ordinal))
            && trimmed.Length > 2)
        {
            var explicitInclude = trimmed[0] == '+';
            var explicitBody = NormalizeSlashes(trimmed[2..].Trim());
            if (string.IsNullOrWhiteSpace(explicitBody))
            {
                return null;
            }

            var explicitRule = $"{(explicitInclude ? '+' : '-')} {explicitBody}";
            return new ConvertedRuleDto(trimmed, explicitRule, explicitInclude);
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

        var convertedBody = ConvertPatternBody(pattern);
        var rule = $"{(isInclude ? '+' : '-')} {convertedBody}";
        return new ConvertedRuleDto(trimmed, rule, isInclude);
    }

    public IReadOnlyList<DetectedIgnoreFileDto> ScanFolderRootIgnoreFiles(
        string localPath,
        IReadOnlySet<string>? enabledTypes = null)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !Directory.Exists(localPath))
        {
            return [];
        }

        var detected = new List<DetectedIgnoreFileDto>();
        foreach (var fileName in SievraConstants.SupportedIgnoreFiles)
        {
            var fullPath = Path.Combine(localPath, fileName);
            if (!File.Exists(fullPath))
            {
                continue;
            }

            string[] lines;
            try
            {
                lines = File.ReadAllLines(fullPath);
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            var isEnabled = enabledTypes is null || enabledTypes.Contains(fileName);
            var rules = ConvertLines(lines);
            detected.Add(new DetectedIgnoreFileDto(fileName, isEnabled, rules));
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
        var autoSources = new List<(string SourceName, bool IsTypeEnabled, IReadOnlyList<string> RawLines)>();

        if (!string.IsNullOrWhiteSpace(localPath) && Directory.Exists(localPath))
        {
            foreach (var fileName in SievraConstants.SupportedIgnoreFiles)
            {
                var fullPath = Path.Combine(localPath, fileName);
                if (!File.Exists(fullPath))
                {
                    continue;
                }

                try
                {
                    var lines = File.ReadAllLines(fullPath);
                    autoSources.Add((fileName, enabledSet.Contains(fileName), lines));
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
        }

        return CompileFromRawSources(autoSources, autoWatchIgnoreFiles, enabledPresets, customRules);
    }

    public CompiledFilterDocument CompileFromRawSources(
        IReadOnlyList<(string SourceName, bool IsTypeEnabled, IReadOnlyList<string> RawLines)> autoFiles,
        bool autoWatchIgnoreFiles,
        IReadOnlyCollection<string> enabledPresets,
        IReadOnlyCollection<string> customRules)
    {
        var detectedDtos = new List<DetectedIgnoreFileDto>(autoFiles.Count);

        var explicitIncludes = new List<CompiledRuleEntry>();
        var customExcludes = new List<CompiledRuleEntry>();
        var presetExcludes = new List<CompiledRuleEntry>();
        var autoExcludes = new List<CompiledRuleEntry>();

        // 1. Parse Custom Rules (highest precedence)
        var parsedCustom = ParseSourceRules(customRules, "Custom Rules");
        foreach (var entry in parsedCustom)
        {
            if (entry.IsInclude)
            {
                explicitIncludes.Add(entry);
            }
            else
            {
                customExcludes.Add(entry);
            }
        }

        // 2. Parse Dev Presets
        var parsedPresets = ParseSourceRules(enabledPresets, "Dev Preset");
        foreach (var entry in parsedPresets)
        {
            if (entry.IsInclude)
            {
                explicitIncludes.Add(entry);
            }
            else
            {
                presetExcludes.Add(entry);
            }
        }

        // 3. Parse Auto-Detected Ignore Files
        foreach (var (sourceName, isTypeEnabled, rawLines) in autoFiles)
        {
            var converted = ConvertLines(rawLines);
            detectedDtos.Add(new DetectedIgnoreFileDto(sourceName, isTypeEnabled, converted));

            if (!autoWatchIgnoreFiles || !isTypeEnabled)
            {
                continue;
            }

            var resolvedEntries = ResolveSingleSourceLastMatchWins(rawLines, sourceName);
            foreach (var entry in resolvedEntries)
            {
                if (entry.IsInclude)
                {
                    explicitIncludes.Add(entry);
                }
                else
                {
                    autoExcludes.Add(entry);
                }
            }
        }

        // Deduplicate while preserving first-match-wins block ordering:
        // Block 1: Explicit Includes (+)
        // Block 2: Custom Excludes (-)
        // Block 3: Dev Presets (-)
        // Block 4: Auto-Imported Excludes (-)
        var seenRules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var finalIncludes = Deduplicate(explicitIncludes, seenRules);
        var finalCustomExcludes = Deduplicate(customExcludes, seenRules);
        var finalPresetExcludes = Deduplicate(presetExcludes, seenRules);
        var finalAutoExcludes = Deduplicate(autoExcludes, seenRules);

        var allRules = new List<CompiledRuleEntry>(
            finalIncludes.Count + finalCustomExcludes.Count + finalPresetExcludes.Count + finalAutoExcludes.Count);
        allRules.AddRange(finalIncludes);
        allRules.AddRange(finalCustomExcludes);
        allRules.AddRange(finalPresetExcludes);
        allRules.AddRange(finalAutoExcludes);

        var sections = new List<string>();
        if (finalIncludes.Count > 0)
        {
            sections.Add("# --- Explicit Includes (+) ---\n" + string.Join('\n', finalIncludes.Select(r => r.RcloneRule)));
        }

        if (finalCustomExcludes.Count > 0)
        {
            sections.Add("# --- Custom Excludes (-) ---\n" + string.Join('\n', finalCustomExcludes.Select(r => r.RcloneRule)));
        }

        if (finalPresetExcludes.Count > 0)
        {
            sections.Add("# --- Dev Presets (-) ---\n" + string.Join('\n', finalPresetExcludes.Select(r => r.RcloneRule)));
        }

        if (finalAutoExcludes.Count > 0)
        {
            var grouped = finalAutoExcludes.GroupBy(r => r.Source);
            var autoLines = new List<string> { "# --- Auto-Imported Excludes (-) ---" };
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
        var tempPath = finalPath + ".tmp";

        await File.WriteAllTextAsync(tempPath, compiledFilterText, Utf8NoBom, ct).ConfigureAwait(false);
        File.Move(tempPath, finalPath, overwrite: true);
        return finalPath;
    }

    public void DeleteFilterFileIfExists(Guid syncPairId)
    {
        var path = appPaths.GetFilterFilePath(syncPairId);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private List<ConvertedRuleDto> ConvertLines(IEnumerable<string> rawLines)
    {
        var list = new List<ConvertedRuleDto>();
        foreach (var line in rawLines)
        {
            var converted = ConvertLine(line);
            if (converted is not null)
            {
                list.Add(converted);
            }
        }

        return list;
    }

    private List<CompiledRuleEntry> ParseSourceRules(IEnumerable<string> rawLines, string sourceName)
        => ResolveSingleSourceLastMatchWins(rawLines, sourceName);

    private List<CompiledRuleEntry> ResolveSingleSourceLastMatchWins(IEnumerable<string> rawLines, string sourceName)
    {
        // Within a single gitignore source, if the exact same pattern body is both included and excluded,
        // the later declaration wins (gitignore last-match-wins).
        var ordered = new List<CompiledRuleEntry>();
        foreach (var rawLine in rawLines)
        {
            var converted = ConvertLine(rawLine);
            if (converted is null)
            {
                continue;
            }

            var body = converted.RcloneRule[2..];
            ordered.RemoveAll(existing => string.Equals(existing.PatternBody, body, StringComparison.OrdinalIgnoreCase));
            ordered.Add(new CompiledRuleEntry(
                converted.RawPattern,
                converted.RcloneRule,
                body,
                converted.IsInclude,
                sourceName));
        }

        return ordered;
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

    private static string ConvertPatternBody(string pattern)
    {
        // Already prefixed with **/ -> keep as-is
        if (pattern.StartsWith("**/", StringComparison.Ordinal))
        {
            return pattern;
        }

        // Anchored to root with leading / -> keep as-is
        if (pattern.StartsWith('/'))
        {
            return pattern;
        }

        // Trailing / with no other slash (directory at any depth): "bin/" -> "**/bin/"
        if (pattern.EndsWith('/'))
        {
            var withoutTrailing = pattern[..^1];
            return withoutTrailing.Contains('/')
                ? "/" + pattern
                : "**/" + pattern;
        }

        // Single-segment "dir/**" (common Dev Preset syntax): "node_modules/**" -> "**/node_modules/**"
        if (pattern.EndsWith("/**", StringComparison.Ordinal))
        {
            var prefix = pattern[..^3];
            return prefix.Contains('/')
                ? "/" + pattern
                : "**/" + pattern;
        }

        // Middle slash anchors pattern to root in .gitignore spec: "src/temp/*.log" -> "/src/temp/*.log"
        if (pattern.Contains('/'))
        {
            return "/" + pattern;
        }

        // Bare pattern without slash:
        // - Globs (*.tmp, *.env, foo?) or names with dots (keep.env, .env) stay bare
        // - Extensionless bare filenames (Makefile, LICENSE) become "**/Makefile" (NOT "Makefile/**")
        var hasWildcardOrDot = pattern.IndexOfAny(['*', '?', '[', '.']) >= 0;
        return hasWildcardOrDot ? pattern : "**/" + pattern;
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

        // Directory pattern ending with '/' (e.g., "**/bin/", "/build/", "/src/build/")
        if (patternBody.EndsWith('/'))
        {
            var anchored = patternBody.StartsWith('/');
            var dirCore = patternBody.Trim('/');
            var coreRegex = GlobToRegexFragment(dirCore);

            // Matches files inside the directory at any depth, OR the directory itself if isDirectory == true
            var fullRegex = anchored
                ? (isDirectory ? $"^{coreRegex}(?:/.*)?$" : $"^{coreRegex}/.*$")
                : (dirCore.StartsWith("**/", StringComparison.Ordinal)
                    ? (isDirectory ? $"^{coreRegex}(?:/.*)?$" : $"^{coreRegex}/.*$")
                    : (isDirectory ? $"^(?:.*/)?{coreRegex}(?:/.*)?$" : $"^(?:.*/)?{coreRegex}/.*$"));

            return SafeRegexIsMatch(normalizedPath, fullRegex);
        }

        // Pattern ending with '/**' (e.g., "**/node_modules/**", "/dist/**")
        if (patternBody.EndsWith("/**", StringComparison.Ordinal))
        {
            var anchored = patternBody.StartsWith('/');
            var core = patternBody[..^3].TrimStart('/');
            var coreRegex = GlobToRegexFragment(core);

            var fullRegex = anchored
                ? (isDirectory ? $"^{coreRegex}(?:/.*)?$" : $"^{coreRegex}/.*$")
                : (core.StartsWith("**/", StringComparison.Ordinal)
                    ? (isDirectory ? $"^{coreRegex}(?:/.*)?$" : $"^{coreRegex}/.*$")
                    : (isDirectory ? $"^(?:.*/)?{coreRegex}(?:/.*)?$" : $"^(?:.*/)?{coreRegex}/.*$"));

            return SafeRegexIsMatch(normalizedPath, fullRegex);
        }

        // Anchored file/path pattern (e.g., "/secret.txt", "/src/temp/*.log")
        if (patternBody.StartsWith('/'))
        {
            var core = patternBody[1..];
            var regex = $"^{GlobToRegexFragment(core)}$";
            return SafeRegexIsMatch(normalizedPath, regex);
        }

        // Pattern starting with "**/" (e.g., "**/Makefile", "**/foo/*.log")
        if (patternBody.StartsWith("**/", StringComparison.Ordinal))
        {
            var regex = $"^{GlobToRegexFragment(patternBody)}$";
            return SafeRegexIsMatch(normalizedPath, regex);
        }

        // Unanchored pattern without leading slash (e.g., "*.env", "keep.env", "*.tmp")
        var unanchoredRegex = $"^(?:.*/)?{GlobToRegexFragment(patternBody)}$";
        return SafeRegexIsMatch(normalizedPath, unanchoredRegex);
    }

    private static bool SafeRegexIsMatch(string input, string pattern)
    {
        try
        {
            return Regex.IsMatch(
                input,
                pattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                RegexMatchTimeout);
        }
        catch (RegexParseException)
        {
            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string GlobToRegexFragment(string glob)
    {
        var sb = new StringBuilder(glob.Length * 2);
        var i = 0;
        while (i < glob.Length)
        {
            // Handle "**/" -> zero or more directories
            if (i + 2 < glob.Length && glob[i] == '*' && glob[i + 1] == '*' && glob[i + 2] == '/')
            {
                sb.Append("(?:.*/)?");
                i += 3;
                continue;
            }

            // Handle "/**" -> anything beneath
            if (i + 2 < glob.Length && glob[i] == '/' && glob[i + 1] == '*' && glob[i + 2] == '*')
            {
                sb.Append("(?:/.*)?");
                i += 3;
                continue;
            }

            // Handle "**" -> match anything including '/'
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
}
