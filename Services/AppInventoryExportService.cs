using System.Globalization;
using System.Text;
using System.Text.Json;
using TyxovTools.Models;

namespace TyxovTools.Services;

/// <summary>
/// Exports the installed-application inventory to CSV or JSON. Read-only: it only
/// formats the data it is given and never touches the system.
/// </summary>
public static class AppInventoryExportService
{
    private static readonly string[] Headers =
    {
        "DisplayName", "Publisher", "Version", "Type", "Category",
        "RemovalStatus", "InstallDate", "EstimatedSizeKb", "InstallLocation", "StatusReason",
    };

    /// <summary>Human-readable size from a KB value. Returns "Unknown" when the size is 0/negative.</summary>
    public static string FormatSizeKb(long kb)
    {
        if (kb <= 0) return "Unknown";

        double mb = kb / 1024.0;
        if (mb >= 1024) return $"{mb / 1024:0.##} GB";
        if (mb >= 1)    return $"{mb:0.#} MB";
        return $"{kb} KB";
    }

    /// <summary>Builds a CSV document. Fields containing commas, quotes or newlines are quoted and escaped.</summary>
    public static string ToCsv(IEnumerable<AppEntry> rows)
    {
        var sb = new StringBuilder();
        sb.Append(string.Join(",", Headers)).Append('\n');

        foreach (var app in rows)
        {
            string[] fields =
            {
                app.DisplayName,
                app.Publisher,
                app.Version,
                TypeLabel(app),
                app.Category.ToString(),
                app.RemovalStatus.ToString(),
                app.InstallDate,
                ParseSizeKb(app.EstimatedSizeMb).ToString(CultureInfo.InvariantCulture),
                app.InstallLocation,
                app.StatusReason,
            };

            sb.Append(string.Join(",", fields.Select(Escape))).Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>Builds an indented JSON document.</summary>
    public static string ToJson(IEnumerable<AppEntry> rows)
    {
        var list = rows.Select(app => new
        {
            app.DisplayName,
            app.Publisher,
            app.Version,
            Type                 = TypeLabel(app),
            Category             = app.Category.ToString(),
            RemovalStatus        = app.RemovalStatus.ToString(),
            app.InstallDate,
            EstimatedSizeKb      = ParseSizeKb(app.EstimatedSizeMb),
            app.InstallLocation,
            app.UninstallString,
            app.QuietUninstallString,
            app.PackageFullName,
            app.StatusReason,
        }).ToList();

        return JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string TypeLabel(AppEntry app)
        => app.Type == AppType.StoreApp ? "Microsoft Store" : "Win32";

    internal static long ParseSizeKb(string? text)
        => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long kb) && kb > 0 ? kb : 0;

    /// <summary>Quotes a CSV field only when it contains a separator, quote or line break.</summary>
    internal static string Escape(string field)
    {
        if (!field.Contains(',') && !field.Contains('"') && !field.Contains('\n') && !field.Contains('\r'))
            return field;

        return "\"" + field.Replace("\"", "\"\"") + "\"";
    }
}
