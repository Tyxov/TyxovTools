using System.IO;

namespace TyxovTools.Services;

/// <summary>
/// Append-only log for all removal operations (attempted, succeeded, failed, cancelled).
/// Writes to %LocalAppData%\TyxovTools\removal.log.
/// Thread-safe via lock.
/// </summary>
public class RemovalLogService
{
    private static readonly string LogDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     "TyxovTools");

    private static readonly string LogFile = Path.Combine(LogDirectory, "removal.log");

    private static readonly object _lock = new();

    public enum OperationResult { Attempted, Succeeded, Failed, Cancelled, Refused }

    public void Log(
        string appName,
        string appVersion,
        string publisher,
        OperationResult result,
        string details,
        string? errorMessage = null)
    {
        try
        {
            Directory.CreateDirectory(LogDirectory);

            string timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz");
            string resultStr = result.ToString().ToUpperInvariant();
            string line = $"[{timestamp}] [{resultStr}] {appName} v{appVersion} ({publisher}) | {details}";
            if (!string.IsNullOrWhiteSpace(errorMessage))
                line += $" | ERROR: {errorMessage}";

            lock (_lock)
                File.AppendAllText(LogFile, line + Environment.NewLine);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RemovalLogService] Failed to write log: {ex.Message}");
        }
    }

    public string LogFilePath => LogFile;

    /// <summary>Returns last N log lines, newest first. Returns empty list on error.</summary>
    public IReadOnlyList<string> ReadRecentEntries(int maxLines = 50)
    {
        try
        {
            if (!File.Exists(LogFile)) return Array.Empty<string>();
            lock (_lock)
            {
                var lines = File.ReadAllLines(LogFile);
                return lines.Reverse().Take(maxLines).ToList();
            }
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
}
