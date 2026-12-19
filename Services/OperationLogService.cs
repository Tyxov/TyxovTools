using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using TyxovTools.Models;

namespace TyxovTools.Services;

/// <summary>
/// Reads the module log files written by the Cleaner, Optimizer, Compressor and
/// Software Manager and normalises them into a single, newest-first list so the
/// Safety Center can show everything that has been changed on this machine.
///
/// Read-only: this service never writes, deletes or rotates a log. All parsing is
/// tolerant — an unreadable or malformed file simply contributes no entries.
/// </summary>
public class OperationLogService
{
    // [timestamp] [ACTION] rest          — cleaner / startup / removal logs
    private static readonly Regex CommonLine = new(
        @"^\[(?<ts>[^\]]+)\]\s*\[(?<action>[^\]]+)\]\s*(?<rest>.*)$",
        RegexOptions.Compiled);

    // [timestamp] [VERB] | folder | name | before | after   — compression log
    private static readonly Regex CompressionLine = new(
        @"^\[(?<ts>[^\]]+)\]\s*\[(?<verb>[^\]]+)\]\s*\|\s*(?<folder>[^|]*)\|\s*(?<name>[^|]*)\|\s*(?<before>[^|]*)\|\s*(?<after>[^|]*)$",
        RegexOptions.Compiled);

    private readonly string _dataDir;

    public OperationLogService(string? dataDirectory = null)
    {
        _dataDir = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TyxovTools");
    }

    public string DataDirectory      => _dataDir;
    public string CleanerLogPath     => Path.Combine(_dataDir, "cleaner.log");
    public string StartupLogPath     => Path.Combine(_dataDir, "startup.log");
    public string CompressionLogPath => Path.Combine(_dataDir, "compression.log");
    public string RemovalLogPath     => Path.Combine(_dataDir, "removal.log");
    public string StartupBackupPath  => Path.Combine(_dataDir, "startup-backup.json");
    public string DisabledItemsDir   => Path.Combine(_dataDir, "startup-disabled");

    // ═════════════════════════════════════════════════════════════════════════
    // Read
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>All recorded operations across every module, newest first.</summary>
    public IReadOnlyList<SafetyLogEntry> ReadAll(int maxPerSource = 500)
    {
        var all = new List<SafetyLogEntry>();
        ReadInto(all, CleanerLogPath,     LogModule.Cleaner,    maxPerSource);
        ReadInto(all, StartupLogPath,     LogModule.Optimizer,  maxPerSource);
        ReadInto(all, CompressionLogPath, LogModule.Compressor, maxPerSource);
        ReadInto(all, RemovalLogPath,     LogModule.Software,   maxPerSource);

        return all.OrderByDescending(e => e.Timestamp).ToList();
    }

    private static void ReadInto(List<SafetyLogEntry> sink, string path, LogModule module, int max)
    {
        try
        {
            if (!File.Exists(path)) return;

            var parsed = new List<SafetyLogEntry>();
            foreach (string line in File.ReadLines(path))
                if (TryParse(line, module, out var entry)) parsed.Add(entry);

            // Keep only the most recent entries from each file.
            if (parsed.Count > max) parsed.RemoveRange(0, parsed.Count - max);
            sink.AddRange(parsed);
        }
        catch { /* unreadable log: contributes nothing */ }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Parse (testable)
    // ═════════════════════════════════════════════════════════════════════════

    internal static bool TryParse(string line, LogModule module, out SafetyLogEntry entry)
    {
        entry = null!;
        if (string.IsNullOrWhiteSpace(line)) return false;

        if (module == LogModule.Compressor)
        {
            var m = CompressionLine.Match(line);
            if (!m.Success) return false;

            string verb = m.Groups["verb"].Value.Trim().ToUpperInvariant();
            entry = new SafetyLogEntry(
                ParseTimestamp(m.Groups["ts"].Value),
                module,
                verb,
                m.Groups["name"].Value.Trim(),
                $"{m.Groups["folder"].Value.Trim()}  ·  " +
                $"{m.Groups["before"].Value.Trim()} → {m.Groups["after"].Value.Trim()} bytes",
                SeverityFor(verb));
            return true;
        }

        var c = CommonLine.Match(line);
        if (!c.Success) return false;

        string action = c.Groups["action"].Value.Trim().ToUpperInvariant();
        string rest   = c.Groups["rest"].Value.Trim();

        int sep       = rest.IndexOf('|');
        string summary = (sep < 0 ? rest : rest[..sep]).Trim();
        string detail  = sep < 0 ? string.Empty : rest[(sep + 1)..].Trim();

        entry = new SafetyLogEntry(
            ParseTimestamp(c.Groups["ts"].Value),
            module,
            action,
            summary.Length == 0 ? "(no description)" : summary,
            detail,
            SeverityFor(action));
        return true;
    }

    internal static DateTimeOffset ParseTimestamp(string raw)
        => DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var ts)
            ? ts
            : DateTimeOffset.MinValue;

    internal static LogSeverity SeverityFor(string action)
    {
        string a = action.ToUpperInvariant();
        if (a.Contains("FAIL") || a.Contains("ERROR"))                    return LogSeverity.Error;
        if (a.Contains("REFUS") || a.Contains("CANCEL"))                  return LogSeverity.Warning;
        if (a.Contains("SUCCEED") || a.Contains("CLEAN") || a.Contains("ENABLE") ||
            a.Contains("DISABLE") || a.Contains("COMPRESS"))              return LogSeverity.Success;
        return LogSeverity.Info;
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Locations
    // ═════════════════════════════════════════════════════════════════════════

    public IReadOnlyList<LogSourceInfo> GetSources()
    {
        var list = new List<LogSourceInfo>();
        Add(list, "Cleaner log",      CleanerLogPath);
        Add(list, "Startup log",      StartupLogPath);
        Add(list, "Compression log",  CompressionLogPath);
        Add(list, "Removal log",      RemovalLogPath);
        Add(list, "Startup backup",   StartupBackupPath);
        return list;
    }

    private static void Add(List<LogSourceInfo> list, string label, string path)
    {
        bool exists = false;
        long bytes  = 0;
        try
        {
            var fi = new FileInfo(path);
            exists = fi.Exists;
            if (exists) bytes = fi.Length;
        }
        catch { /* ignore */ }

        list.Add(new LogSourceInfo(
            label, path, exists,
            exists ? SystemCleanerService.FormatBytes(bytes) : "not created yet"));
    }
}
