using System.Diagnostics;
using System.Globalization;
using SteamRip.Core.Install;

namespace SteamRip.Core.Catalog;

/// <summary>
/// Windows Schannel TLS is challenged by Cloudflare on steamrip.com while <c>curl.exe</c> (and Linux
/// HttpClient) get JSON. Catalog GETs fall back here after a 403 with <c>cf-mitigated</c>.
/// </summary>
public static class CatalogCurl
{
    public static bool IsChallenge(int status, string? cfMitigated) =>
        status == 403 && !string.IsNullOrEmpty(cfMitigated);

    public static string? Find()
    {
        // guest-exec / some Windows services have a stripped PATH; curl.exe always lives in System32.
        if (OperatingSystem.IsWindows())
        {
            var boxed = Path.Combine(Environment.SystemDirectory, "curl.exe");
            if (File.Exists(boxed))
                return boxed;
        }
        return ArchiveTool.Find("curl");
    }

    public static (int Status, TimeSpan? RetryAfter) ParseHeaders(string dump)
    {
        var status = 0;
        TimeSpan? retry = null;
        foreach (var raw in dump.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
            {
                var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && int.TryParse(parts[1], out var code))
                    status = code;
            }
            else if (line.StartsWith("Retry-After:", StringComparison.OrdinalIgnoreCase))
            {
                var v = line["Retry-After:".Length..].Trim();
                if (
                    int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sec)
                )
                    retry = TimeSpan.FromSeconds(sec);
            }
        }
        return (status, retry);
    }

    public static async Task<(int Status, string Body, TimeSpan? RetryAfter)> GetAsync(
        string url,
        string userAgent,
        CancellationToken ct
    )
    {
        var curl =
            Find()
            ?? throw new HttpRequestException(
                "curl is not available to retry the Cloudflare challenge"
            );
        var bodyPath = Path.Combine(Path.GetTempPath(), "sr-curl-" + Guid.NewGuid().ToString("N"));
        var hdrPath = bodyPath + ".hdr";
        try
        {
            var psi = new ProcessStartInfo(curl)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-sS");
            psi.ArgumentList.Add("--max-time");
            psi.ArgumentList.Add("60");
            psi.ArgumentList.Add("-A");
            psi.ArgumentList.Add(userAgent);
            psi.ArgumentList.Add("-D");
            psi.ArgumentList.Add(hdrPath);
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(bodyPath);
            psi.ArgumentList.Add("-w");
            psi.ArgumentList.Add("%{http_code}");
            psi.ArgumentList.Add(url);

            using var proc = new Process { StartInfo = psi };
            proc.Start();
            var stdout = proc.StandardOutput.ReadToEndAsync(ct);
            var stderr = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            var err = (await stderr).Trim();
            if (proc.ExitCode != 0)
                throw new HttpRequestException(
                    $"curl exited {proc.ExitCode} for {url}: {(err.Length > 0 ? err : "no stderr")}"
                );
            var body = File.Exists(bodyPath) ? await File.ReadAllTextAsync(bodyPath, ct) : "";
            var headers = File.Exists(hdrPath) ? await File.ReadAllTextAsync(hdrPath, ct) : "";
            var (parsed, retry) = ParseHeaders(headers);
            var status = int.TryParse((await stdout).Trim(), out var w) ? w : parsed;
            return (status, body, retry);
        }
        finally
        {
            try
            {
                File.Delete(bodyPath);
                File.Delete(hdrPath);
            }
            catch
            {
                // temp cleanup is best effort
            }
        }
    }
}
