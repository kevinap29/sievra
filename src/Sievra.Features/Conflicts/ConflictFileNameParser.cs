using System.Globalization;
using System.Text.RegularExpressions;

namespace Sievra.Features.Conflicts;

public sealed record ParsedConflictFile(
    string BaseRelativePath,
    string BaseFileName,
    string VariantRelativePath,
    string VariantFileName,
    int ConflictNumber);

public static partial class ConflictFileNameParser
{
    public static bool TryParse(string? relativePath, out ParsedConflictFile? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        var normalized = relativePath.Replace('\\', '/').Trim().Trim('/');
        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        var lastSlash = normalized.LastIndexOf('/');
        var dirPrefix = lastSlash >= 0 ? normalized[..lastSlash] : string.Empty;
        var fileName = lastSlash >= 0 ? normalized[(lastSlash + 1)..] : normalized;

        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        var match = ConflictFileNameRegex().Match(fileName);
        if (!match.Success)
        {
            return false;
        }

        var prefix = match.Groups["prefix"].Value;
        var numText = match.Groups["num"].Value;
        var suffix = match.Groups["suffix"].Value;

        if (string.IsNullOrEmpty(prefix)
            || !int.TryParse(numText, NumberStyles.None, CultureInfo.InvariantCulture, out var conflictNumber))
        {
            return false;
        }

        var baseFileName = prefix + suffix;
        if (string.IsNullOrWhiteSpace(baseFileName) || baseFileName is "." or "..")
        {
            return false;
        }

        var baseRelativePath = string.IsNullOrEmpty(dirPrefix)
            ? baseFileName
            : $"{dirPrefix}/{baseFileName}";

        parsed = new ParsedConflictFile(
            BaseRelativePath: baseRelativePath,
            BaseFileName: baseFileName,
            VariantRelativePath: normalized,
            VariantFileName: fileName,
            ConflictNumber: conflictNumber);

        return true;
    }

    [GeneratedRegex(@"^(?<prefix>.+)\.conflict(?<num>\d+)(?<suffix>\..+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConflictFileNameRegex();
}
