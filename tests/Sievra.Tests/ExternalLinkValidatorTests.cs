using Sievra.Contracts;
using Sievra.Contracts.Platform;

namespace Sievra.Tests;

public sealed class ExternalLinkValidatorTests
{
    [Fact]
    public void SupportUrls_Constants_AreValidHttpsUrls()
    {
        var koFiOk = ExternalLinkValidator.TryValidateHttpsUrl(SievraConstants.Support.KoFiUrl, out var koFiUri);
        var trakteerOk = ExternalLinkValidator.TryValidateHttpsUrl(SievraConstants.Support.TrakteerUrl, out var trakteerUri);

        Assert.True(koFiOk);
        Assert.NotNull(koFiUri);
        Assert.Equal("https://ko-fi.com/kevinap29", koFiUri.AbsoluteUri);

        Assert.True(trakteerOk);
        Assert.NotNull(trakteerUri);
        Assert.Equal("https://trakteer.id/kevinap29", trakteerUri.AbsoluteUri);

        Assert.Equal("GPL-3.0", SievraConstants.Support.LicenseName);
        Assert.Equal("Copyright (c) 2026 mainapidev and Sievra Contributors", SievraConstants.Support.CopyrightNotice);
    }

    [Theory]
    [InlineData("https://ko-fi.com/kevinap29")]
    [InlineData("https://trakteer.id/kevinap29")]
    [InlineData("https://github.com/kevinap29/sievra")]
    [InlineData("https://github.com/kevinap29/sievra/releases?tag=v1.0.0#assets")]
    [InlineData("HTTPS://EXAMPLE.COM/docs")]
    public void TryValidateHttpsUrl_ValidHttpsUrls_ReturnsTrueAndParsedUri(string url)
    {
        var ok = ExternalLinkValidator.TryValidateHttpsUrl(url, out var uri);

        Assert.True(ok);
        Assert.NotNull(uri);
        Assert.Equal(Uri.UriSchemeHttps, uri.Scheme);
        Assert.False(string.IsNullOrWhiteSpace(uri.Host));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    [InlineData("http://ko-fi.com/kevinap29")]
    [InlineData("http://trakteer.id/kevinap29")]
    [InlineData("http://github.com/kevinap29/sievra")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("file://server/share/doc.txt")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("ftp://files.example.com/archive.zip")]
    [InlineData("mailto:support@example.com")]
    [InlineData("/relative/path")]
    [InlineData("ko-fi.com/kevinap29")]
    [InlineData("https://")]
    [InlineData("https:///only-path")]
    [InlineData("https://example.com/path with spaces")]
    [InlineData(" https://ko-fi.com/kevinap29 ")]
    [InlineData("not a valid uri at all")]
    public void TryValidateHttpsUrl_InvalidOrNonHttpsUrls_ReturnsFalseAndNullUri(string? rawUrl)
    {
        var ok = ExternalLinkValidator.TryValidateHttpsUrl(rawUrl, out var uri);

        Assert.False(ok);
        Assert.Null(uri);
    }
}
