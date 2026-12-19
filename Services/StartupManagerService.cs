using System.IO;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;
using TyxovTools.Models;

namespace TyxovTools.Services;

/// <summary>
/// Reads and (optionally) changes the programs Windows starts at sign-in.
///
/// Sources: the per-user and machine "...\CurrentVersion\Run" keys (64- and
/// 32-bit views) and the per-user and common Startup folders.
///
/// Safety model — nothing here runs on its own:
///   - Discovery is read-only.
///   - Changing an item is explicit and reversible: the original value or file is
///     saved to a backup file first, then the change is applied, and every change
///     is appended to a log. Enable restores the saved original.
///   - Machine-wide (HKLM / common) items need administrator; the caller must
///     check <see cref="IsElevated"/> before requesting a change.
///   - Descriptions here do NOT reflect Windows' own Task Manager "disabled" flag
///     (StartupApproved); those items still appear enabled. This is a known limit.
///
/// All data is stored under %LocalAppData%\TyxovTools by default.
/// </summary>
public class StartupManagerService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private readonly string _dataDir;
    private readonly string _disabledDir;
    private readonly object _gate = new();

    /// <summary>Default data directory, or <paramref name="dataDirectory"/> for tests.</summary>
    public StartupManagerService(string? dataDirectory = null)
    {
        _dataDir = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TyxovTools");
        _disabledDir = Path.Combine(_dataDir, "startup-disabled");
    }

    public string LogFilePath    => Path.Combine(_dataDir, "startup.log");
    public string BackupFilePath => Path.Combine(_dataDir, "startup-backup.json");

    public static bool IsElevated { get; } = DetectElevation();

    private static bool DetectElevation()
    {
        try
        {
            using var identity  = WindowsIdentity.GetCurrent();
            var       principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Discovery (read-only)
    // ═════════════════════════════════════════════════════════════════════════

    public IReadOnlyList<StartupEntry> Discover()
    {
        var entries  = new List<StartupEntry>();
        var disabled = LoadBackup().ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);

        ReadRunKey(RegistryHive.CurrentUser, RegistryView.Default,   StartupScope.CurrentUser, entries, disabled);
        ReadRunKey(RegistryHive.LocalMachine, RegistryView.Registry64, StartupScope.LocalMachine, entries, disabled);
        if (Environment.Is64BitOperatingSystem)
            ReadRunKey(RegistryHive.LocalMachine, RegistryView.Registry32, StartupScope.LocalMachine, entries, disabled);

        ReadStartupFolder(Environment.GetFolderPath(Environment.SpecialFolder.Startup),       StartupScope.CurrentUser,  entries);
        ReadStartupFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), StartupScope.LocalMachine, entries);

        // Items disabled here are kept in the backup so they can be re-enabled.
        foreach (var b in disabled.Values)
            entries.Add(new StartupEntry(
                b.Id, b.Name, b.Command,
                (StartupLocation)b.Location, (StartupScope)b.Scope, b.Source,
                Enabled: false,
                RequiresAdmin: b.Scope == (int)StartupScope.LocalMachine));

        return entries
            .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static void ReadRunKey(
        RegistryHive hive, RegistryView view, StartupScope scope,
        List<StartupEntry> entries, IReadOnlyDictionary<string, BackupRecord> disabled)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key     = baseKey.OpenSubKey(RunKeyPath, writable: false);
            if (key is null) return;

            foreach (string valueName in key.GetValueNames())
            {
                if (string.IsNullOrEmpty(valueName)) continue;

                string id = RegistryId(hive, view, valueName);
                if (disabled.ContainsKey(id)) continue;   // already listed as disabled

                string command = key.GetValue(valueName)?.ToString() ?? string.Empty;
                string source  = hive == RegistryHive.CurrentUser
                    ? @"HKCU\...\Run"
                    : @"HKLM\...\Run" + (view == RegistryView.Registry32 ? " (32-bit)" : "");

                entries.Add(new StartupEntry(
                    id, valueName.Trim(), command,
                    StartupLocation.RegistryRun, scope, source,
                    Enabled: true,
                    RequiresAdmin: scope == StartupScope.LocalMachine));
            }
        }
        catch { /* unreadable key: skip silently */ }
    }

    private static void ReadStartupFolder(string folder, StartupScope scope, List<StartupEntry> entries)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;

        try
        {
            foreach (string file in Directory.EnumerateFiles(folder))
            {
                string fileName = Path.GetFileName(file);
                if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;

                entries.Add(new StartupEntry(
                    FolderId(file), Path.GetFileNameWithoutExtension(file), file,
                    StartupLocation.StartupFolder, scope,
                    scope == StartupScope.CurrentUser ? "Startup folder (user)" : "Startup folder (all users)",
                    Enabled: true,
                    RequiresAdmin: scope == StartupScope.LocalMachine));
            }
        }
        catch { /* unreadable folder: skip silently */ }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Change (explicit, backed up, logged)
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Enables or disables a startup item. Returns false and sets
    /// <paramref name="error"/> on failure. The original value/file is backed up
    /// before any removal so the change can be undone from this screen.
    /// </summary>
    public bool SetEnabled(StartupEntry entry, bool enabled, out string error)
    {
        error = string.Empty;

        // Both directions touch the same all-users (HKLM) Run key, so the
        // elevation guard must cover enabling as well as disabling.
        if (entry.RequiresAdmin && !IsElevated)
        {
            error = "Changing an all-users startup item requires running Tyxov Tools as administrator.";
            Log(entry, "REFUSED", error);
            return false;
        }

        try
        {
            Directory.CreateDirectory(_dataDir);
            bool ok = entry.Location == StartupLocation.RegistryRun
                ? SetRegistryEnabled(entry, enabled, out error)
                : SetFolderEnabled(entry, enabled, out error);

            Log(entry, enabled ? "ENABLE" : "DISABLE", ok ? "ok" : error);
            return ok;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log(entry, enabled ? "ENABLE" : "DISABLE", error);
            return false;
        }
    }

    private bool SetRegistryEnabled(StartupEntry entry, bool enabled, out string error)
    {
        error = string.Empty;
        var (hive, view, valueName) = ParseRegistryId(entry.Id);

        using var baseKey = RegistryKey.OpenBaseKey(hive, view);

        if (enabled)
        {
            var record = LoadBackup(out bool corrupt).FirstOrDefault(b => b.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase));
            if (record is null)
            {
                error = BackupLookupError(corrupt);
                return false;
            }

            using var key = baseKey.OpenSubKey(RunKeyPath, writable: true)
                            ?? baseKey.CreateSubKey(RunKeyPath, writable: true);
            if (key is null) { error = "The Run key could not be opened."; return false; }

            key.SetValue(record.RegistryValueName, record.Command, (RegistryValueKind)record.RegistryValueKind);
            RemoveBackup(entry.Id);
            return true;
        }

        using var writeKey = baseKey.OpenSubKey(RunKeyPath, writable: true);
        if (writeKey is null) { error = "The Run key could not be opened for writing."; return false; }

        object? raw = writeKey.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (raw is null) { error = "The startup item no longer exists."; return false; }

        var backup = new BackupRecord
        {
            Id                 = entry.Id,
            Name               = entry.Name,
            Command            = raw.ToString() ?? string.Empty,
            Source             = entry.Source,
            Location           = (int)entry.Location,
            Scope              = (int)entry.Scope,
            RegistryValueName  = valueName,
            RegistryValueKind  = (int)writeKey.GetValueKind(valueName),
            DisabledAt         = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
        };

        SaveBackup(backup);
        writeKey.DeleteValue(valueName, throwOnMissingValue: false);
        return true;
    }

    private bool SetFolderEnabled(StartupEntry entry, bool enabled, out string error)
    {
        error = string.Empty;

        if (enabled)
        {
            var record = LoadBackup(out bool corrupt).FirstOrDefault(b => b.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase));
            if (record is null) { error = BackupLookupError(corrupt); return false; }

            string stored = record.StoredFilePath;
            if (string.IsNullOrEmpty(stored) || !File.Exists(stored))
            {
                error = "The backed-up startup file is missing.";
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(record.SourceFilePath)!);
            File.Move(stored, record.SourceFilePath, overwrite: true);
            RemoveBackup(entry.Id);
            return true;
        }

        string source = entry.Command;
        if (!File.Exists(source)) { error = "The startup file no longer exists."; return false; }

        Directory.CreateDirectory(_disabledDir);
        string storedPath = Path.Combine(_disabledDir, Path.GetFileName(source));
        if (File.Exists(storedPath))
            storedPath = Path.Combine(_disabledDir, $"{Guid.NewGuid():N}_{Path.GetFileName(source)}");

        var backup = new BackupRecord
        {
            Id               = entry.Id,
            Name             = entry.Name,
            Command          = source,
            Source           = entry.Source,
            Location         = (int)entry.Location,
            Scope            = (int)entry.Scope,
            SourceFilePath   = source,
            StoredFilePath   = storedPath,
            DisabledAt       = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
        };

        SaveBackup(backup);
        File.Move(source, storedPath);
        return true;
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Ids
    // ═════════════════════════════════════════════════════════════════════════

    private static string RegistryId(RegistryHive hive, RegistryView view, string valueName)
        => $"reg|{hive}|{view}|{valueName}";

    private static string FolderId(string filePath)
        => $"file|{filePath}";

    private static (RegistryHive Hive, RegistryView View, string ValueName) ParseRegistryId(string id)
    {
        string[] parts = id.Split('|', 4);   // 4th part keeps any '|' inside the value name
        var hive = parts.Length > 1 && parts[1] == nameof(RegistryHive.CurrentUser)
            ? RegistryHive.CurrentUser
            : RegistryHive.LocalMachine;
        var view = parts.Length > 2 && Enum.TryParse<RegistryView>(parts[2], out var v)
            ? v
            : RegistryView.Default;
        string valueName = parts.Length > 3 ? parts[3] : string.Empty;
        return (hive, view, valueName);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Backup store
    // ═════════════════════════════════════════════════════════════════════════

    private sealed record BackupRecord
    {
        public string Id               { get; init; } = string.Empty;
        public string Name             { get; init; } = string.Empty;
        public string Command          { get; init; } = string.Empty;
        public string Source           { get; init; } = string.Empty;
        public int    Location         { get; init; }
        public int    Scope            { get; init; }
        public string RegistryValueName{ get; init; } = string.Empty;
        public int    RegistryValueKind{ get; init; }
        public string SourceFilePath   { get; init; } = string.Empty;
        public string StoredFilePath   { get; init; } = string.Empty;
        public string DisabledAt       { get; init; } = string.Empty;
    }

    /// <summary>
    /// Reads the backup store. <paramref name="corrupt"/> is set when the file
    /// exists but could not be read/parsed — distinct from "no backups yet", so
    /// the caller can tell corruption apart from absence.
    /// </summary>
    private List<BackupRecord> LoadBackup(out bool corrupt)
    {
        corrupt = false;
        try
        {
            if (!File.Exists(BackupFilePath)) return new List<BackupRecord>();
            lock (_gate)
            {
                string json = File.ReadAllText(BackupFilePath);
                var list = JsonSerializer.Deserialize<List<BackupRecord>>(json);
                if (list is null) { corrupt = true; return new List<BackupRecord>(); }
                return list;
            }
        }
        catch { corrupt = true; return new List<BackupRecord>(); }
    }

    private List<BackupRecord> LoadBackup() => LoadBackup(out _);

    /// <summary>
    /// Writes the store, first keeping a rolling <c>.bak</c> of the previous
    /// contents so a truncated/corrupt write never destroys the only copy.
    /// </summary>
    private void WriteBackup(List<BackupRecord> all)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(_dataDir);
            try
            {
                if (File.Exists(BackupFilePath))
                    File.Copy(BackupFilePath, BackupFilePath + ".bak", overwrite: true);
            }
            catch { /* best effort — never block the write on the backup step */ }

            File.WriteAllText(BackupFilePath,
                JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private void SaveBackup(BackupRecord record)
    {
        var all = LoadBackup();
        all.RemoveAll(b => b.Id.Equals(record.Id, StringComparison.OrdinalIgnoreCase));
        all.Add(record);
        WriteBackup(all);
    }

    private void RemoveBackup(string id)
    {
        var all = LoadBackup();
        if (all.RemoveAll(b => b.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) == 0) return;
        WriteBackup(all);
    }

    /// <summary>Friendly refusal text for a missing vs. unreadable backup store.</summary>
    private static string BackupLookupError(bool corrupt) => corrupt
        ? "The startup backup store is unreadable (corrupt). Restore a '.bak' copy before re-enabling items."
        : "No backup was found for this item, so it cannot be re-enabled.";

    // ═════════════════════════════════════════════════════════════════════════
    // Log
    // ═════════════════════════════════════════════════════════════════════════

    private void Log(StartupEntry entry, string action, string details)
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            string line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] [{action}] {entry.Name} | " +
                          $"{entry.Source} | {entry.Command} | {details}";
            lock (_gate)
                File.AppendAllText(LogFilePath, line + Environment.NewLine);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[StartupManagerService] log failed: {ex.Message}");
        }
    }
}
