using System;
using System.IO;
using TyxovTools.Models;
using TyxovTools.Services;
using Xunit;

namespace TyxovTools.Tests;

/// <summary>
/// Settings tests. Every test writes only to a temporary data directory, so the
/// real %LocalAppData%\TyxovTools\settings.json is never touched.
/// </summary>
public class SettingsServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tyxov-settings-" + Guid.NewGuid().ToString("N"));

    public SettingsServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string DataDir => Path.Combine(_root, "data");

    // ── Defaults / load ──────────────────────────────────────────────────────

    [Fact]
    public void Load_MissingFile_ReturnsDefaults()
    {
        var s = new SettingsService(DataDir).Load();

        Assert.Equal(AppSettings.DefaultStartPage, s.StartPage);
        Assert.True(s.AutoScanOnOpen);
        Assert.Equal(AppSettings.DefaultHistoryLimit, s.HistoryLimit);
    }

    [Fact]
    public void Load_CorruptFile_ReturnsDefaults()
    {
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(Path.Combine(DataDir, "settings.json"), "{ this is not json ");

        var s = new SettingsService(DataDir).Load();

        Assert.Equal(AppSettings.DefaultStartPage, s.StartPage);
        Assert.Equal(AppSettings.DefaultHistoryLimit, s.HistoryLimit);
    }

    // ── Round-trip ───────────────────────────────────────────────────────────

    [Fact]
    public void Save_ThenLoad_RoundTrips()
    {
        var svc = new SettingsService(DataDir);
        var written = new AppSettings { StartPage = "Cleaner", AutoScanOnOpen = false, HistoryLimit = 250 };

        Assert.True(svc.Save(written, out string? error));
        Assert.Null(error);

        var read = svc.Load();
        Assert.Equal("Cleaner", read.StartPage);
        Assert.False(read.AutoScanOnOpen);
        Assert.Equal(250, read.HistoryLimit);
    }

    [Fact]
    public void Save_CreatesDataDirectory()
    {
        var svc = new SettingsService(DataDir);
        Assert.False(Directory.Exists(DataDir));

        Assert.True(svc.Save(AppSettings.CreateDefault(), out _));
        Assert.True(File.Exists(svc.SettingsPath));
    }

    [Fact]
    public void Reset_WritesDefaults()
    {
        var svc = new SettingsService(DataDir);
        svc.Save(new AppSettings { StartPage = "Settings", AutoScanOnOpen = false, HistoryLimit = 2000 }, out _);

        Assert.True(svc.Reset(out _));

        var read = svc.Load();
        Assert.Equal(AppSettings.DefaultStartPage, read.StartPage);
        Assert.True(read.AutoScanOnOpen);
        Assert.Equal(AppSettings.DefaultHistoryLimit, read.HistoryLimit);
    }

    // ── Normalisation ────────────────────────────────────────────────────────

    [Theory]
    [InlineData(0,     AppSettings.MinHistoryLimit)]
    [InlineData(10,    AppSettings.MinHistoryLimit)]
    [InlineData(99999, AppSettings.MaxHistoryLimit)]
    public void Normalized_ClampsHistoryLimit(int input, int expected)
    {
        var s = new AppSettings { HistoryLimit = input }.Normalized();
        Assert.Equal(expected, s.HistoryLimit);
    }

    [Fact]
    public void Normalized_EmptyStartPage_FallsBackToDefault()
    {
        var s = new AppSettings { StartPage = "   " }.Normalized();
        Assert.Equal(AppSettings.DefaultStartPage, s.StartPage);
    }

    [Fact]
    public void Save_NormalizesBeforeWriting()
    {
        var svc = new SettingsService(DataDir);
        svc.Save(new AppSettings { HistoryLimit = 5 }, out _);

        Assert.Equal(AppSettings.MinHistoryLimit, svc.Load().HistoryLimit);
    }

    [Fact]
    public void Load_NormalizesStoredValue()
    {
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(Path.Combine(DataDir, "settings.json"),
            "{\"StartPage\":\"Dashboard\",\"AutoScanOnOpen\":true,\"HistoryLimit\":99999}");

        Assert.Equal(AppSettings.MaxHistoryLimit, new SettingsService(DataDir).Load().HistoryLimit);
    }

    // ── Paths ────────────────────────────────────────────────────────────────

    [Fact]
    public void Paths_LiveUnderDataDirectory()
    {
        var svc = new SettingsService(DataDir);
        Assert.Equal(DataDir, svc.DataDirectory);
        Assert.StartsWith(DataDir, svc.SettingsPath);
    }

    [Fact]
    public void Clone_IsIndependentCopy()
    {
        var original = new AppSettings { StartPage = "Cleaner", AutoScanOnOpen = false, HistoryLimit = 100 };
        var copy = original.Clone();

        copy.StartPage = "Settings";
        copy.HistoryLimit = 2000;

        Assert.Equal("Cleaner", original.StartPage);
        Assert.Equal(100, original.HistoryLimit);
    }
}
