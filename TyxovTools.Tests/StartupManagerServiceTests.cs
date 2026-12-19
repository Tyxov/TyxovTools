using System.IO;
using System.Text.Json;
using TyxovTools.Models;
using TyxovTools.Services;
using Xunit;

namespace TyxovTools.Tests;

/// <summary>
/// Startup Manager tests. Every test that changes something operates on a temporary
/// folder and a temporary data directory, so no real startup entry, Run key or
/// user data is touched. Discovery itself is read-only.
/// </summary>
public class StartupManagerServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tyxov-startup-" + Guid.NewGuid().ToString("N"));

    public StartupManagerServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string DataDir => Path.Combine(_root, "data");

    private StartupEntry FolderEntry(string file, bool enabled) => new(
        $"file|{file}", Path.GetFileNameWithoutExtension(file), file,
        StartupLocation.StartupFolder, StartupScope.CurrentUser, "Startup folder (user)",
        enabled, RequiresAdmin: false);

    // ── Discovery ────────────────────────────────────────────────────────────

    [Fact]
    public void Discover_DoesNotThrow_AndReturnsAList()
    {
        var items = new StartupManagerService(DataDir).Discover();
        Assert.NotNull(items);
    }

    [Fact]
    public void Discover_IncludesDisabledItems_FromBackupFile()
    {
        Directory.CreateDirectory(DataDir);
        string id      = @"file|C:\Fake\ZzzStartup.lnk";
        string backup  = JsonSerializer.Serialize(new[]
        {
            new
            {
                Id = id, Name = "Zzz Startup", Command = @"C:\Fake\ZzzStartup.lnk",
                Source = "Startup folder (user)", Location = 1, Scope = 0,
                RegistryValueName = "", RegistryValueKind = 0,
                SourceFilePath = "", StoredFilePath = "",
                DisabledAt = "2026-01-01 00:00:00 +00:00",
            }
        });
        File.WriteAllText(Path.Combine(DataDir, "startup-backup.json"), backup);

        var items = new StartupManagerService(DataDir).Discover();

        Assert.Contains(items, i => i.Id == id && !i.Enabled && !i.RequiresAdmin);
    }

    // ── Folder item change (fully reversible) ────────────────────────────────

    [Fact]
    public void DisableFolderItem_MovesFile_BacksUp_AndLogs()
    {
        string folder = Path.Combine(_root, "startup");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "MyTool.lnk");
        File.WriteAllText(file, "placeholder");

        var svc   = new StartupManagerService(DataDir);
        var entry = FolderEntry(file, enabled: true);

        Assert.True(svc.SetEnabled(entry, enabled: false, out string error));
        Assert.Empty(error);

        Assert.False(File.Exists(file));                       // the file was moved out of the Startup folder
        Assert.True(File.Exists(svc.BackupFilePath));          // a backup record was written
        Assert.True(File.Exists(svc.LogFilePath));
        Assert.Contains("DISABLE", File.ReadAllText(svc.LogFilePath));
    }

    [Fact]
    public void EnableFolderItem_RestoresFile_FromBackup()
    {
        string folder = Path.Combine(_root, "startup");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "MyTool.lnk");
        File.WriteAllText(file, "placeholder");

        var svc   = new StartupManagerService(DataDir);
        var entry = FolderEntry(file, enabled: true);

        Assert.True(svc.SetEnabled(entry, enabled: false, out _));     // disable first
        Assert.False(File.Exists(file));

        var disabled = FolderEntry(file, enabled: false);
        Assert.True(svc.SetEnabled(disabled, enabled: true, out string error));
        Assert.Empty(error);

        Assert.True(File.Exists(file));                                // file is back where it was
        Assert.Contains("ENABLE", File.ReadAllText(svc.LogFilePath));
    }

    // ── Refusals ─────────────────────────────────────────────────────────────

    [Fact]
    public void Disable_AllUsersItem_WhenNotElevated_IsRefused()
    {
        if (StartupManagerService.IsElevated) return;   // refusal only applies to a standard user

        var svc = new StartupManagerService(DataDir);
        var entry = new StartupEntry(
            @"reg|LocalMachine|Registry64|SomeValue", "SomeValue", @"C:\x.exe",
            StartupLocation.RegistryRun, StartupScope.LocalMachine, @"HKLM\...\Run",
            Enabled: true, RequiresAdmin: true);

        Assert.False(svc.SetEnabled(entry, enabled: false, out string error));
        Assert.Contains("administrator", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Enable_RegistryItem_WithoutBackup_IsRefused()
    {
        var svc = new StartupManagerService(DataDir);
        var entry = new StartupEntry(
            @"reg|CurrentUser|Default|NoSuchStartupValue", "NoSuchStartupValue", @"C:\x.exe",
            StartupLocation.RegistryRun, StartupScope.CurrentUser, @"HKCU\...\Run",
            Enabled: false, RequiresAdmin: false);

        Assert.False(svc.SetEnabled(entry, enabled: true, out string error));
        Assert.Contains("backup", error, StringComparison.OrdinalIgnoreCase);
    }
}
