using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SteamRip.Core.Downloads;

namespace SteamRip.Core.Catalog;

/// <summary>Fetches posts from the steamrip.com WordPress REST API, newest-modified first.</summary>
public sealed class CatalogClient(
    HttpClient http,
    string baseUrl = "https://steamrip.com",
    ILogger<CatalogClient>? logger = null
)
{
    private const string Fields = "id,slug,link,title,modified_gmt,date_gmt,acf,content,categories";
    private readonly ILogger _log = logger ?? NullLogger<CatalogClient>.Instance;
    private bool _curl;

    public async Task<IReadOnlyList<CatalogPost>> GetPageAsync(
        int page,
        int perPage = 100,
        CancellationToken ct = default
    )
    {
        var url =
            $"{baseUrl}/wp-json/wp/v2/posts?per_page={perPage}&page={page}&orderby=modified&order=desc&_fields={Fields}";
        for (var attempt = 1; ; attempt++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var (status, body, retryAfter) = await FetchAsync(url, ct);
            switch (status)
            {
                case HttpStatusCode.BadRequest:
                    _log.LogDebug("REST page {Page}: 400 → past the last page", page);
                    return [];
                case HttpStatusCode.TooManyRequests
                or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.BadGateway when attempt <= 6:
                {
                    // The site rate-limits bursts of REST calls (seen at ~40 pages). Honour Retry-After, else back off geometrically.
                    var wait =
                        retryAfter
                        ?? TimeSpan.FromSeconds(Math.Min(120, 10 * Math.Pow(2, attempt - 1)));
                    _log.LogWarning(
                        "REST page {Page}: HTTP {Status}, backing off {Wait}s (attempt {Attempt}/6)",
                        page,
                        (int)status,
                        (int)wait.TotalSeconds,
                        attempt
                    );
                    await Task.Delay(wait, ct);
                    continue;
                }
            }
            EnsureSuccess(status, url);
            var posts = CatalogParser.Parse(body);
            _log.LogDebug(
                "REST page {Page}: {Count} posts in {Ms} ms",
                page,
                posts.Count,
                sw.ElapsedMilliseconds
            );
            return posts;
        }
    }

    /// <summary>
    /// The site's own popularity ranking: post ids from <c>/top-games/</c> (24 per page, "most viewed"), first
    /// <paramref name="pages"/> pages, politeness delay between them. The REST API has nothing comparable.
    /// </summary>
    public async Task<IReadOnlyList<long>> GetTopGamesAsync(
        int pages,
        CancellationToken ct = default
    )
    {
        var ids = new List<long>();
        for (var page = 1; page <= pages; page++)
        {
            var url = page == 1 ? $"{baseUrl}/top-games/" : $"{baseUrl}/top-games/page/{page}/";
            var (status, body, _) = await FetchAsync(url, ct);
            if (status == HttpStatusCode.NotFound)
                break;
            EnsureSuccess(status, url);
            var found = CatalogParser.ParseTopGames(body);
            if (found.Count == 0)
                break;
            ids.AddRange(found.Where(id => !ids.Contains(id)));
            if (page < pages)
                await Task.Delay(1500, ct);
        }
        _log.LogInformation(
            "Top games: {Count} ranked posts from {Pages} page(s)",
            ids.Count,
            pages
        );
        return ids;
    }

    /// <summary>All categories (the site has ~20, used as genres). One request.</summary>
    public async Task<IReadOnlyList<Category>> GetCategoriesAsync(CancellationToken ct = default)
    {
        var url = $"{baseUrl}/wp-json/wp/v2/categories?per_page=100&_fields=id,name,count";
        var (status, body, _) = await FetchAsync(url, ct);
        EnsureSuccess(status, url);
        var cats = CatalogParser.ParseCategories(body);
        _log.LogInformation("Categories: {Count}", cats.Count);
        return cats;
    }

    /// <summary>Yields posts modified after <paramref name="since"/> (exclusive), stopping at the first older page. One request per 100 posts.</summary>
    public async IAsyncEnumerable<CatalogPost> GetModifiedSinceAsync(
        DateTime? since,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default
    )
    {
        _log.LogInformation(
            since is null ? "Catalog sync: full" : "Catalog sync: posts modified after {Since:u}",
            since
        );
        for (var page = 1; ; page++)
        {
            var posts = await GetPageAsync(page, 100, ct);
            if (posts.Count == 0)
                yield break;
            foreach (var p in posts)
            {
                if (since is { } s && p.ModifiedUtc <= s)
                    yield break;
                yield return p;
            }
            if (posts.Count < 100)
                yield break;
            await Task.Delay(1500, ct); // politeness delay between pages; 429s are handled in GetPageAsync
        }
    }

    private async Task<(HttpStatusCode Status, string Body, TimeSpan? RetryAfter)> FetchAsync(
        string url,
        CancellationToken ct
    )
    {
        if (!_curl)
        {
            using var resp = await http.GetAsync(url, ct);
            var mitigated = resp.Headers.TryGetValues("cf-mitigated", out var vals)
                ? vals.FirstOrDefault()
                : null;
            if (
                CatalogCurl.IsChallenge((int)resp.StatusCode, mitigated)
                && CatalogCurl.Find() is not null
            )
            {
                _log.LogWarning(
                    "Catalog {Url}: HTTP 403 cf-mitigated={Mit}; falling back to curl",
                    url,
                    mitigated
                );
                _curl = true;
            }
            else
            {
                return (
                    resp.StatusCode,
                    await resp.Content.ReadAsStringAsync(ct),
                    resp.Headers.RetryAfter?.Delta
                );
            }
        }

        // User-Agent is a structured header: TryGetValues splits on spaces, so curl would send "Mozilla/5.0".
        var ua =
            http.DefaultRequestHeaders.UserAgent.Count > 0
                ? http.DefaultRequestHeaders.UserAgent.ToString()
                : Downloader.DefaultUserAgent;
        var (code, body, retry) = await CatalogCurl.GetAsync(url, ua, ct);
        return ((HttpStatusCode)code, body, retry);
    }

    private static void EnsureSuccess(HttpStatusCode status, string url)
    {
        if ((int)status is >= 200 and <= 299)
            return;
        throw new HttpRequestException(
            $"HTTP {(int)status} {status} from {url}",
            inner: null,
            status
        );
    }
}
