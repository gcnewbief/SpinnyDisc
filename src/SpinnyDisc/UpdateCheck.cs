using System;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SpinnyDisc;

/// <summary>
/// One-shot "is there a newer release?" check against our GitHub repo.
/// A nicety, never vital — any failure returns null and stays silent.
/// See app-conventions/update-check.md.
/// </summary>
public static class UpdateCheck
{
    public sealed record Result(bool HasUpdate, string Version, string Url);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>Null on any failure (offline, rate-limited, TLS, …).</summary>
    public static async Task<Result?> CheckAsync(string repo, string currentVersion, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{repo}/releases/latest");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            req.Headers.UserAgent.ParseAdd($"SpinnyDisc/{currentVersion}");

            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var root = doc.RootElement;
            string tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            string ver = tag.TrimStart('v', 'V');
            if (ver.Length == 0) return null;

            string url = root.TryGetProperty("html_url", out var u) && u.GetString() is { } h
                ? h : $"https://github.com/{repo}/releases";
            return new Result(VerTuple(ver).CompareTo(VerTuple(currentVersion)) > 0, ver, url);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>"v1.2.0" → (1,2,0) — digits only, padded to 3.</summary>
    public static (int, int, int) VerTuple(string s)
    {
        var m = Regex.Matches(s, @"\d+");
        int V(int i) => i < m.Count && int.TryParse(m[i].Value, out var v) ? v : 0;
        return (V(0), V(1), V(2));
    }
}
