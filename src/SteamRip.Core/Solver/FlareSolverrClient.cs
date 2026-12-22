using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace SteamRip.Core.Solver;

public sealed record SolveResult(
    string Html,
    string UserAgent,
    IReadOnlyDictionary<string, string> Cookies,
    string FinalUrl,
    int Status,
    string Message
);

/// <summary>Thin client for a FlareSolverr instance. Session ids come from <c>sessions.create</c> (UUID on stock builds, canonical <c>.v1.</c> ids on the smeinecke 3.10 fork). FileDitch/BuzzHeavier still need the fork's <c>sessions.action</c>.</summary>
public sealed class FlareSolverrClient(
    HttpClient http,
    Func<string> baseUrl,
    ILogger<FlareSolverrClient>? logger = null
)
{
    private readonly ILogger _log = logger ?? NullLogger<FlareSolverrClient>.Instance;

    public string BaseUrl => baseUrl().TrimEnd('/');

    /// <summary>Normalises user input: adds http:// when missing, strips trailing slashes.</summary>
    public static string NormalizeUrl(string input)
    {
        var u = input.Trim().TrimEnd('/');
        if (u.Length > 0 && !u.Contains("://", StringComparison.Ordinal))
            u = "http://" + u;
        return u;
    }

    /// <summary>GET / with a 5 s budget. Pass <paramref name="url"/> to probe an address other than the configured one.</summary>
    public async Task<bool> IsHealthyAsync(string? url = null, CancellationToken ct = default)
    {
        var target = url is null ? BaseUrl : NormalizeUrl(url);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var r = await http.GetAsync(target + "/", cts.Token);
            if (!r.IsSuccessStatusCode)
                _log.LogWarning(
                    "FlareSolverr health check at {Url}: HTTP {Status}",
                    target,
                    (int)r.StatusCode
                );
            return r.IsSuccessStatusCode;
        }
        catch (Exception e)
        {
            _log.LogWarning(
                "FlareSolverr health check at {Url} failed: {Error}",
                target,
                e.Message
            );
            return false;
        }
    }

    public async Task<JsonElement> CommandAsync(object body, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var cmd =
            body.GetType().GetProperty("cmd")?.GetValue(body)
            ?? (
                body is IDictionary<string, object?> d && d.TryGetValue("cmd", out var c) ? c : "?"
            );
        using var r = await http.PostAsJsonAsync(BaseUrl + "/v1", body, ct);
        var text = await r.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement.Clone();
        var status = root.TryGetProperty("status", out var s) ? s.GetString() : "?";
        var msg = root.TryGetProperty("message", out var m) ? m.GetString() : "";
        _log.LogDebug(
            "FlareSolverr {Cmd} → {Status} \"{Message}\" in {Ms} ms",
            cmd,
            status,
            msg,
            sw.ElapsedMilliseconds
        );
        return root;
    }

    public async Task<SolveResult> GetAsync(
        string url,
        string? session = null,
        int maxTimeoutMs = 90_000,
        bool disableMedia = false,
        CancellationToken ct = default
    )
    {
        var body = new Dictionary<string, object?>
        {
            ["cmd"] = "request.get",
            ["url"] = url,
            ["maxTimeout"] = maxTimeoutMs,
            ["disableMedia"] = disableMedia,
        };
        if (session is not null)
            body["session"] = session;
        _log.LogInformation(
            "FlareSolverr request.get {Url}{Session}",
            url,
            session is null ? "" : $" (session {session})"
        );
        var root = await CommandAsync(body, ct);
        var msg = root.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
        if (!root.TryGetProperty("solution", out var sol) || sol.ValueKind != JsonValueKind.Object)
        {
            _log.LogError("FlareSolverr request.get {Url} failed: {Message}", url, msg);
            throw new SolverException($"FlareSolverr: {msg}");
        }
        var cookies = new Dictionary<string, string>();
        if (sol.TryGetProperty("cookies", out var cs))
            foreach (var c in cs.EnumerateArray())
                cookies[c.GetProperty("name").GetString()!] =
                    c.GetProperty("value").GetString() ?? "";
        var result = new SolveResult(
            sol.TryGetProperty("response", out var resp) ? resp.GetString() ?? "" : "",
            sol.TryGetProperty("userAgent", out var ua) ? ua.GetString() ?? "" : "",
            cookies,
            sol.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "",
            sol.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Number
                ? st.GetInt32()
                : 0,
            msg
        );
        _log.LogDebug(
            "FlareSolverr solved {Url}: final {FinalUrl}, HTTP {Status}, {Bytes} bytes, cookies [{Cookies}]",
            url,
            result.FinalUrl,
            result.Status,
            result.Html.Length,
            string.Join(", ", cookies.Keys)
        );
        return result;
    }

    public async Task<Session> CreateSessionAsync(CancellationToken ct = default)
    {
        // Let the solver assign the id. Stock FlareSolverr returns a UUID; the 3.10 fork
        // returns '<owner>.v1.<32 hex>' and rejects homemade values like 'sr-…'.
        var root = await CommandAsync(new { cmd = "sessions.create" }, ct);
        var status = root.TryGetProperty("status", out var s) ? s.GetString() : null;
        var msg = root.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
        if (
            status != "ok"
            || !root.TryGetProperty("session", out var sid)
            || sid.GetString() is not { Length: > 0 } id
        )
        {
            _log.LogError("FlareSolverr sessions.create failed: {Message}", msg);
            throw new SolverException($"FlareSolverr: {msg}");
        }
        _log.LogDebug("FlareSolverr session {Session} created", id);
        return new Session(this, id);
    }

    /// <summary>Runs browser actions in a session; returns <c>solution.evalResult</c> of the last eval as raw JSON text, or null.</summary>
    public async Task<string?> ActionAsync(
        string session,
        object[] actions,
        CancellationToken ct = default
    )
    {
        _log.LogDebug(
            "FlareSolverr session {Session}: actions [{Actions}]",
            session,
            string.Join(", ", actions.Select(a => a.GetType().GetProperty("type")?.GetValue(a)))
        );
        var root = await CommandAsync(
            new
            {
                cmd = "sessions.action",
                session,
                actions,
            },
            ct
        );
        if (root.TryGetProperty("status", out var s) && s.GetString() != "ok")
        {
            var msg = root.TryGetProperty("message", out var m) ? m.GetString() : "?";
            _log.LogError("FlareSolverr session {Session} action failed: {Message}", session, msg);
            throw new SolverException("FlareSolverr action failed: " + msg);
        }
        if (
            root.TryGetProperty("solution", out var sol)
            && sol.TryGetProperty("evalResult", out var er)
        )
            return er.ValueKind == JsonValueKind.String ? er.GetString() : er.GetRawText();
        return null;
    }

    public sealed class Session(FlareSolverrClient client, string id) : IAsyncDisposable
    {
        public Task<SolveResult> GetAsync(
            string url,
            bool disableMedia = false,
            CancellationToken ct = default
        ) => client.GetAsync(url, id, disableMedia: disableMedia, ct: ct);

        public Task<string?> ActionAsync(object[] actions, CancellationToken ct = default) =>
            client.ActionAsync(id, actions, ct);

        public async ValueTask DisposeAsync()
        {
            try
            {
                await client.CommandAsync(new { cmd = "sessions.destroy", session = id });
            }
            catch (Exception e)
            {
                client._log.LogDebug("session {Session} destroy failed: {Error}", id, e.Message);
            }
        }
    }
}

public sealed class SolverException(string message) : Exception(message);
