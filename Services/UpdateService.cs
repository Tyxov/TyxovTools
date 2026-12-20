using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;

namespace TyxovTools.Services;

/// <summary>
/// Asks GitHub whether a newer build than this one has been published, and can
/// fetch its installer.
///
/// The check is deliberately quiet: a missing network, an unreachable GitHub or
/// a repo with no releases yet all come back as "nothing to report" rather than
/// an error. About the only thing the rest of the app should ever learn from
/// this service is either "there is a newer release" or "carry on".
/// </summary>
public sealed class UpdateService
{
    /// <summary>
    /// The owner/repo that publishes the releases. Change this one line if the
    /// project ever moves, and the app follows.
    /// </summary>
    public const string Repo = "Tyxov/TyxovTools";

    /// <summary>
    /// The releases page, and also the version probe: GitHub answers it with a
    /// redirect to the newest tag, which is what this service reads.
    ///
    /// It is read for the redirect rather than asked for JSON because the JSON
    /// endpoint (api.github.com) only serves 60 requests an hour per IP address.
    /// One machine is fine, but a shared address — a dorm, an office, a campus —
    /// spends that budget on everyone behind it, and a check that comes back
    /// empty is indistinguishable from "you are up to date". Reading the
    /// redirect costs no quota, so the notice keeps arriving.
    /// </summary>
    public const string LatestPage = "https://github.com/" + Repo + "/releases/latest";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        // GitHub answers a request with no User-Agent with 403, so name ourselves.
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TyxovTools-Updater");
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
        string DownloadUrl);

    /// <summary>
    /// Returns the newest release when it is newer than this build, or null when
    /// this copy is current, the repo has no releases, or nothing answered.
    /// </summary>
    public async Task<Release?> CheckAsync(CancellationToken token = default)
    {
        try
        {
            using var response = await Http.GetAsync(LatestPage, HttpCompletionOption.ResponseHeadersRead, token);

            // "latest" is a 302 whose Location is the tag page. A repo with no
            // published release gets a 404 and therefore no Location, which is
            // exactly the "nothing to report" answer wanted here.
            string? location = response.Headers.Location?.ToString();
            if (string.IsNullOrEmpty(location)) return null;

            // https://github.com/Tyxov/TyxovTools/releases/tag/v1.0.1
            string[] segments = location.TrimEnd('/').Split('/');
            string tag = segments[^1];
            string number = tag.TrimStart('v', 'V');

            // Tags are usually "v1.0.1"; the version itself is what compares.
            if (!Version.TryParse(number, out var published)) return null;
            if (published.CompareTo(CurrentVersion) <= 0) return null;

            // The packager names the wizard after the version inside it, so the
            // asset URL follows from the tag with no second request to list it.
            string assetName = $"TyxovTools-Setup-{number}.exe";
            string downloadUrl = $"https://github.com/{Repo}/releases/download/{tag}/{assetName}";

            return new Release(published, tag, assetName, downloadUrl);
        }
        catch
        {
            // Offline, GitHub unreachable, no releases published yet. None of it
            // is worth a dialog, so the caller simply hears nothing.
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
