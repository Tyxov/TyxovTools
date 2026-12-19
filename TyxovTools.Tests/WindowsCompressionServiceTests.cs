using System.Diagnostics;
using TyxovTools.Models;
using TyxovTools.Services;
using Xunit;

namespace TyxovTools.Tests;

/// <summary>
/// Integration tests that drive the real compact.exe on a temporary folder.
/// They verify the actual on-disk result through CompressionAnalysisService
/// (WOF state + allocated size), not through compact's exit code alone.
/// </summary>
public class WindowsCompressionServiceTests : IDisposable
{
    private readonly string _root;
    private readonly WindowsCompressionService _compressor = new();
    private readonly CompressionAnalysisService _analyzer = new();

    public WindowsCompressionServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "tyxov-compress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { ClearJunctions(_root); } catch { }
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static void WriteCompressibleFile(string path, int kilobytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[kilobytes * 1024]); // zeros compress very well
    }

    /// <summary>Removes junctions under a root so recursive delete cannot touch their targets.</summary>
    private static void ClearJunctions(string root)
    {
        foreach (string dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
        {
            try
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                    Directory.Delete(dir);
            }
            catch { /* best effort */ }
        }
    }

    private static bool TryCreateJunction(string linkPath, string targetPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName               = "cmd.exe",
                UseShellExecute        = false,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                CreateNoWindow         = true,
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("mklink");
            psi.ArgumentList.Add("/J");
            psi.ArgumentList.Add(linkPath);
            psi.ArgumentList.Add(targetPath);

            using var proc = Process.Start(psi)!;
            proc.WaitForExit(10_000);
            return proc.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch { return false; }
    }

    // ── Roundtrip ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Compress_ThenDecompress_ChangesWofStateAndShrinksAllocatedSize()
    {
        WriteCompressibleFile(Path.Combine(_root, "a.bin"), 64);
        WriteCompressibleFile(Path.Combine(_root, "sub", "b.bin"), 64);
        WriteCompressibleFile(Path.Combine(_root, "sub", "deep", "c.bin"), 128);

        var before = await _analyzer.AnalyzeAsync(_root, null, CancellationToken.None);
        Assert.Equal(3, before.TotalFiles);
        Assert.Equal(0, before.WofCompressedFiles);

        // ── Compress ──
        var compress = await _compressor.CompressAsync(
            _root, CompressionAlgorithm.Xpress4K, recompress: false,
            before.TotalFiles, null, CancellationToken.None);

        Assert.True(compress.Succeeded, compress.ErrorMessage);
        Assert.Equal(0, compress.ExitCode);
        Assert.False(compress.Canceled);

        var compressed = await _analyzer.AnalyzeAsync(_root, null, CancellationToken.None);
        Assert.True(compressed.WofCompressedFiles > 0, "Expected files to become WOF-compressed.");
        Assert.True(compressed.TotalAllocatedBytes < before.TotalAllocatedBytes,
            $"Expected allocated size to shrink: before={before.TotalAllocatedBytes}, after={compressed.TotalAllocatedBytes}");
        Assert.Equal(3, compressed.TotalFiles); // files stay in place

        // ── Decompress ──
        var decompress = await _compressor.DecompressAsync(
            _root, compressed.TotalFiles, null, CancellationToken.None);

        Assert.True(decompress.Succeeded, decompress.ErrorMessage);

        var restored = await _analyzer.AnalyzeAsync(_root, null, CancellationToken.None);
        Assert.Equal(0, restored.WofCompressedFiles);
        Assert.Equal(3, restored.UncompressedFiles);
        Assert.Equal(before.TotalLogicalBytes, restored.TotalLogicalBytes);
    }

    [Fact]
    public async Task Compress_ReportsProgressLines()
    {
        WriteCompressibleFile(Path.Combine(_root, "a.bin"), 64);
        WriteCompressibleFile(Path.Combine(_root, "b.bin"), 64);

        var reports = 0;
        var progress = new Progress<WindowsCompressionService.CompressionOpProgress>(_ => reports++);

        var result = await _compressor.CompressAsync(
            _root, CompressionAlgorithm.Xpress4K, false, 2, progress, CancellationToken.None);
        await Task.Delay(50);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.True(reports > 0, "Expected streamed progress reports from compact.exe.");
    }

    // ── Safety guards ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Compress_RefusesDriveRoot()
    {
        string driveRoot = Path.GetPathRoot(Environment.SystemDirectory)!; // e.g. "C:\"

        var result = await _compressor.CompressAsync(
            driveRoot, CompressionAlgorithm.Xpress4K, false, 0, null, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("entire drive", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Compress_MissingFolder_Fails()
    {
        var result = await _compressor.CompressAsync(
            Path.Combine(_root, "nope"), CompressionAlgorithm.Lzx, false, 0, null, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("not found", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Compress_PreCancelledToken_ReportsCanceled()
    {
        WriteCompressibleFile(Path.Combine(_root, "a.bin"), 64);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await _compressor.CompressAsync(
            _root, CompressionAlgorithm.Xpress4K, false, 1, null, cts.Token);

        Assert.False(result.Succeeded);
        Assert.True(result.Canceled);
    }

    [Theory]
    [InlineData(@"C:\", true)]
    [InlineData(@"C:\Windows", false)]
    [InlineData(@"C:\Users\me\folder", false)]
    public void IsDriveRoot_DetectsOnlyVolumeRoots(string path, bool expected)
    {
        Assert.Equal(expected, WindowsCompressionService.IsDriveRoot(path));
    }

    [Theory]
    [InlineData(@"C:\Windows", true)]
    [InlineData(@"C:\Windows\System32", true)]
    [InlineData(@"C:\Program Files", true)]
    [InlineData(@"C:\Program Files\SomeApp", true)]
    [InlineData(@"C:\WindowsApps", false)]
    [InlineData(@"C:\Users\me\folder", false)]
    public void IsProtectedPath_BlocksSystemTrees(string path, bool expected)
    {
        Assert.Equal(expected, WindowsCompressionService.IsProtectedPath(path, out _));
    }

    [Fact]
    public async Task Compress_RefusesProtectedSystemFolder()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrWhiteSpace(windows)) return;

        var result = await _compressor.CompressAsync(
            windows, CompressionAlgorithm.Xpress4K, false, 0, null, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("protected system location", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    // ── Already-compressed files surface from the scan ────────────────────────

    [Fact]
    public async Task Analysis_ReportsWofFileNames_AfterCompression()
    {
        WriteCompressibleFile(Path.Combine(_root, "alpha.bin"), 64);
        WriteCompressibleFile(Path.Combine(_root, "sub", "beta.bin"), 64);

        var pre = await _analyzer.AnalyzeAsync(_root, null, CancellationToken.None);
        Assert.Equal(0, pre.WofFiles.Count);
        Assert.False(pre.WofFilesTruncated);

        var compress = await _compressor.CompressAsync(
            _root, CompressionAlgorithm.Xpress4K, false, pre.TotalFiles, null, CancellationToken.None);
        Assert.True(compress.Succeeded, compress.ErrorMessage);

        var post = await _analyzer.AnalyzeAsync(_root, null, CancellationToken.None);
        Assert.NotEmpty(post.WofFiles);
        Assert.Contains(post.WofFiles, f => f.Name == "alpha.bin");
        Assert.False(post.WofFilesTruncated);
        Assert.All(post.WofFiles, f => Assert.False(string.IsNullOrWhiteSpace(f.Algorithm)));
    }

    // ── Reparse-point behaviour of the execution stage ─────────────────────────

    [Fact]
    public async Task Compress_DoesNotCompressFilesBehindAJunction()
    {
        // Real files outside the tree, reached only through a junction inside the tree.
        string outside = Path.Combine(Path.GetTempPath(), "tyxov-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        WriteCompressibleFile(Path.Combine(outside, "outside.bin"), 64);

        string link = Path.Combine(_root, "junction");
        bool created = TryCreateJunction(link, outside);
        if (!created)
        {
            // Junction creation not permitted in this environment — nothing to assert.
            Directory.Delete(outside, recursive: true);
            return;
        }

        try
        {
            WriteCompressibleFile(Path.Combine(_root, "inside.bin"), 64);

            var pre = await _analyzer.AnalyzeAsync(_root, null, CancellationToken.None);
            Assert.True(pre.HasDirectoryLinks, "Analysis should report the junction as a directory link.");

            var result = await _compressor.CompressAsync(
                _root, CompressionAlgorithm.Xpress4K, false, pre.TotalFiles, null, CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorMessage);

            // The files behind the junction must not have been touched.
            var outsideAnalysis = await _analyzer.AnalyzeAsync(outside, null, CancellationToken.None);
            Assert.Equal(0, outsideAnalysis.WofCompressedFiles);

            // The real file inside the tree must have been compressed.
            var insideAnalysis = await _analyzer.AnalyzeAsync(_root, null, CancellationToken.None);
            Assert.True(insideAnalysis.WofCompressedFiles >= 1);
        }
        finally
        {
            try { Directory.Delete(link); } catch { }
            try { Directory.Delete(outside, recursive: true); } catch { }
        }
    }
}
