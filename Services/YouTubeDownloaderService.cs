using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace TyxovTools.Services;

/// <summary>One progress report from the downloader: a percentage and a caption.</summary>
public readonly record struct DownloadProgress(double Percent, string Status);

/// <summary>Outcome of a single download.</summary>
public readonly record struct DownloadResult(bool Ok, string FilePath, string Message);

/// <summary>What a queued link should become: an MP3 track or an MP4 video.</summary>
public enum DownloadKind
{
    Audio,
    Video,
}

/// <summary>
/// Saves a YouTube / YouTube Music track to the device as an MP3.
///
/// The work is done by two command-line tools that are fetched once into
/// %LocalAppData%\TyxovTools\tools and reused from then on: yt-dlp (the
/// extractor) and ffmpeg (the MP3 converter). Tools already installed on the
/// machine's PATH are preferred, so nothing is downloaded when the user
/// already has them.
///
/// The service never touches anything outside the chosen output folder.
/// </summary>
public sealed class YouTubeDownloaderService
{
    private const string YtDlpUrl =
        "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";

    // Single static ffmpeg build, shipped gzipped (~25 MB).
    private const string FfmpegUrl =
        "https://github.com/eugeneware/ffmpeg-static/releases/latest/download/ffmpeg-win32-x64.gz";

    /// <summary>`[download]  42.3% of 3.5MiB at ...`</summary>
    private static readonly Regex PercentPattern =
        new(@"\[download\]\s+(\d+(?:\.\d+)?)%", RegexOptions.Compiled);

    /// <summary>`[ExtractAudio] Destination: C:\Music\Song.mp3`</summary>
    private static readonly Regex DestinationPattern =
        new(@"Destination:\s*(.+)$", RegexOptions.Compiled);

    private static readonly HttpClient Http = CreateHttp();

    private Process? _process;

    public string ToolsDirectory { get; }

    public string YtDlpPath => Path.Combine(ToolsDirectory, "yt-dlp.exe");
    public string FfmpegPath => Path.Combine(ToolsDirectory, "ffmpeg.exe");

    public YouTubeDownloaderService(string? toolsDirectory = null) =>
        ToolsDirectory = toolsDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TyxovTools", "tools");

    /// <summary>True while a download (or a tool fetch) is running.</summary>
    public bool IsBusy => _process is { HasExited: false };

    /// <summary>
    /// Whether the link looks like something yt-dlp can handle. Deliberately
    /// loose: any http(s) URL is allowed, YouTube hosts are what this page is
    /// built around.
    /// </summary>
    public static bool IsSupportedLink(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;

        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    /// <summary>Stops a running download. The partial file is left behind by yt-dlp.</summary>
    public void Cancel()
    {
        try
        {
            if (_process is { HasExited: false })
                _process.Kill(entireProcessTree: true);
        }
        catch
        {
            // The process finished between the check and the kill.
        }
    }

    /// <summary>
    /// Makes sure both tools are available (downloading them on first use) and
    /// hands back the resolved ffmpeg path, or null when only yt-dlp is usable
    /// (the track then lands as its native .m4a/.webm instead of an MP3).
    /// </summary>
    private async Task<(string? YtDlp, string? Ffmpeg, string? Error)> EnsureToolsAsync(
        IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        string? ytDlp = ResolveTool("yt-dlp.exe", YtDlpPath);
        if (ytDlp is null)
        {
            try
            {
                await FetchAsync(YtDlpUrl, YtDlpPath,
                    "Downloading the extractor (one time)",
                    progress, ct);
                ytDlp = YtDlpPath;
            }
            catch (Exception ex)
            {
                return (null, null, "Could not set up the downloader: " + ex.Message);
            }
        }

        string? ffmpeg = ResolveTool("ffmpeg.exe", FfmpegPath);
        if (ffmpeg is null)
        {
            try
            {
                await FetchGzipAsync(FfmpegUrl, FfmpegPath,
                    "Downloading the MP3 converter (one time)",
                    progress, ct);
                ffmpeg = FfmpegPath;
            }
            catch
            {
                // Not fatal: without ffmpeg the track is kept in its native
                // audio container, which still plays in the music island.
                ffmpeg = null;
            }
        }

        return (ytDlp, ffmpeg, null);
    }

    /// <summary>
    /// Downloads one link into <paramref name="outputFolder"/> — an MP3 track
    /// (<see cref="DownloadKind.Audio"/>) or an MP4 video
    /// (<see cref="DownloadKind.Video"/>). Returns the final file path on
    /// success, otherwise a message explaining the failure.
    /// </summary>
    public async Task<DownloadResult> DownloadAsync(
        string url, string outputFolder, DownloadKind kind,
        IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        if (!IsSupportedLink(url))
            return new DownloadResult(false, "", "Paste a full YouTube link first.");

        if (string.IsNullOrWhiteSpace(outputFolder))
            return new DownloadResult(false, "", "Choose a folder to save into.");

        try
        {
            Directory.CreateDirectory(outputFolder);
        }
        catch (Exception ex)
        {
            return new DownloadResult(false, "", "Cannot use that folder: " + ex.Message);
        }

        var (ytDlp, ffmpeg, setupError) = await EnsureToolsAsync(progress, ct);
        if (setupError is not null || ytDlp is null)
            return new DownloadResult(false, "", setupError ?? "The extractor is unavailable.");

        var args = new List<string>
        {
            "--newline",           // one progress line per update, not \r churn
            "--no-colors",
            "--no-warnings",
            "--no-playlist",       // a link to a playlist still saves just the track
            "--no-mtime",
            "-P", outputFolder,
            "-o", "%(title)s.%(ext)s",
        };

        if (kind == DownloadKind.Video)
        {
            if (ffmpeg is not null)
            {
                // Best video+audio stream, muxed into an MP4 by ffmpeg.
                args.AddRange(new[]
                {
                    "-f", "bv*[ext=mp4]+ba[ext=m4a]/b[ext=mp4]/bv*+ba/b",
                    "--merge-output-format", "mp4",
                    "--ffmpeg-location", Path.GetDirectoryName(ffmpeg)!,
                });
            }
            else
            {
                // No muxer on hand: keep the best single MP4 stream as-is.
                args.AddRange(new[] { "-f", "b[ext=mp4]/b" });
            }
        }
        else if (ffmpeg is not null)
        {
            args.AddRange(new[]
            {
                "-x", "--audio-format", "mp3", "--audio-quality", "0",
                "--ffmpeg-location", Path.GetDirectoryName(ffmpeg)!,
            });
        }
        else
        {
            // No converter on hand: keep the best audio-only stream as-is.
            args.AddRange(new[] { "-f", "bestaudio" });
        }

        args.Add(url.Trim());

        progress?.Report(new DownloadProgress(0, "Reading the link"));

        string lastDestination = "";
        string lastError = "";

        int exitCode = await RunAsync(ytDlp, args,
            line =>
            {
                var percent = PercentPattern.Match(line);
                if (percent.Success && double.TryParse(percent.Groups[1].Value,
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double value))
                {
                    progress?.Report(new DownloadProgress(value,
                        kind == DownloadKind.Video || ffmpeg is not null
                            ? "Downloading"
                            : "Saving audio"));
                    return;
                }

                var destination = DestinationPattern.Match(line);
                if (destination.Success)
                {
                    lastDestination = destination.Groups[1].Value.Trim();
                    progress?.Report(new DownloadProgress(100,
                        "Saved " + Path.GetFileName(lastDestination)));
                    return;
                }

                if (line.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase))
                    lastError = line;
            },
            ct);

        if (ct.IsCancellationRequested)
            return new DownloadResult(false, lastDestination, "Download cancelled.");

        if (exitCode != 0)
            return new DownloadResult(false, lastDestination,
                lastError.Length > 0 ? lastError : "The download failed (exit code " + exitCode + ").");

        // yt-dlp reports the post-conversion file last; fall back to the newest
        // file in the folder when it printed nothing.
        if (lastDestination.Length == 0 || !File.Exists(lastDestination))
            lastDestination = NewestFile(outputFolder) ?? "";

        return new DownloadResult(true, lastDestination,
            lastDestination.Length > 0
                ? "Saved " + Path.GetFileName(lastDestination)
                : "Finished");
    }

