using System.Text;
using TyxovTools.Models;
using TyxovTools.Services;
using TyxovTools.Services.Interop;
using Xunit;

namespace TyxovTools.Tests;

public class CompressionAnalysisServiceTests : IDisposable
{
    private readonly string _root;
    private readonly CompressionAnalysisService _service = new();

    public CompressionAnalysisServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "tyxov-analysis-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* best effort */ }
    }

    private static void WriteFile(string path, int bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
    }

    [Fact]
    public async Task Analyze_CountsFilesFoldersAndBytes()
    {
        WriteFile(Path.Combine(_root, "a.bin"), 1000);
        WriteFile(Path.Combine(_root, "sub", "b.bin"), 2000);
        WriteFile(Path.Combine(_root, "sub", "deep", "c.bin"), 3000);

        var result = await _service.AnalyzeAsync(_root, null, CancellationToken.None);

        Assert.Equal(3, result.TotalFiles);
        Assert.Equal(3, result.TotalFolders);          // root + sub + deep
        Assert.Equal(6000, result.TotalLogicalBytes);
    }

    [Fact]
    public async Task Analyze_PlainFilesAreUncompressed_AndAllocatedAtLeastLogical()
    {
        WriteFile(Path.Combine(_root, "plain.bin"), 4321);

        var result = await _service.AnalyzeAsync(_root, null, CancellationToken.None);

        Assert.Equal(1, result.UncompressedFiles);
        Assert.Equal(0, result.WofCompressedFiles);
        Assert.Equal(0, result.NtfsCompressedFiles);
        Assert.Equal(0, result.CompressedFiles);
        // Allocated on-disk size is rounded up to a cluster, so never below logical.
        Assert.True(result.TotalAllocatedBytes >= result.TotalLogicalBytes);
    }

    [Fact]
    public async Task Analyze_PopulatesRootPath()
    {
        var result = await _service.AnalyzeAsync(_root, null, CancellationToken.None);
        Assert.Equal(Path.GetFullPath(_root), result.RootPath);
    }

    [Fact]
    public async Task Analyze_ReportsProgress()
    {
        for (int i = 0; i < 5; i++) WriteFile(Path.Combine(_root, $"f{i}.bin"), 100);

        var reports = 0;
        var progress = new Progress<CompressionAnalysisService.AnalysisProgress>(_ => reports++);

        await _service.AnalyzeAsync(_root, progress, CancellationToken.None);
        await Task.Delay(50); // Progress<T> posts to the sync context asynchronously

        Assert.True(reports >= 1);
    }

    [Fact]
    public async Task Analyze_MissingRoot_ReturnsEmpty()
    {
        var missing = Path.Combine(_root, "does-not-exist");
        var result = await _service.AnalyzeAsync(missing, null, CancellationToken.None);

        Assert.Equal(0, result.TotalFiles);
        Assert.Equal(0, result.TotalLogicalBytes);
        Assert.False(result.HasDirectoryLinks);
    }

    [Fact]
    public async Task Analyze_HonoursPreCancelledToken()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _service.AnalyzeAsync(_root, null, cts.Token));
    }

    [Fact]
    public void Empty_HasZeroedTotalsAndNoAlgorithmBreakdown()
    {
        var empty = FolderAnalysis.Empty(@"C:\nope");
        Assert.Equal(0, empty.TotalFiles);
        Assert.Empty(empty.WofAlgorithmBreakdown);
        Assert.Equal(0, empty.CompressedFiles);
    }
}

public class WofInteropTests : IDisposable
{
    private readonly string _file;

    public WofInteropTests()
    {
        _file = Path.Combine(Path.GetTempPath(), "tyxov-wof-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(_file, Encoding.ASCII.GetBytes("hello tyxov"));
    }

    public void Dispose()
    {
        try { File.Delete(_file); } catch { /* best effort */ }
    }

    [Fact]
    public void PlainFile_IsNotWofCompressed()
    {
        Assert.False(WofInterop.TryGetWofAlgorithm(_file, out _));
    }

    [Fact]
    public void GetCompressedFileSize_ReturnsAtLeastLogicalSize()
    {
        long logical = new FileInfo(_file).Length;
        long allocated = WofInterop.GetCompressedFileSize(_file);

        Assert.True(allocated > 0);
        Assert.True(allocated >= logical);
    }

    [Fact]
    public void GetCompressedFileSize_MissingFile_ReturnsMinusOne()
    {
        string missing = _file + ".missing";
        Assert.Equal(-1, WofInterop.GetCompressedFileSize(missing));
    }
}
