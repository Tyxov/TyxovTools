using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using TyxovTools.Models;

namespace TyxovTools.Services;

/// <summary>
/// System Cleaner: scans and removes a fixed set of cache/temp categories.
///
/// Safety model — nothing here runs on its own:
///   - <see cref="Scan"/> is read-only and safe to call at any time.
///   - <see cref="Clean"/> only ever touches the predefined category roots, never
///     the root folders themselves, never the registry, and never Windows
///     components. Junctions and symbolic links are never followed.
///   - Locked files are released through <see cref="LockedFileService"/> when a
///     clean is asked to force them: the Restart Manager names the holder, a
///     holder that is safe to close is closed, and anything that still will not
///     budge is queued for removal at the next restart. Only the categories
///     below — temporary files, caches and the Recycle Bin — are ever forced, and
///     a clean that was not asked to force them still skips and reports instead.
///   - Categories marked <see cref="CleanCategory.RequiresAdmin"/> refuse to run
///     unless the process is elevated.
///   - Every clean is appended to a log.
///
/// The Recycle Bin is emptied through the Windows Shell API first, and only then
/// mopped up file by file for whatever the Shell left behind.
/// </summary>
public class SystemCleanerService
{
    private const string ThumbnailsId   = "thumbnails";
    private const string RecycleBinId   = "recycle-bin";
    private const string UserTempId     = "user-temp";
    private const string BrowserCacheId = "browser-cache";
    private const string WindowsTempId  = "windows-temp";
    private const string UpdateCacheId  = "update-cache";
    private const string DeliveryOptId  = "delivery-optimization";

    // SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND
    private const uint SherbFlags = 0x1 | 0x2 | 0x4;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    private readonly string _dataDir;
    private readonly object _gate = new();

    public SystemCleanerService(string? dataDirectory = null)
    {
        _dataDir = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TyxovTools");
    }

    public string LogFilePath => Path.Combine(_dataDir, "cleaner.log");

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

    /// <summary>True when this category may be cleaned right now.</summary>
    public static bool CanClean(CleanCategory category) => !category.RequiresAdmin || IsElevated;

    // ═════════════════════════════════════════════════════════════════════════
    // Categories
    // ═════════════════════════════════════════════════════════════════════════

    public static IReadOnlyList<CleanCategory> Categories { get; } = new[]
    {
        new CleanCategory(UserTempId,
            "Temporary files",
            "Left-over files in your %TEMP% folder, produced by installers and applications.",
            RequiresAdmin: false),

        new CleanCategory(ThumbnailsId,
            "Thumbnail & icon cache",
            "Explorer's cached thumbnails and icons. Windows rebuilds them automatically when needed.",
            RequiresAdmin: false),

        new CleanCategory(BrowserCacheId,
            "Browser caches",
            "Cache folders of Edge, Chrome and Firefox only. History, cookies, passwords and bookmarks are left untouched.",
            RequiresAdmin: false),

        new CleanCategory(RecycleBinId,
            "Recycle Bin",
            "Permanently removes everything currently in the Recycle Bin. This cannot be undone.",
            RequiresAdmin: false),

        new CleanCategory(WindowsTempId,
            "Windows temporary files",
            "Files in the Windows\\Temp folder. Some are held by the system itself and are removed during the next restart.",
            RequiresAdmin: true),

        new CleanCategory(UpdateCacheId,
            "Windows Update cache",
            "Update files already downloaded and installed, under SoftwareDistribution\\Download.",
            RequiresAdmin: true),

        new CleanCategory(DeliveryOptId,
            "Delivery Optimization files",
            "Cached update and Store content Windows shares with other PCs.",
            RequiresAdmin: true),
    };

    // ═════════════════════════════════════════════════════════════════════════
    // Scan (read-only)
    // ═════════════════════════════════════════════════════════════════════════

    public CleanScanResult Scan(CleanCategory category)
        => ScanRoots(category, ResolveRoots(category.Id), ResolveFilter(category.Id));

    // ═════════════════════════════════════════════════════════════════════════
    // Clean
    // ═════════════════════════════════════════════════════════════════════════

