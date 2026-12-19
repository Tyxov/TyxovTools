using System.Collections.ObjectModel;
using System.IO;
using Microsoft.Win32;
using TyxovTools.Models;
using Windows.Management.Deployment;

namespace TyxovTools.Services;

/// <summary>
/// Discovers installed Win32 and Microsoft Store applications.
/// Read-only — no system modifications, no admin required for standard discovery.
/// </summary>
public class AppDiscoveryService
{
    // Registry hives + views + paths that contain Win32 uninstall entries.
    // Both 64- and 32-bit views of the machine hive are read explicitly rather
    // than relying on the process bitness / a hand-written WOW6432Node path.
    private static readonly (RegistryHive hive, RegistryView view, string path)[] UninstallKeys =
    [
        (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (RegistryHive.CurrentUser,  RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
    ];

    public async Task<IReadOnlyList<AppEntry>> DiscoverAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);

        await Task.Run(() =>
        {
            progress?.Report("Reading Win32 applications from registry…");
            DiscoverWin32Apps(results, cancellationToken);
        }, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();

        progress?.Report("Reading Microsoft Store applications…");
        await DiscoverStoreAppsAsync(results, cancellationToken);

        progress?.Report($"Discovery complete — {results.Count} applications found.");

        return results.Values
            .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ── Win32 registry discovery ────────────────────────────────────────────

    private static void DiscoverWin32Apps(
        Dictionary<string, AppEntry> results,
        CancellationToken ct)
    {
        foreach (var (hive, view, path) in UninstallKeys)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key     = baseKey.OpenSubKey(path, writable: false);
                if (key == null) continue;

                foreach (string subName in key.GetSubKeyNames())
                {
                    ct.ThrowIfCancellationRequested();

                    try
                    {
                        using var sub = key.OpenSubKey(subName, writable: false);
                        if (sub == null) continue;

                        var entry = ReadWin32Entry(sub, subName);
                        if (entry == null) continue;

                        // De-duplicate: prefer the entry with more data
                        if (!results.TryGetValue(entry.Id, out var existing) ||
                            entry.UninstallString.Length > existing.UninstallString.Length)
                        {
                            results[entry.Id] = entry;
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine(
                            $"[AppDiscovery] Skipping registry key '{subName}': {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[AppDiscovery] Cannot open registry hive {hive}\\{path}: {ex.Message}");
            }
        }
    }

    private static AppEntry? ReadWin32Entry(RegistryKey sub, string keyName)
    {
        string displayName = sub.GetValue("DisplayName") as string ?? string.Empty;
        if (string.IsNullOrWhiteSpace(displayName)) return null;

        // Skip update entries and system components without display names
        string? releaseType = sub.GetValue("ReleaseType") as string;
        if (string.Equals(releaseType, "Update", StringComparison.OrdinalIgnoreCase)) return null;

        string? parentKey = sub.GetValue("ParentKeyName") as string;
        if (!string.IsNullOrEmpty(parentKey)) return null; // child entry of another installer

        string publisher        = sub.GetValue("Publisher")            as string ?? string.Empty;
        string version          = sub.GetValue("DisplayVersion")       as string ?? string.Empty;
        string installLocation  = sub.GetValue("InstallLocation")      as string ?? string.Empty;
        string uninstallString  = sub.GetValue("UninstallString")      as string ?? string.Empty;
        string quietUninstall   = sub.GetValue("QuietUninstallString") as string ?? string.Empty;
        string installDate      = sub.GetValue("InstallDate")          as string ?? string.Empty;
        string displayIcon      = sub.GetValue("DisplayIcon")          as string ?? string.Empty;

        // Windows sets this DWORD to keep an entry out of its own installed-apps
        // list (runtimes, redistributables, SDK manifests, updaters…).
        bool systemComponent = sub.GetValue("SystemComponent") is int sc && sc != 0;

        // Icon source: the registry's DisplayIcon when present, otherwise the
        // executable the uninstaller runs (skipped for msiexec, whose icon
        // would just be the generic Windows installer).
        string iconPath = displayIcon;
        if (string.IsNullOrWhiteSpace(iconPath))
        {
            iconPath = ExtractExecutable(uninstallString);
            if (IsWindowsInstaller(iconPath))
                iconPath = ExtractExecutable(quietUninstall);
            if (IsWindowsInstaller(iconPath))
                iconPath = string.Empty;
        }
        // MSI/uninstaller-only entries carry no icon; fall back to the app's
        // main executable under its install folder.
        if (string.IsNullOrWhiteSpace(iconPath))
            iconPath = FindMainExecutable(installLocation, displayName);

        long sizeKb = 0;
        var sizeObj = sub.GetValue("EstimatedSize");
        if (sizeObj is int sizeInt) sizeKb = sizeInt;

        // Registry EstimatedSize is self-reported by the installer — not verified.
        // Store raw KB value; ViewModel will label it "(app-reported)" or "Unknown".
        string sizeRaw = sizeKb > 0 ? sizeKb.ToString() : string.Empty;

        // Use key name as stable ID; normalise display name for de-dup key
        string id = NormaliseId(displayName);

        var (category, status, reason) = AppClassificationService.Classify(
            displayName, publisher, uninstallString, string.Empty, AppType.Win32, systemComponent);

        return new AppEntry
        {
            Id                  = id,
            DisplayName         = displayName,
            Publisher           = publisher,
            Version             = version,
            InstallLocation     = installLocation,
            IconPath            = iconPath,
            Type                = AppType.Win32,
            Category            = category,
            RemovalStatus       = status,
            StatusReason        = reason,
            UninstallString     = uninstallString,
            QuietUninstallString = quietUninstall,
            InstallDate         = FormatInstallDate(installDate),
            EstimatedSizeMb     = sizeRaw,
        };
    }

    // ── Microsoft Store / MSIX discovery via PackageManager ────────────────

    private static async Task DiscoverStoreAppsAsync(
        Dictionary<string, AppEntry> results,
        CancellationToken ct)
    {
        await Task.Run(() =>
        {
            try
            {
                var pm = new PackageManager();

                // FindPackagesForUser("") = current user, no admin required
                var packages = pm.FindPackagesForUser(string.Empty);

                foreach (var pkg in packages)
                {
                    ct.ThrowIfCancellationRequested();

                    try
                    {
                        // Skip framework and resource packages — not user-removable apps
                        if (pkg.IsFramework || pkg.IsResourcePackage || pkg.IsBundle)
                            continue;

                        // Skip packages with no display name
                        string displayName = pkg.DisplayName;
                        if (string.IsNullOrWhiteSpace(displayName)) continue;

                        // Skip packages whose display name looks like an internal resource key
                        if (displayName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
                            continue;

                        string publisher       = pkg.PublisherDisplayName ?? string.Empty;
                        string version         = FormatVersion(pkg.Id.Version);
                        string pfn             = pkg.Id.FamilyName ?? string.Empty;
                        string fullName        = pkg.Id.FullName   ?? string.Empty;
                        string installLocation = pkg.InstalledLocation?.Path ?? string.Empty;

                        string id = "store_" + NormaliseId(displayName + "_" + pfn);

                        // The package's declared logo (a path inside the install
                        // folder). Resolving it to an absolute path lets the icon
                        // service load the same asset the Start menu shows.
                        string iconPath = string.Empty;
                        try
                        {
                            string logo = pkg.Logo?.OriginalString ?? string.Empty;
                            if (logo.Length > 0 && installLocation.Length > 0)
                                iconPath = Path.Combine(installLocation, logo);
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine(
                                $"[AppDiscovery] Logo unavailable for '{displayName}': {ex.Message}");
                        }

                        var (category, status, reason) = AppClassificationService.Classify(
                            displayName, publisher, string.Empty, pfn, AppType.StoreApp);

                        var entry = new AppEntry
                        {
                            Id                = id,
                            DisplayName       = displayName,
                            Publisher         = publisher,
                            Version           = version,
                            InstallLocation   = installLocation,
                            IconPath          = iconPath,
                            Type              = AppType.StoreApp,
                            Category          = category,
                            RemovalStatus     = status,
                            StatusReason      = reason,
                            PackageFamilyName = pfn,
                            PackageFullName   = fullName,
                        };

                        if (!results.ContainsKey(id))
                            results[id] = entry;
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine(
                            $"[AppDiscovery] Skipping Store package: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[AppDiscovery] PackageManager discovery failed: {ex.Message}");
            }
        }, ct);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Pulls the executable path out of an uninstall command line, e.g.
    /// <c>"C:\App\unins000.exe" /S</c> or <c>C:\App\setup.exe /remove</c>.
    /// Returns an empty string when the command is blank or has no .exe.
    /// </summary>
    private static string ExtractExecutable(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return string.Empty;

        string s = command.Trim();
        if (s.StartsWith('"'))
        {
            int close = s.IndexOf('"', 1);
            if (close > 1) return s[1..close];
        }

        // Unquoted: cut at the end of the first ".exe" so paths with spaces survive.
        int exe = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe >= 0 ? s[..(exe + 4)] : s;
    }

    /// <summary>True when the path points at the Windows Installer itself.</summary>
    private static bool IsWindowsInstaller(string path)
        => path.EndsWith("msiexec.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Finds the most likely main executable of an app inside its install
    /// folder: a top-level .exe whose name matches the display name, otherwise
    /// the largest one. Uninstallers/setup helpers are ignored. Returns an
    /// empty string when nothing suitable is found.
    /// </summary>
    private static string FindMainExecutable(string installLocation, string displayName)
    {
        if (string.IsNullOrWhiteSpace(installLocation)) return string.Empty;

        try
        {
            string dir = installLocation.Trim().Trim('"');
            if (!Directory.Exists(dir)) return string.Empty;

            var candidates = new List<(string Path, long Size)>();
            foreach (string file in Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (IsHelperExecutable(name)) continue;

                try { candidates.Add((file, new FileInfo(file).Length)); }
                catch { /* unreadable file — skip */ }
            }

            if (candidates.Count == 0) return string.Empty;

            string wanted = NormaliseId(displayName);
            foreach (var candidate in candidates)
            {
                if (NormaliseId(Path.GetFileNameWithoutExtension(candidate.Path)) == wanted)
                    return candidate.Path;
            }

            // No name match — the largest binary is usually the main executable.
            return candidates.OrderByDescending(c => c.Size).First().Path;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsHelperExecutable(string name)
    {
        string n = name.ToLowerInvariant();
        return n.StartsWith("unins")
            || n.StartsWith("uninstall")
            || n.StartsWith("setup")
            || n.StartsWith("update")
            || n.StartsWith("vc_redist")
            || n.StartsWith("helper");
    }

    private static string NormaliseId(string s)
        => s.ToLowerInvariant()
            .Replace(" ", "_")
            .Replace("(", "")
            .Replace(")", "")
            .Replace("/", "_")
            .Replace("\\", "_");

    private static string FormatInstallDate(string raw)
    {
        // Registry format: YYYYMMDD
        if (raw.Length == 8 &&
            int.TryParse(raw[..4], out int y) &&
            int.TryParse(raw[4..6], out int m) &&
            int.TryParse(raw[6..8], out int d))
        {
            try { return new DateTime(y, m, d).ToString("yyyy-MM-dd"); }
            catch { }
        }
        return raw;
    }

    private static string FormatVersion(Windows.ApplicationModel.PackageVersion v)
        => $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
}
