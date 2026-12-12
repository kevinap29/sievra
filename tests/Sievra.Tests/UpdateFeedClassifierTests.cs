using Sievra.Contracts.Platform;

namespace Sievra.Tests;

public sealed class UpdateFeedClassifierTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Classify_EmptyOrWhitespace_ReturnsNone(string? url)
    {
        var result = UpdateFeedClassifier.Classify(url);

        Assert.Equal(UpdateFeedKind.None, result.Kind);
        Assert.Null(result.NormalizedUrl);
        Assert.Null(result.ErrorMessage);
    }

    [Theory]
    [InlineData("https://github.com/org/sievra", "https://github.com/org/sievra")]
    [InlineData("  https://github.com/org/sievra/  ", "https://github.com/org/sievra")]
    [InlineData("https://github.com/org/sievra.git", "https://github.com/org/sievra")]
    [InlineData("https://github.com/org/sievra/releases", "https://github.com/org/sievra")]
    public void Classify_ValidGitHubRepoUrl_ReturnsGitHub(string input, string expectedNormalized)
    {
        var result = UpdateFeedClassifier.Classify(input);

        Assert.Equal(UpdateFeedKind.GitHub, result.Kind);
        Assert.Equal(expectedNormalized, result.NormalizedUrl);
        Assert.Null(result.ErrorMessage);
    }

    [Theory]
    [InlineData("https://updates.sievra.app/win", "https://updates.sievra.app/win")]
    [InlineData("https://updates.sievra.app/win/", "https://updates.sievra.app/win")]
    [InlineData("http://127.0.0.1:8080/feed", "http://127.0.0.1:8080/feed")]
    [InlineData("http://localhost:5000/releases/", "http://localhost:5000/releases")]
    public void Classify_ValidHttpsOrLoopbackHttpFeed_ReturnsHttpUrl(string input, string expectedNormalized)
    {
        var result = UpdateFeedClassifier.Classify(input);

        Assert.Equal(UpdateFeedKind.HttpUrl, result.Kind);
        Assert.Equal(expectedNormalized, result.NormalizedUrl);
        Assert.Null(result.ErrorMessage);
    }

    [Theory]
    [InlineData("http://evil.example.com/feed")]
    [InlineData("http://updates.sievra.app/win")]
    [InlineData("https://github.com/only-owner")]
    [InlineData("ftp://files.example.com/sievra")]
    [InlineData("not-a-valid-uri")]
    public void Classify_InsecureOrMalformedFeed_ReturnsInvalid(string input)
    {
        var result = UpdateFeedClassifier.Classify(input);

        Assert.Equal(UpdateFeedKind.Invalid, result.Kind);
        Assert.Null(result.NormalizedUrl);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }
}
