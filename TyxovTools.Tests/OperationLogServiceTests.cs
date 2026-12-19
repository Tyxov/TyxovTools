using System;
using System.IO;
using TyxovTools.Models;
using TyxovTools.Services;
using Xunit;

namespace TyxovTools.Tests;

/// <summary>
/// Safety Center tests. OperationLogService is strictly read-only, so every test
/// operates on a self-contained temporary data directory and never touches the
/// real %LocalAppData%\TyxovTools logs.
/// </summary>
public class OperationLogServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tyxov-logs-" + Guid.NewGuid().ToString("N"));

    public OperationLogServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string DataDir => Path.Combine(_root, "data");

    // ── TryParse: common [ts] [ACTION] rest ──────────────────────────────────

    [Fact]
    public void TryParse_CleanerLine_SplitsSummaryAndDetail()
    {
        bool ok = OperationLogService.TryParse(
            "[2026-01-02 03:04:05] [CLEANED] user-temp | removed 12 files, 3.4 MB",
            LogModule.Cleaner, out var entry);

        Assert.True(ok);
        Assert.Equal(LogModule.Cleaner, entry.Module);
        Assert.Equal("CLEANED", entry.Action);
        Assert.Equal("user-temp", entry.Summary);
        Assert.Equal("removed 12 files, 3.4 MB", entry.Detail);
        Assert.Equal(LogSeverity.Success, entry.Severity);
    }

    [Fact]
    public void TryParse_LineWithoutDetail_LeavesDetailEmpty()
    {
        bool ok = OperationLogService.TryParse(
            "[2026-01-02 03:04:05] [SCANNED] user-temp",
            LogModule.Cleaner, out var entry);

        Assert.True(ok);
        Assert.Equal("user-temp", entry.Summary);
        Assert.Equal(string.Empty, entry.Detail);
        Assert.False(entry.HasDetail);
    }

    [Fact]
    public void TryParse_RemovalLine_KeepsNameAndPublisherAsSummary()
    {
        bool ok = OperationLogService.TryParse(
            "[2026-02-03 10:00:00] [SUCCEEDED] NotePad++ v8.6 (Notepad++ Team) | exit code 0",
            LogModule.Software, out var entry);

        Assert.True(ok);
        Assert.Equal(LogModule.Software, entry.Module);
        Assert.Equal("SUCCEEDED", entry.Action);
        Assert.Equal("NotePad++ v8.6 (Notepad++ Team)", entry.Summary);
        Assert.Equal("exit code 0", entry.Detail);
    }

    [Fact]
    public void TryParse_EmptyOrMalformed_ReturnsFalse()
    {
        Assert.False(OperationLogService.TryParse("", LogModule.Cleaner, out _));
        Assert.False(OperationLogService.TryParse("   ", LogModule.Cleaner, out _));
        Assert.False(OperationLogService.TryParse("just some text", LogModule.Cleaner, out _));
    }

    // ── TryParse: compression [ts] [VERB] | folder | name | before | after ──

    [Fact]
    public void TryParse_CompressionLine_ParsesPipesAndSizes()
    {
        bool ok = OperationLogService.TryParse(
            "[2026-03-04 08:00:00] [COMPRESSED] | C:\\Users\\me\\Videos | clip.mp4 | 10485760 | 4194304",
            LogModule.Compressor, out var entry);

        Assert.True(ok);
        Assert.Equal(LogModule.Compressor, entry.Module);
        Assert.Equal("COMPRESSED", entry.Action);
        Assert.Equal("clip.mp4", entry.Summary);
        Assert.Contains("C:\\Users\\me\\Videos", entry.Detail);
        Assert.Contains("10485760 → 4194304 bytes", entry.Detail);
        Assert.Equal(LogSeverity.Success, entry.Severity);
    }

    // ── ParseTimestamp ───────────────────────────────────────────────────────

    [Fact]
    public void ParseTimestamp_Valid_ReturnsValue()
    {
        var ts = OperationLogService.ParseTimestamp("2026-05-06 07:08:09");
        Assert.Equal(2026, ts.Year);
        Assert.Equal(5, ts.Month);
        Assert.Equal(6, ts.Day);
    }

    [Fact]
    public void ParseTimestamp_Invalid_ReturnsMinValue()
    {
        Assert.Equal(DateTimeOffset.MinValue, OperationLogService.ParseTimestamp("not a date"));
    }

    // ── SeverityFor ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("FAILED",    LogSeverity.Error)]
    [InlineData("ERROR",     LogSeverity.Error)]
    [InlineData("REFUSED",   LogSeverity.Warning)]
    [InlineData("CANCELLED", LogSeverity.Warning)]
    [InlineData("SUCCEEDED", LogSeverity.Success)]
    [InlineData("CLEANED",   LogSeverity.Success)]
    [InlineData("ENABLED",   LogSeverity.Success)]
    [InlineData("DISABLED",  LogSeverity.Success)]
    [InlineData("COMPRESSED",LogSeverity.Success)]
    [InlineData("SCANNED",   LogSeverity.Info)]
    public void SeverityFor_MapsActions(string action, LogSeverity expected)
        => Assert.Equal(expected, OperationLogService.SeverityFor(action));

    // ── ReadAll ──────────────────────────────────────────────────────────────

    [Fact]
    public void ReadAll_MissingFiles_ReturnsEmpty()
    {
        var svc = new OperationLogService(DataDir);
        Assert.Empty(svc.ReadAll());
    }

    [Fact]
    public void ReadAll_MergesAllSources_NewestFirst()
    {
        Directory.CreateDirectory(DataDir);
        File.WriteAllLines(Path.Combine(DataDir, "cleaner.log"), new[]
        {
            "[2026-01-01 10:00:00] [CLEANED] user-temp | old",
        });
        File.WriteAllLines(Path.Combine(DataDir, "startup.log"), new[]
        {
            "[2026-01-03 10:00:00] [DISABLED] Discord | HKCU\\Run | | disabled",
        });
        File.WriteAllLines(Path.Combine(DataDir, "removal.log"), new[]
        {
            "[2026-01-02 10:00:00] [SUCCEEDED] Foo v1.0 | exit code 0",
        });

        var entries = new OperationLogService(DataDir).ReadAll();

        Assert.Equal(3, entries.Count);
        // Newest first across sources.
        Assert.Equal(LogModule.Optimizer,  entries[0].Module);
        Assert.Equal(LogModule.Software,   entries[1].Module);
        Assert.Equal(LogModule.Cleaner,    entries[2].Module);
        // Chronologically descending.
        for (int i = 1; i < entries.Count; i++)
            Assert.True(entries[i - 1].Timestamp >= entries[i].Timestamp);
    }

    [Fact]
    public void ReadAll_MaxPerSource_CapsEachFile()
    {
        Directory.CreateDirectory(DataDir);
        var lines = new string[20];
        for (int i = 0; i < lines.Length; i++)
            lines[i] = $"[2026-01-01 00:00:{i:D2}] [SCANNED] item-{i}";

        File.WriteAllLines(Path.Combine(DataDir, "cleaner.log"), lines);

        var entries = new OperationLogService(DataDir).ReadAll(maxPerSource: 5);

        Assert.Equal(5, entries.Count);
    }

    // ── GetSources ───────────────────────────────────────────────────────────

    [Fact]
    public void GetSources_ReportsExistingAndMissing()
    {
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(Path.Combine(DataDir, "cleaner.log"), "[2026-01-01 00:00:00] [SCANNED] x");

        var sources = new OperationLogService(DataDir).GetSources();

        Assert.Contains(sources, s => s.Label == "Cleaner log" && s.Exists);
        Assert.Contains(sources, s => s.Label == "Removal log" && !s.Exists);
        Assert.All(sources, s => Assert.False(string.IsNullOrWhiteSpace(s.SizeDisplay)));
    }

    [Fact]
    public void Paths_AllLiveUnderDataDirectory()
    {
        var svc = new OperationLogService(DataDir);
        Assert.StartsWith(DataDir, svc.CleanerLogPath);
        Assert.StartsWith(DataDir, svc.StartupLogPath);
        Assert.StartsWith(DataDir, svc.CompressionLogPath);
        Assert.StartsWith(DataDir, svc.RemovalLogPath);
        Assert.StartsWith(DataDir, svc.StartupBackupPath);
    }
}