    /// <param name="category">Which predefined category to clean.</param>
    /// <param name="force">
    /// When true, files that another process is holding are released and removed
    /// instead of being skipped. When false the previous behaviour stands: locked
    /// items are left alone and reported.
    /// </param>
    public CleanOutcome Clean(CleanCategory category, bool force = false)
    {
        if (!CanClean(category))
        {
            const string refused = "Cleaning this category requires running Tyxov Tools as administrator.";
            Log(category, "REFUSED", refused);
            return new CleanOutcome(category, 0, 0, 0, Succeeded: false, Error: refused);
        }

        var trace = new List<string>();

        try
        {
            var outcome = category.Id == RecycleBinId
                ? EmptyRecycleBin(category, force, trace.Add)
                : CleanRoots(category, ResolveRoots(category.Id), ResolveFilter(category.Id), force, trace.Add);

            Log(category, outcome.Succeeded ? "CLEANED" : "FAILED",
                $"{outcome.FilesDeleted} file(s), {outcome.BytesFreed} bytes, {outcome.Skipped} skipped" +
                (outcome.LockedReleased > 0 ? $", {outcome.LockedReleased} lock(s) released" : string.Empty) +
                (outcome.ScheduledForReboot > 0 ? $", {outcome.ScheduledForReboot} queued for the next restart" : string.Empty) +
                (outcome.Error is null ? string.Empty : $" | {outcome.Error}"));

            // One line per lock that needed work, so the log explains what was
            // interrupted rather than only how many files went.
            foreach (string line in trace)
                Log(category, "LOCK", line);

            return outcome;
        }
        catch (Exception ex)
        {
            Log(category, "FAILED", ex.Message);
            return new CleanOutcome(category, 0, 0, 0, Succeeded: false, Error: ex.Message);
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Directory scan / clean (testable core)
    // ═════════════════════════════════════════════════════════════════════════

    internal static CleanScanResult ScanRoots(
        CleanCategory category, IReadOnlyList<string> roots, Func<string, bool>? filter = null)
    {
        long bytes = 0;
        int  count = 0, skipped = 0;
        bool available = false;

        foreach (string root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            available = true;

            foreach (string file in EnumerateFilesSafe(root, filter))
            {
                try { bytes += new FileInfo(file).Length; count++; }
                catch { skipped++; }
            }
        }

        return new CleanScanResult(category, bytes, count, skipped, available);
    }

    internal static CleanOutcome CleanRoots(
        CleanCategory category, IReadOnlyList<string> roots, Func<string, bool>? filter = null,
        bool force = false, Action<string>? trace = null)
    {
        long freed = 0;
        int  deleted = 0, skipped = 0, released = 0, queued = 0;

        foreach (string root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;

            foreach (string file in EnumerateFilesSafe(root, filter))
            {
                long size = 0;
                try { size = new FileInfo(file).Length; } catch { /* size unknown */ }

                if (!force)
                {
                    // Conservative path: a file another process holds is left
                    // where it is and counted as skipped.
                    if (LockedFileService.TryPlainDelete(file)) { freed += size; deleted++; }
                    else                                       { skipped++; }
                    continue;
                }

                var result = LockedFileService.Delete(file, trace);

                switch (result.Status)
                {
                    case DeleteStatus.Deleted:
                        freed += size; deleted++;
                        break;

                    case DeleteStatus.ReleasedThenDeleted:
                        freed += size; deleted++; released++;
                        break;

                    case DeleteStatus.ScheduledForReboot:
                        // Still on disk until the machine restarts, so it is not
                        // counted as freed space — only as work that was queued.
                        queued++;
                        break;

                    default:
                        skipped++;
                        break;
                }
            }
        }

        // A category is only a clean success when nothing was left behind.
        // Skipped files (locked / in use) surface as a partial failure instead
        // of the previous always-true result that hid leftover files.
        string? error = skipped > 0
            ? (force
                ? $"{skipped} item(s) could not be removed even after their locks were released"
                : $"{skipped} item(s) skipped — in use or locked")
            : null;

        return new CleanOutcome(category, freed, deleted, skipped, Succeeded: skipped == 0, Error: error,
            LockedReleased: released, ScheduledForReboot: queued);
    }

    /// <summary>Enumerates files under a root, never descending into junctions or symlinks.</summary>
    internal static IEnumerable<string> EnumerateFilesSafe(string root, Func<string, bool>? filter)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) yield break;

        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            string dir = stack.Pop();

            string[] files;
            try { files = Directory.GetFiles(dir); }
            catch { files = Array.Empty<string>(); }

            foreach (string file in files)
            {
                if (filter is not null && !filter(file)) continue;
                if (IsReparsePoint(file)) continue;
                yield return file;
            }

            string[] subdirs;
            try { subdirs = Directory.GetDirectories(dir); }
            catch { subdirs = Array.Empty<string>(); }

            foreach (string sub in subdirs)
            {
                if (IsReparsePoint(sub)) continue;   // never follow junctions / symlinks
                stack.Push(sub);
            }
        }
    }

    private static bool IsReparsePoint(string path)
    {
        // Fail closed: if the attributes cannot be read we cannot prove this is
        // not a junction / symlink, so treat it as one and never descend.
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Recycle Bin (Windows Shell API)
    // ═════════════════════════════════════════════════════════════════════════

    private CleanOutcome EmptyRecycleBin(CleanCategory category, bool force, Action<string>? trace)
    {
        var roots = RecycleBinRoots();
        var scan  = ScanRoots(category, roots);

        int  hr      = SHEmptyRecycleBin(IntPtr.Zero, null, SherbFlags);
        bool shellOk = hr == 0;

        // The Shell empties the bin, but it does not insist: a file whose owner
        // still has it open is left where it is. Whatever survives the Shell call
        // is mopped up one file at a time, so the category really does end empty
        // instead of reporting the leftovers as unreachable.
        var mop = CleanRoots(category, roots, null, force, trace);

        string? error = !shellOk
            ? $"The Recycle Bin could not be emptied through the Shell (0x{hr:X8})." +
              (mop.Error is null ? string.Empty : $" {mop.Error}")
            : mop.Error;

        return new CleanOutcome(
            category,
            // scan runs before the Shell call, so its totals already include the
            // leftovers the mop-up went on to remove.
            shellOk ? scan.Bytes : mop.BytesFreed,
            shellOk ? scan.FileCount : mop.FilesDeleted,
            mop.Skipped,
            Succeeded: shellOk && mop.Skipped == 0,
            Error: error,
            LockedReleased: mop.LockedReleased,
            ScheduledForReboot: mop.ScheduledForReboot);
    }

    private static IReadOnlyList<string> RecycleBinRoots()
    {
        var roots = new List<string>();

        string? sid = null;
        try { sid = WindowsIdentity.GetCurrent().User?.Value; } catch { /* ignore */ }
        if (string.IsNullOrEmpty(sid)) return roots;

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                string path = Path.Combine(drive.RootDirectory.FullName, "$Recycle.Bin", sid);
                if (Directory.Exists(path)) roots.Add(path);
            }
            catch { /* skip this drive */ }
        }

        return roots;
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Path resolution
    // ═════════════════════════════════════════════════════════════════════════

    private static IReadOnlyList<string> ResolveRoots(string id) => id switch
    {
        UserTempId     => new[] { Path.GetTempPath() },
        ThumbnailsId   => new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                              "Microsoft", "Windows", "Explorer") },
        BrowserCacheId => BrowserCacheRoots(),
        RecycleBinId   => RecycleBinRoots(),
        WindowsTempId  => new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp") },
        UpdateCacheId  => new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                                              "SoftwareDistribution", "Download") },
        DeliveryOptId  => new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                                              "SoftwareDistribution", "DeliveryOptimization") },
        _              => Array.Empty<string>(),
    };

    private static Func<string, bool>? ResolveFilter(string id) => id switch
    {
        ThumbnailsId => static file =>
        {
            string name = Path.GetFileName(file);
            bool db = name.EndsWith(".db", StringComparison.OrdinalIgnoreCase);
            return db && (name.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase) ||
                          name.StartsWith("iconcache_",  StringComparison.OrdinalIgnoreCase));
        },
        _ => null,
    };

    private static IReadOnlyList<string> BrowserCacheRoots()
    {
        var    roots = new List<string>();
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        string[] userDataDirs =
        {
            Path.Combine(local, "Microsoft", "Edge",   "User Data"),
            Path.Combine(local, "Google",    "Chrome", "User Data"),
        };
        string[] cacheSubDirs = { "Cache", "Code Cache", "GPUCache" };

        foreach (string userData in userDataDirs)
        {
            if (!Directory.Exists(userData)) continue;

            string[] profiles;
            try { profiles = Directory.GetDirectories(userData); }
            catch { continue; }

            foreach (string profile in profiles)
            {
                string profileName = Path.GetFileName(profile);
                bool isProfile = profileName.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                                 profileName.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase);
                if (!isProfile) continue;

                foreach (string sub in cacheSubDirs)
                {
                    string path = Path.Combine(profile, sub);
                    if (Directory.Exists(path)) roots.Add(path);
                }
            }
        }

        // Firefox keeps cache in a per-profile "cache2" folder.
        string profilesRoot = Path.Combine(local, "Mozilla", "Firefox", "Profiles");
        if (Directory.Exists(profilesRoot))
        {
            try
            {
                foreach (string profile in Directory.GetDirectories(profilesRoot))
                {
                    string path = Path.Combine(profile, "cache2");
                    if (Directory.Exists(path)) roots.Add(path);
                }
            }
            catch { /* ignore */ }
        }

        return roots;
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Formatting / log
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>Human-readable byte size shared by the cleaner UI.</summary>
    public static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes} B" : $"{value:0.##} {units[unit]}";
    }

    private void Log(CleanCategory category, string action, string details)
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            string line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] [{action}] {category.Name} | {details}";
            lock (_gate)
                File.AppendAllText(LogFilePath, line + Environment.NewLine);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemCleanerService] log failed: {ex.Message}");
        }
    }
}