    // ── Tool bootstrap ──────────────────────────────────────────────────────

    private string? ResolveTool(string fileName, string localPath)
    {
        if (File.Exists(localPath)) return localPath;

        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;

        foreach (var directory in path.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            try
            {
                string candidate = Path.Combine(directory.Trim(), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
                // A malformed PATH entry is simply skipped.
            }
        }

        return null;
    }

    /// <summary>Streams a binary down to <paramref name="destination"/>.</summary>
    private async Task FetchAsync(string url, string destination, string caption,
                                  IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(ToolsDirectory);

        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        long total = response.Content.Headers.ContentLength ?? 0;
        string temp = destination + ".part";

        await using (var source = await response.Content.ReadAsStreamAsync(ct))
        await using (var target = File.Create(temp))
        {
            var buffer = new byte[81920];
            long done = 0;
            int read;

            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;

                if (total > 0)
                    progress?.Report(new DownloadProgress(done * 100.0 / total, caption));
            }
        }

        File.Move(temp, destination, overwrite: true);
    }

    /// <summary>Same as <see cref="FetchAsync"/>, but unpacks a .gz on the way out.</summary>
    private async Task FetchGzipAsync(string url, string destination, string caption,
                                      IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        string temp = destination + ".gz";
        await FetchAsync(url, temp, caption, progress, ct);

        await using (var compressed = File.OpenRead(temp))
        await using (var gunzip = new GZipStream(compressed, CompressionMode.Decompress))
        await using (var target = File.Create(destination + ".part"))
        {
            await gunzip.CopyToAsync(target, ct);
        }

        File.Move(destination + ".part", destination, overwrite: true);
        File.Delete(temp);
    }

    // ── Process plumbing ────────────────────────────────────────────────────

    private async Task<int> RunAsync(string exe, IEnumerable<string> args,
                                     Action<string> onLine, CancellationToken ct)
    {
        var info = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var arg in args)
            info.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = info };
        _process = process;

        process.OutputDataReceived += (_, e) => { if (e.Data is not null) onLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) onLine(e.Data); };

        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            await process.WaitForExitAsync(ct);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            Cancel();
            return -1;
        }
        finally
        {
            _process = null;
        }
    }

    private static string? NewestFile(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder)
                            .OrderByDescending(File.GetLastWriteTimeUtc)
                            .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        // GitHub rejects requests without a user agent.
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TyxovTools/1.0");
        return client;
    }
}
