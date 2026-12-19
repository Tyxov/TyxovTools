using System.Text.Json;
using TyxovTools.Models;
using TyxovTools.Services;
using Xunit;

namespace TyxovTools.Tests;

/// <summary>
/// Export formatter tests. The service is pure formatting — no system access.
/// </summary>
public class AppInventoryExportServiceTests
{
    private static AppEntry App(string name, string publisher = "Contoso", string sizeKb = "2048") => new()
    {
        Id              = name,
        DisplayName     = name,
        Publisher       = publisher,
        Version         = "1.2.3",
        Type            = AppType.Win32,
        Category        = AppCategory.ThirdParty,
        RemovalStatus   = RemovalStatus.Optional,
        InstallDate     = "2026-01-15",
        EstimatedSizeMb = sizeKb,
        InstallLocation = @"C:\Program Files\" + name,
    };

    // ── FormatSizeKb ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData(0,      "Unknown")]
    [InlineData(-5,     "Unknown")]
    [InlineData(512,    "512 KB")]
    [InlineData(1024,   "1 MB")]
    [InlineData(2048,   "2 MB")]
    [InlineData(1536,   "1.5 MB")]
    [InlineData(1048576,"1 GB")]
    public void FormatSizeKb_Formats(long kb, string expected)
        => Assert.Equal(expected, AppInventoryExportService.FormatSizeKb(kb));

    // ── Escape ───────────────────────────────────────────────────────────────

    [Fact]
    public void Escape_LeavesPlainFieldsUntouched()
        => Assert.Equal("Plain", AppInventoryExportService.Escape("Plain"));

    [Theory]
    [InlineData("a,b",   "\"a,b\"")]
    [InlineData("a\"b",  "\"a\"\"b\"")]
    [InlineData("a\nb",  "\"a\nb\"")]
    public void Escape_QuotesFieldsWithSeparators(string input, string expected)
        => Assert.Equal(expected, AppInventoryExportService.Escape(input));

    // ── CSV ──────────────────────────────────────────────────────────────────

    [Fact]
    public void ToCsv_WritesHeader_ThenOneRowPerApp()
    {
        string csv = AppInventoryExportService.ToCsv(new[] { App("Alpha"), App("Beta") });

        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);                                  // header + 2 rows
        Assert.StartsWith("DisplayName,Publisher,Version", lines[0]);
        Assert.Contains("Alpha", lines[1]);
        Assert.Contains("Beta",  lines[2]);
    }

    [Fact]
    public void ToCsv_QuotesFieldsContainingCommas()
    {
        string csv = AppInventoryExportService.ToCsv(new[] { App("Beta", publisher: "Acme, Inc.") });

        Assert.Contains("\"Acme, Inc.\"", csv);
    }

    // ── JSON ─────────────────────────────────────────────────────────────────

    [Fact]
    public void ToJson_ProducesValidJson_WithOneObjectPerApp()
    {
        string json = AppInventoryExportService.ToJson(new[] { App("Alpha") });

        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(1, doc.RootElement.GetArrayLength());
        Assert.Equal("Alpha", doc.RootElement[0].GetProperty("DisplayName").GetString());
    }

    [Fact]
    public void ToJson_EmptyInput_IsAnEmptyArray()
    {
        using var doc = JsonDocument.Parse(AppInventoryExportService.ToJson(Array.Empty<AppEntry>()));
        Assert.Equal(0, doc.RootElement.GetArrayLength());
    }
}
