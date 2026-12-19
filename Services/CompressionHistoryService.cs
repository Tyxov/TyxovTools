using System.IO;
using System.Text;

namespace TyxovTools.Services;

/// <summary>
/// Append-only log of WOF compression / decompression runs, so the file-level
/// history survives an application restart. Writes to
/// %LocalAppData%\TyxovTools\compression.log and reads it back newest-first.
///
/// One line per file compact.exe reported:
///     [timestamp] [VERB] | folder | name | before | after
/// A '|' is illegal in a Windows file name, so it is a safe delimiter.
/// Thread-safe via lock; every failure is swallowed (logging must never break a run).
/// </summary>
public class CompressionHistoryService
{
    private static readonly string LogDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     "TyxovTools");

    private static readonly string LogFile = Path.Combine(LogDirectory, "compression.log");

    private static readonly object Gate = new();

    public string LogFilePath => LogFile;

    /// <summary>Appends the per-file entries reported by one operation. No-op when empty.</summary>
    public void Append(
        string verb,
        string folderPath,
        IReadOnlyList<WindowsCompressionService.CompressedFileEntry> entries)
    {
        if (entries.Count == 0) return;

        try
        {
            Directory.CreateDirectory(LogDirectory);

            string timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz");
            var    sb        = new StringBuilder(entries.Count * 64);

            foreach (var e in entries)
            {
                sb.Append('[').Append(timestamp).Append("] [").Append(verb).Append("] | ")
                  .Append(folderPath).Append(" | ")
                  .Append(e.Name).Append(" | ")
                  .Append(e.Before).Append(" | ")
                  .Append(e.After)
                  .AppendLine();
            }

            lock (Gate)
                File.AppendAllText(LogFile, sb.ToString());
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CompressionHistoryService] write failed: {ex.Message}");
        }
    }

    /// <summary>Returns up to <paramref name="maxEntries"/> most recent file entries, newest first.</summary>
    public IReadOnlyList<WindowsCompressionService.CompressedFileEntry> ReadRecent(int maxEntries = 500)
    {
        try
        {
            if (!File.Exists(LogFile)) return Array.Empty<WindowsCompressionService.CompressedFileEntry>();

            lock (Gate)
            {
                var result = new List<WindowsCompressionService.CompressedFileEntry>();

                foreach (string line in File.ReadLines(LogFile))
                    if (TryParse(line, out var entry))
                        result.Add(entry);

                result.Reverse();
                if (result.Count > maxEntries)
                    result.RemoveRange(maxEntries, result.Count - maxEntries);

                return result;
            }
        }
        catch
        {
            return Array.Empty<WindowsCompressionService.CompressedFileEntry>();
        }
    }

    private static bool TryParse(string line, out WindowsCompressionService.CompressedFileEntry entry)
    {
        entry = null!;

        string[] parts = line.Split('|');
        if (parts.Length < 5) return false;

        string name = parts[2].Trim();
        if (name.Length == 0) return false;

        if (!long.TryParse(parts[3].Trim(), out long before)) return false;
        if (!long.TryParse(parts[4].Trim(), out long after))  return false;

        entry = new WindowsCompressionService.CompressedFileEntry(name, before, after);
        return true;
    }
}
