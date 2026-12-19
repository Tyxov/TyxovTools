using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace TyxovTools.Services;

/// <summary>
/// Asks GitHub whether a newer build than this one has been published, and can
/// fetch its installer.
///
/// The check is deliberately quiet: a missing network, a rate limit or a repo
/// with no releases yet all come back as "nothing to report" rather than an
/// error. About the only thing the rest of the app should ever learn from this
/// service is either "there is a newer release" or "carry on".
/// </summary>
public sealed class UpdateService
{
    /// <summary>
    /// The owner/repo that publishes the releases. Change this one line if the
    /// project ever moves, and the app follows.
    /// </summary>
    public const string Repo = "Tyxov/TyxovTools";

    private const string LatestApi  = "https://api.github.com/repos/" + Repo + "/releases/latest";

    /// <summary>The page a person can open by hand when the in-app update stalls.</summary>
    public const string LatestPage = "https://github.com/" + Repo + "/releases/latest";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        // GitHub answers a request with no User-Agent with 403, so name ourselves.
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TyxovTools-Updater");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    /// <summary>The version this running copy reports, from the assembly.</summary>
    public static Version CurrentVersion =>
        Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0);

    /// <summary>A published release, newer than this build.</summary>
    public sealed record Release(
        Version Version,
        string Tag,
        string AssetName,
        string DownloadUrl,
        long SizeBytes);

    /// <summary>
    /// Returns the newest release when it is newer than this build, or null when
    /// this copy is current, the repo has no releases, or the network is out.
    /// </summary>
    public async Task<Release?> CheckAsync(CancellationToken token = default)
    {
        try
        {
            await using var stream = await Http.GetStreamAsync(LatestApi, token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            var root = document.RootElement;

            string tag = root.TryGetProperty("tag_name", out var tagNode)
                ? tagNode.GetString() ?? ""
                : "";

            // Tags are usually "v1.0.1"; the version itself is what compares.
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var published))
                return null;

            if (published.CompareTo(CurrentVersion) <= 0)
                return null;

            // Prefer the setup wizard, but take any attached .exe rather than
            // reporting nothing.
            string? url = null;
            string assetName = "";
            long size = 0;

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nameNode)
                        ? nameNode.GetString() ?? ""
                        : "";

                    if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;

                    url       = asset.TryGetProperty("browser_download_url", out var urlNode) ? urlNode.GetString() : null;
                    assetName = name;
                    size      = asset.TryGetProperty("size", out var sizeNode) ? sizeNode.GetInt64() : 0;

                    if (name.Contains("Setup", StringComparison.OrdinalIgnoreCase)) break;
                }
            }

            if (string.IsNullOrEmpty(url)) return null;

            return new Release(published, tag, assetName, url, size);
        }
        catch
        {
            // Offline, rate-limited, no releases published yet. None of it is
            // worth a dialog, so the caller simply hears nothing.
            return null;
        }
    }

    /// <summary>Pulls the installer into the temp folder and returns its path.</summary>
    public async Task<string> DownloadAsync(Release release, CancellationToken token = default)
    {
        string path = Path.Combine(Path.GetTempPath(), release.AssetName);

        await using (var file = File.Create(path))
        await using (var source = await Http.GetStreamAsync(release.DownloadUrl, token))
        {
            await source.CopyToAsync(file, token);
        }

        return path;
    }

    /// <summary>
    /// Runs the downloaded wizard with no pages. It is the same per-user
    /// installer the one-line script uses, so it replaces the copy in place and
    /// asks for no elevation.
    /// </summary>
    public static void RunInstaller(string path) =>
        Process.Start(new ProcessStartInfo(path)
        {
            Arguments = "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS",
            UseShellExecute = true,
        });
}
