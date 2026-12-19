using SteamRip.Core.Catalog;

namespace SteamRip.Core.Tests;

public class CatalogCurlTests
{
    [Fact]
    public void Challenge_403_is_the_cf_mitigated_header()
    {
        Assert.True(CatalogCurl.IsChallenge(403, "challenge"));
        Assert.False(CatalogCurl.IsChallenge(403, null));
        Assert.False(CatalogCurl.IsChallenge(200, "challenge"));
    }

    [Fact]
    public void Parses_status_and_retry_after_from_curl_header_dump()
    {
        var dump =
            "HTTP/1.1 429 Too Many Requests\r\nRetry-After: 12\r\nContent-Type: text/plain\r\n\r\n";
        var (status, retry) = CatalogCurl.ParseHeaders(dump);
        Assert.Equal(429, status);
        Assert.Equal(TimeSpan.FromSeconds(12), retry);
    }

    [Fact]
    public void UserAgent_header_ToString_keeps_spaces_unlike_TryGetValues()
    {
        var http = new HttpClient();
        const string ua =
            "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/154.0.0.0 Safari/537.36";
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ua);
        Assert.True(http.DefaultRequestHeaders.TryGetValues("User-Agent", out var parts));
        Assert.True(parts.Count() > 1); // documents why CatalogClient must not take .First()
        Assert.Equal(ua, http.DefaultRequestHeaders.UserAgent.ToString());
    }
}
