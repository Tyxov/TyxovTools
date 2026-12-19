using TyxovTools.Models;
using TyxovTools.Services;
using Xunit;

namespace TyxovTools.Tests;

/// <summary>
/// System Cleaner tests. They only ever operate on temporary folders via the
/// internal scan/clean core, so no real cache, Recycle Bin or system location is
/// touched.
/// </summary>
public class SystemCleanerServiceTests : IDisposable
{
    private readonly string _root;
    private readonly CleanCategory _category = new("test", "Test", "Test category", RequiresAdmin: false);

    public SystemCleanerServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "tyxov-clean-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Write(string relative, int bytes)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    [Fact]
    public void ScanRoots_CountsFilesAndBytes_Recursively()
    {
        Write("a.bin", 100);
        Write("sub/b.bin", 250);
        Write("sub/deep/c.bin", 50);

        var result = SystemCleanerService.ScanRoots(_category, new[] { _root });

        Assert.True(result.Available);
        Assert.Equal(3, result.FileCount);
        Assert.Equal(400, result.Bytes);
        Assert.Equal(0, result.Skipped);
    }

    [Fact]
    public void ScanRoots_MissingRoot_IsNotAvailable()
    {
        var result = SystemCleanerService.ScanRoots(_category, new[] { Path.Combine(_root, "nope") });

        Assert.False(result.Available);
        Assert.Equal(0, result.FileCount);
    }

    [Fact]
    public void CleanRoots_DeletesFiles_ButKeepsRootFolder()
    {
        Write("a.bin", 100);
        Write("sub/b.bin", 250);

        var outcome = SystemCleanerService.CleanRoots(_category, new[] { _root });

        Assert.True(outcome.Succeeded);
        Assert.Equal(2, outcome.FilesDeleted);
        Assert.Equal(350, outcome.BytesFreed);
        Assert.Equal(0, outcome.Skipped);
        Assert.True(Directory.Exists(_root));                                          // root itself is never removed
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void CleanRoots_HonorsFilter()
    {
        Write("keep.txt", 10);
        Write("drop.log", 20);

        var outcome = SystemCleanerService.CleanRoots(_category, new[] { _root },
            f => f.EndsWith(".log", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(1, outcome.FilesDeleted);
        Assert.True(File.Exists(Path.Combine(_root, "keep.txt")));
        Assert.False(File.Exists(Path.Combine(_root, "drop.log")));
    }

    [Fact]
    public void EnumerateFilesSafe_MissingRoot_YieldsNothing()
    {
        Assert.Empty(SystemCleanerService.EnumerateFilesSafe(Path.Combine(_root, "nope"), null));
    }

    [Fact]
    public void CanClean_AdminCategory_RequiresElevation()
    {
        var admin  = new CleanCategory("x", "X", "x", RequiresAdmin: true);
        var normal = new CleanCategory("y", "Y", "y", RequiresAdmin: false);

        Assert.True(SystemCleanerService.CanClean(normal));
        Assert.Equal(SystemCleanerService.IsElevated, SystemCleanerService.CanClean(admin));
    }

    [Fact]
    public void Clean_AdminCategory_WhenNotElevated_IsRefused()
    {
        if (SystemCleanerService.IsElevated) return;   // refusal only applies to a standard user

        var svc     = new SystemCleanerService(Path.Combine(_root, "data"));
        var admin   = new CleanCategory("x", "X", "x", RequiresAdmin: true);

        var outcome = svc.Clean(admin);

        Assert.False(outcome.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Error));
    }

    [Fact]
    public void Clean_WritesLogEntry()
    {
        var dataDir = Path.Combine(_root, "data");
        var svc     = new SystemCleanerService(dataDir);

        // A custom id resolves to no roots, so nothing real is touched - but the
        // clean still runs end to end and must be logged.
        var outcome = svc.Clean(_category);

        Assert.True(outcome.Succeeded);
        Assert.True(File.Exists(svc.LogFilePath));
        Assert.Contains("CLEANED", File.ReadAllText(svc.LogFilePath));
    }

    [Fact]
    public void Categories_AreWellFormed()
    {
        Assert.Equal(7, SystemCleanerService.Categories.Count);
        Assert.All(SystemCleanerService.Categories, c =>
        {
            Assert.False(string.IsNullOrWhiteSpace(c.Id));
            Assert.False(string.IsNullOrWhiteSpace(c.Name));
            Assert.False(string.IsNullOrWhiteSpace(c.Description));
        });
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(512, "512 B")]
    [InlineData(2048, "2 KB")]
    [InlineData(1536, "1.5 KB")]
    public void FormatBytes_Formats(long bytes, string expected)
        => Assert.Equal(expected, SystemCleanerService.FormatBytes(bytes));
}
