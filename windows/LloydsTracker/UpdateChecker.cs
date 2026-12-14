using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace LloydsTracker;

/// <summary>A new version published on GitHub.</summary>
/// <param name="Version">Version without the "v" (tag <c>v1.7.0</c> → "1.7.0").</param>
/// <param name="Url">Release page with the .zip / .exe / .tar.gz to download.</param>
/// <param name="Asset">This system's file in the release — the app updates itself from it
/// (<see cref="Updater"/>). null = the release doesn't have it, only the manual download
/// from the page is left.</param>
public sealed record AvailableUpdate(string Version, string Url, UpdateAsset? Asset = null);

/// <summary>A file in a GitHub release: where it's downloaded from and what proves it
/// arrived whole.</summary>
/// <param name="Sha256">Lowercase hex (GitHub <c>digest</c> "sha256:…"); null if the API
/// doesn't return it.</param>
public sealed record UpdateAsset(string Url, long Size, string? Sha256);

/// <summary>New-version check through the GitHub API (latest release) — mirrors the macOS
/// UpdateChecker. With "Ažuriraj" the <see cref="Updater"/> downloads this system's file and
/// replaces the app.</summary>
internal static class UpdateChecker
{
    /// <summary>The Windows file's name in the release (see .github/workflows/release.yml).</summary>
    public const string AssetName = "LloydsTracker.exe";

    public const string LatestReleaseApi = "https://api.github.com/repos/hrastnik/lloyds-tracker/releases/latest";
    /// <summary>If the response has no <c>html_url</c>, link to the latest release.</summary>
    public const string LatestReleasePage = "https://github.com/hrastnik/lloyds-tracker/releases/latest";

    /// <summary>One client for the app's lifetime (a new HttpClient per request leaks sockets).</summary>
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>This app's version, from the assembly (the csproj <c>&lt;Version&gt;</c>, which
    /// the release CI overrides with <c>-p:Version=X.Y.Z</c>) as Major.Minor.Build. Not
    /// ProductVersion / InformationalVersion — .NET 8 appends "+commit" to those. null if
    /// it can't be read (then there's no check either).</summary>
    public static string? CurrentVersion
    {
        get
        {
            try
            {
                var v = Assembly.GetEntryAssembly()?.GetName().Version;
                if (v == null) return null;
                return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>The latest published release — version without the "v" (tag <c>v1.7.0</c> →
    /// "1.7.0"). Throws on no network, a timeout, a non-200 answer or unexpected JSON.</summary>
    public static async Task<AvailableUpdate> FetchLatestAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        // GitHub rejects API requests without a User-Agent.
        request.Headers.UserAgent.ParseAdd("LloydsTracker");

        using var response = await Http.SendAsync(request).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"GitHub API: HTTP {(int)response.StatusCode}");

        string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("tag_name", out var tagElement)
            || tagElement.ValueKind != JsonValueKind.String)
            throw new JsonException("GitHub API: missing tag_name");
        string tag = tagElement.GetString() ?? "";
        string version = tag.StartsWith('v') ? tag[1..] : tag;

        string url = LatestReleasePage;
        if (root.TryGetProperty("html_url", out var urlElement)
            && urlElement.ValueKind == JsonValueKind.String
            && urlElement.GetString() is { Length: > 0 } htmlUrl)
            url = htmlUrl;

        UpdateAsset? asset = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in assets.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object
                    || !a.TryGetProperty("name", out var name) || name.GetString() != AssetName
                    || !a.TryGetProperty("browser_download_url", out var download) || download.GetString() is not { Length: > 0 } downloadUrl
                    || !a.TryGetProperty("size", out var size) || !size.TryGetInt64(out long bytes))
                    continue;
                string? digest = a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                asset = new UpdateAsset(downloadUrl, bytes, Sha256FromDigest(digest));
                break;
            }
        }

        return new AvailableUpdate(version, url, asset);
    }

    /// <summary>"sha256:ab12…" → "ab12…"; another algorithm (or nothing) → null.</summary>
    public static string? Sha256FromDigest(string? digest)
        => digest != null && digest.StartsWith("sha256:", StringComparison.Ordinal)
            ? digest["sha256:".Length..].ToLowerInvariant()
            : null;

    /// <summary>Compares number by number ("1.10.0" is newer than "1.9.2"); a missing part is 0.</summary>
    public static bool IsNewer(string a, string than)
    {
        var pa = Parts(a);
        var pb = Parts(than);
        for (int i = 0; i < Math.Max(pa.Count, pb.Count); i++)
        {
            int x = i < pa.Count ? pa[i] : 0;
            int y = i < pb.Count ? pb[i] : 0;
            if (x != y) return x > y;
        }
        return false;
    }

    /// <summary>Each part counts only its leading digits ("1.7.0-beta" → 1, 7, 0).</summary>
    private static List<int> Parts(string version)
        => version.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(part =>
            {
                string digits = new(part.TakeWhile(char.IsAsciiDigit).ToArray());
                return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 0;
            })
            .ToList();
}
