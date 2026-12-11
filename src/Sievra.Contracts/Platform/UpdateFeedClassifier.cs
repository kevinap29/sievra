namespace Sievra.Contracts.Platform;

public enum UpdateFeedKind
{
    None,
    GitHub,
    HttpUrl,
    Invalid
}

public sealed record UpdateFeedClassification(
    UpdateFeedKind Kind,
    string? NormalizedUrl,
    string? ErrorMessage);

public static class UpdateFeedClassifier
{
    public static UpdateFeedClassification Classify(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return new UpdateFeedClassification(UpdateFeedKind.None, null, null);
        }

        var trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return new UpdateFeedClassification(
                UpdateFeedKind.Invalid,
                null,
                $"Update feed URL '{trimmed}' is not a valid absolute URI.");
        }

        if (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            var isLoopback = uri.IsLoopback
                || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);

            if (!isLoopback)
            {
                return new UpdateFeedClassification(
                    UpdateFeedKind.Invalid,
                    null,
                    "Insecure remote HTTP update feed rejected. Remote update feeds must use HTTPS (HTTP is permitted only for localhost/127.0.0.1 testing).");
            }

            return new UpdateFeedClassification(
                UpdateFeedKind.HttpUrl,
                trimmed.TrimEnd('/'),
                null);
        }

        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return new UpdateFeedClassification(
                UpdateFeedKind.Invalid,
                null,
                $"Unsupported update feed scheme '{uri.Scheme}'. Only HTTPS (or local loopback HTTP) is supported.");
        }

        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase))
        {
            var segments = uri.AbsolutePath
                .Trim('/')
                .Split('/', StringSplitOptions.RemoveEmptyEntries);

            if (segments.Length < 2)
            {
                return new UpdateFeedClassification(
                    UpdateFeedKind.Invalid,
                    null,
                    "GitHub update feed must include both owner and repository (e.g. https://github.com/owner/repo).");
            }

            var owner = segments[0];
            var repo = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
                ? segments[1][..^4]
                : segments[1];

            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(repo))
            {
                return new UpdateFeedClassification(
                    UpdateFeedKind.Invalid,
                    null,
                    "GitHub update feed must include a valid owner and repository name.");
            }

            return new UpdateFeedClassification(
                UpdateFeedKind.GitHub,
                $"https://github.com/{owner}/{repo}",
                null);
        }

        return new UpdateFeedClassification(
            UpdateFeedKind.HttpUrl,
            trimmed.TrimEnd('/'),
            null);
    }
}
