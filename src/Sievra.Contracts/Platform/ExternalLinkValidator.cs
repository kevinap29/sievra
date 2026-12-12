using System.Diagnostics.CodeAnalysis;

namespace Sievra.Contracts.Platform;

public static class ExternalLinkValidator
{
    public static bool TryValidateHttpsUrl(string? rawUrl, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }

        if (rawUrl.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return false;
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (parsed.IsFile || parsed.IsUnc || string.IsNullOrWhiteSpace(parsed.Host))
        {
            return false;
        }

        if (parsed.HostNameType == UriHostNameType.Unknown)
        {
            return false;
        }

        if (!Uri.IsWellFormedUriString(rawUrl, UriKind.Absolute))
        {
            return false;
        }

        uri = parsed;
        return true;
    }
}
