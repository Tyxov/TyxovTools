using System.Diagnostics;
using System.IO;
using TyxovTools.Services;
using Xunit;

namespace TyxovTools.Tests;

/// <summary>
/// Locked-file removal tests. They run against files in a temporary folder that
/// this test owns, and the only process they ever ask Windows to close is one
/// they started themselves.
/// </summary>
public class LockedFileServiceTests : IDisposable
{
    private readonly string _root;
    private Process? _holder;

    public LockedFileServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "tyxov-lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (_holder is { HasExited: false }) _holder.Kill(entireProcessTree: true);
            _holder?.Dispose();
        }
        catch { /* the holder is gone already */ }

        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Write(string name)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllText(path, "tyxov");
        return path;
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Detection
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void WhoHolds_FindsTheProcessHoldingTheFile()
    {
        string path = Write("open.bin");

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var holders = LockedFileService.WhoHolds(new[] { path });

            Assert.Contains(holders, h => h.ProcessId == Environment.ProcessId);
        }
    }

    [Fact]
    public void WhoHolds_OnAnUnheldFile_ReportsNothing()
    {
        string path = Write("free.bin");

        Assert.Empty(LockedFileService.WhoHolds(new[] { path }));
    }

    // ═════════════════════════════════════════════════════════════════════════
    // The never-close guard
    // ═════════════════════════════════════════════════════════════════════════

    [Theory]
    [InlineData("svchost")]
    [InlineData("lsass")]
    [InlineData("winlogon")]
    [InlineData("System")]
    [InlineData("MsMpEng")]
    public void CanClose_RefusesProcessesTheMachineCannotLose(string name)
        => Assert.False(LockedFileService.CanClose(4242, name));

    [Fact]
    public void CanClose_RefusesThisProcess()
        => Assert.False(LockedFileService.CanClose(Environment.ProcessId, "notepad"));

    [Fact]
    public void CanClose_RefusesAnUnknownOwner()
        => Assert.False(LockedFileService.CanClose(4242, string.Empty));

    [Fact]
    public void CanClose_AllowsAnOrdinaryProcess()
        => Assert.True(LockedFileService.CanClose(4242, "notepad"));

    // ═════════════════════════════════════════════════════════════════════════
    // Deletion
    // ═════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Delete_RemovesAPlainFile()
    {
        string path = Write("plain.bin");

        var result = LockedFileService.Delete(path);

        Assert.Equal(DeleteStatus.Deleted, result.Status);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Delete_RemovesAReadOnlyFile()
    {
        string path = Write("readonly.bin");
        File.SetAttributes(path, FileAttributes.ReadOnly);

        var result = LockedFileService.Delete(path);

        Assert.Equal(DeleteStatus.Deleted, result.Status);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Delete_OnAnAlreadyGoneFile_SucceedsQuietly()
    {
        var result = LockedFileService.Delete(Path.Combine(_root, "never-existed.bin"));

        Assert.Equal(DeleteStatus.Deleted, result.Status);
        Assert.Empty(result.ClosedProcesses);
    }

    [Fact]
    public void TryPlainDelete_ClearsTheReadOnlyBitAndDeletes()
    {
        string path = Write("locked-by-attribute.bin");
        File.SetAttributes(path, FileAttributes.ReadOnly | FileAttributes.Hidden);

        Assert.True(LockedFileService.TryPlainDelete(path));
        Assert.False(File.Exists(path));
    }

    // ═════════════════════════════════════════════════════════════════════════
    // The full escalation, against a real second process
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// The scenario the feature exists for: a file in a temp folder that a
    /// background process still has open. The holder here is a child PowerShell
    /// that the test starts itself, opens the file with no sharing, and sits on.
    /// Removal has to notice it, close it, and delete the file.
    /// </summary>
    [Fact]
    public void Delete_ReleasesAFileHeldByAnotherProcess()
    {
        string path = Write("held.bin");
        _holder = StartHolder(path);

        Assert.True(WaitUntilHeld(path), "the Restart Manager never reported the holder");

        var result = LockedFileService.Delete(path);

        Assert.Equal(DeleteStatus.ReleasedThenDeleted, result.Status);
        Assert.False(File.Exists(path));
        Assert.Contains("powershell", result.ClosedProcesses, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The guard, end to end: a file this process holds itself must never be
    /// forced. It comes back as "still pending" rather than deleted, which is the
    /// only safe answer for an owner that cannot be closed.
    /// </summary>
    [Fact]
    public void Delete_DoesNotTouchAFileHeldByItself()
    {
        string path = Write("mine.bin");

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var result = LockedFileService.Delete(path);

            Assert.NotEqual(DeleteStatus.Deleted, result.Status);
            Assert.NotEqual(DeleteStatus.ReleasedThenDeleted, result.Status);
            Assert.Empty(result.ClosedProcesses);
            Assert.True(File.Exists(path));
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Helpers
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Starts a PowerShell that opens <paramref name="path"/> with no sharing and
    /// then sleeps. The path travels in an environment variable so a temp folder
    /// with spaces or quotes in it needs no escaping.
    /// </summary>
    private static Process StartHolder(string path)
    {
        var start = new ProcessStartInfo("powershell.exe")
        {
            CreateNoWindow  = true,
            UseShellExecute = false,
            ArgumentList =
            {
                "-NoProfile",
                "-NonInteractive",
                "-Command",
                "$f=[System.IO.File]::Open($env:TYXOV_HOLD_PATH,'Open','Read','None'); Start-Sleep -Seconds 120",
            },
        };

        start.Environment["TYXOV_HOLD_PATH"] = path;

        return Process.Start(start) ?? throw new InvalidOperationException("could not start the holder");
    }

    /// <summary>
    /// Waits for the Restart Manager to see the holder. It is asked rather than
    /// the process being polled, because the Restart Manager is what the removal
    /// itself consults.
    /// </summary>
    private static bool WaitUntilHeld(string path)
    {
        var deadline = Stopwatch.StartNew();

        while (deadline.Elapsed < TimeSpan.FromSeconds(20))
        {
            var holders = LockedFileService.WhoHolds(new[] { path });
            if (holders.Any(h => h.ProcessId != Environment.ProcessId)) return true;
            Thread.Sleep(200);
        }

        return false;
    }
}
