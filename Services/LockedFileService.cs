using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace TyxovTools.Services;

/// <summary>How a removal attempt ended.</summary>
public enum DeleteStatus
{
    /// <summary>Gone. A plain delete was enough.</summary>
    Deleted,

    /// <summary>Was locked; the applications holding it were closed and it was then removed.</summary>
    ReleasedThenDeleted,

    /// <summary>Still locked, so Windows was told to delete it during the next restart.</summary>
    ScheduledForReboot,

    /// <summary>Still there. <see cref="ForceDeleteResult.Detail"/> says why.</summary>
    Failed,
}

/// <summary>The outcome of one forced removal.</summary>
public sealed record ForceDeleteResult(
    DeleteStatus Status,
    IReadOnlyList<string> ClosedProcesses,
    string Detail);

/// <summary>The result of asking Windows which processes hold a set of files.</summary>
public sealed record FileLock(
    string Path,
    int ProcessId,
    string ProcessName,
    bool IsCritical,
    bool IsRestartable);

/// <summary>
/// Removes files that a plain <see cref="File.Delete"/> cannot, because another
/// process still has them open.
///
/// The escalation ladder, in order, stopping at the first rung that works:
///
///   1. <see cref="File.Delete"/> after clearing read-only/hidden/system bits.
///   2. Ask the Windows Restart Manager who holds the file
///      (<c>RmRegisterResources</c> / <c>RmGetList</c>). The Restart Manager sees
///      handles that Task Manager does not attribute to anything.
///   3. If every holder is safe to close, let the Restart Manager shut those
///      applications down (<c>RmShutdown</c>) — the same mechanism an installer
///      uses when it asks you to close a program — delete the file, then bring
///      the applications back with <c>RmRestart</c>.
///   4. Still locked? Hand the path to <c>MoveFileEx</c> with
///      <c>MOVEFILE_DELAY_UNTIL_REBOOT</c>, so the kernel deletes it before
///      anything gets a chance to lock it again.
///
/// Two deliberate limits:
///
///   - Windows exposes no API that closes another process's handle. The only
///     supported way to release a lock is to stop the process that owns it, so
///     that is what step 3 does. Nothing here pokes at another process's handle
///     table.
///   - Processes the machine cannot survive without (the kernel, the session
///     manager, service hosts, the security stack) are never closed. When one of
///     those holds a file, the removal falls through to the reboot schedule, and
///     the reason is reported rather than hidden.
/// </summary>
public static class LockedFileService
{
    // ═════════════════════════════════════════════════════════════════════════
    // Restart Manager interop
    // ═════════════════════════════════════════════════════════════════════════

    private const int ErrorSuccess   = 0;
    private const int ErrorMoreData  = 234;

    /// <summary>RmForceShutdown — stop the registered applications, do not ask them politely.</summary>
    private const uint RmForceShutdown = 0x1;

    /// <summary>MOVEFILE_DELAY_UNTIL_REBOOT — queue the move for the next boot.</summary>
    private const uint MoveFileDelayUntilReboot = 0x4;

    private const int CchRmMaxAppName   = 255;
    private const int CchRmMaxServiceName = 63;

    private enum RmAppType
    {
        RmUnknownApp  = 0,
        RmMainWindow  = 1,
        RmOtherWindow = 2,
        RmService     = 3,
        RmExplorer    = 4,
        RmConsole     = 5,
        /// <summary>The system marks this one as unkillable. Never touch it.</summary>
        RmCritical    = 1000,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public int DwProcessId;

        // A FILETIME, not a long: the native field is two 32-bit halves, so a
        // 64-bit field would pad the struct out to 16 bytes and shift every
        // field after it. The Restart Manager answers that with garbage.
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public RmUniqueProcess Process;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxAppName + 1)]
        public string AppName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxServiceName + 1)]
        public string ServiceShortName;

        public RmAppType ApplicationType;
        public uint      AppStatus;
        public uint      TsSessionId;

        [MarshalAs(UnmanagedType.Bool)]
        public bool BRestartable;
    }

    private delegate void RmWriteStatusCallback(uint percentComplete);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint sessionHandle, int sessionFlags, string sessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint sessionHandle, uint fileCount, string[]? files,
        uint applicationCount, RmUniqueProcess[]? applications, uint serviceCount, string[]? serviceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint sessionHandle, out uint needed, ref uint count,
        [In, Out] RmProcessInfo[]? affectedApps, ref uint rebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmShutdown(uint sessionHandle, uint actionFlags, RmWriteStatusCallback? status);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmRestart(uint sessionHandle, uint restartFlags, RmWriteStatusCallback? status);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint sessionHandle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existingFile, string? newFile, uint flags);

    // ═════════════════════════════════════════════════════════════════════════
    // Never-close list
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Image names that must never be closed to free a lock. Ending any of these
    /// either takes the machine down or leaves the session unusable, and none of
    /// them is a plausible owner of a temp/cache file the user wants gone. Files
    /// held by one of these fall through to the reboot schedule instead.
    /// </summary>
    private static readonly HashSet<string> NeverClose = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "memcompression", "secure system",
        "smss", "csrss", "wininit", "winlogon", "services", "lsass", "svchost",
        "audiodg", "fontdrvhost", "dwm", "logonui", "wudfhost", "trustedinstaller",
        "msmpeng", "nissrv", "securityhealthservice", "securityhealthsystray",
        "searchindexer", "searchprotocolhost", "searchfilterhost", "wmiprvse",
        // The cleaner must not close itself out from under its own operation.
        "tyxovtools",
    };

    /// <summary>True when this process may be shut down to release its locks.</summary>
    public static bool CanClose(int processId, string processName)
    {
        if (processId <= 0 || processId == Environment.ProcessId) return false;
        if (string.IsNullOrEmpty(processName)) return false;   // unknown owner: leave it alone
        return !NeverClose.Contains(processName);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Detection
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Every process currently holding one of <paramref name="paths"/>, as far as
    /// the Restart Manager can tell. Empty when nothing holds them, or when the
    /// Restart Manager itself is unavailable.
    /// </summary>
    public static IReadOnlyList<FileLock> WhoHolds(IReadOnlyList<string> paths, Action<string>? trace = null)
    {
        var locks = new List<FileLock>();
        var files = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToArray();
        if (files.Length == 0) return locks;

        if (RmStartSession(out uint session, 0, Guid.NewGuid().ToString()) != ErrorSuccess)
        {
            trace?.Invoke("lock detection unavailable (Restart Manager session refused)");
            return locks;
        }

        try
        {
            if (RmRegisterResources(session, (uint)files.Length, files, 0, null, 0, null) != ErrorSuccess)
                return locks;

            uint needed = 0, count = 0, reasons = 0;
            int rv = RmGetList(session, out needed, ref count, null, ref reasons);

            // The first call only reports how many entries are needed.
            if (rv == ErrorMoreData && needed > 0)
            {
                var buffer = new RmProcessInfo[needed];
                count = needed;
                rv = RmGetList(session, out needed, ref count, buffer, ref reasons);
                if (rv == ErrorSuccess) Append(locks, files[0], buffer, (int)count);
            }
        }
        catch (Exception ex)
        {
            trace?.Invoke($"lock detection failed: {ex.Message}");
        }
        finally
        {
            RmEndSession(session);
        }

        return locks;
    }

    private static void Append(List<FileLock> target, string path, RmProcessInfo[] buffer, int count)
    {
        for (int i = 0; i < count && i < buffer.Length; i++)
        {
            var info = buffer[i];
            int pid  = info.Process.DwProcessId;

            target.Add(new FileLock(
                path,
                pid,
                ProcessName(pid),
                IsCritical: info.ApplicationType == RmAppType.RmCritical,
                IsRestartable: info.BRestartable));
        }
    }

    private static string ProcessName(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch
        {
            // Ended between the Restart Manager snapshot and this call.
            return string.Empty;
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Forced removal
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Removes one file, escalating through <see cref="LockedFileService"/>'s
    /// ladder until something works. Never throws: a failure comes back as
    /// <see cref="DeleteStatus.Failed"/> with a reason.
    /// </summary>
    public static ForceDeleteResult Delete(string path, Action<string>? trace = null)
    {
        var closed = new List<string>();

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new ForceDeleteResult(DeleteStatus.Deleted, closed, string.Empty);

        // ── 1. The ordinary case ────────────────────────────────────────────
        if (TryPlainDelete(path)) return new ForceDeleteResult(DeleteStatus.Deleted, closed, string.Empty);

        trace?.Invoke($"locked: {path}");

        // ── 2. Who has it? ──────────────────────────────────────────────────
        var holders = WhoHolds(new[] { path }, trace);
        if (holders.Count == 0)
        {
            // Nothing claims it, yet the delete failed. Usually a residual NTFS
            // lock, an antivirus scan mid-flight, or a handle that is not
            // attributed to a process any more.
            return ScheduleForReboot(path, "no process reported holding it; queued for removal at the next restart", trace);
        }

        foreach (var holder in holders)
            trace?.Invoke($"  held by {holder.ProcessName} (pid {holder.ProcessId})");

        // ── 3. Close the holders, then retry ────────────────────────────────
        var refusals = holders
            .Where(h => h.IsCritical || !CanClose(h.ProcessId, h.ProcessName))
            .ToList();

        if (refusals.Count > 0)
        {
            string names = string.Join(", ", refusals.Select(r => Describe(r)).Distinct());
            return ScheduleForReboot(path, $"held by {names}, which is never closed on your behalf", trace);
        }

        var released = CloseHolders(path, trace);
        closed.AddRange(released);

        if (released.Count > 0 && TryPlainDelete(path))
        {
            trace?.Invoke($"  released by closing {string.Join(", ", released.Distinct())}");
            return new ForceDeleteResult(DeleteStatus.ReleasedThenDeleted, closed, string.Empty);
        }

        if (released.Count == 0 && TryPlainDelete(path))
            return new ForceDeleteResult(DeleteStatus.Deleted, closed, string.Empty);

        // ── 4. Last resort ─────────────────────────────────────────────────
        return ScheduleForReboot(path, "still locked after its holders were closed; queued for removal at the next restart", trace);
    }

    /// <summary>
    /// Shuts the registered applications down so their handles go with them, then
    /// waits briefly for the kernel to actually drop them.
    ///
    /// RmShutdown terminates the processes; RmRestart puts back the ones Windows
    /// marked restartable. Both run inside one Restart Manager session, because
    /// the session is what remembers what was closed.
    /// </summary>
    private static IReadOnlyList<string> CloseHolders(string path, Action<string>? trace)
    {
        var closed = new List<string>();
        var files  = new[] { path };

        if (RmStartSession(out uint session, 0, Guid.NewGuid().ToString()) != ErrorSuccess)
        {
            trace?.Invoke("  could not open a Restart Manager session");
            return closed;
        }

        uint needed = 0, count = 0, reasons = 0;
        try
        {
            if (RmRegisterResources(session, (uint)files.Length, files, 0, null, 0, null) != ErrorSuccess) return closed;
            if (RmGetList(session, out needed, ref count, null, ref reasons) != ErrorMoreData || needed == 0) return closed;

            // Collect the names before the shutdown, while the processes still exist.
            var buffer = new RmProcessInfo[needed];
            count = needed;
            if (RmGetList(session, out needed, ref count, buffer, ref reasons) != ErrorSuccess) return closed;

            for (int i = 0; i < count && i < buffer.Length; i++)
            {
                string name = ProcessName(buffer[i].Process.DwProcessId);
                if (!string.IsNullOrEmpty(name)) closed.Add(name);
            }

            if (RmShutdown(session, RmForceShutdown, null) != ErrorSuccess)
            {
                trace?.Invoke("  the Restart Manager refused to close the holders");
                return new List<string>();
            }

            // Handles are released asynchronously as the processes unwind.
            WaitForRelease(path, TimeSpan.FromSeconds(3));
        }
        catch (Exception ex)
        {
            trace?.Invoke($"  closing holders failed: {ex.Message}");
            return new List<string>();
        }
        finally
        {
            // Whatever was closed goes back up. Ignored when nothing was closed.
            try { RmRestart(session, 0, null); } catch { /* the apps stay down */ }
            RmEndSession(session);
        }

        return closed;
    }

    /// <summary>Polls for the lock to clear, so the delete that follows is not premature.</summary>
    private static void WaitForRelease(string path, TimeSpan timeout)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < timeout)
        {
            if (TryPlainDelete(path)) return;
            Thread.Sleep(80);
        }
    }

    /// <summary>Clears the attributes that make a delete fail, then deletes.</summary>
    internal static bool TryPlainDelete(string path)
    {
        try
        {
            File.Delete(path);
            return !File.Exists(path);
        }
        catch (UnauthorizedAccessException)
        {
            // Read-only / hidden / system are the usual culprits here.
            try
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
                return !File.Exists(path);
            }
            catch { return false; }
        }
        catch { return false; }
    }

    private static ForceDeleteResult ScheduleForReboot(string path, string detail, Action<string>? trace)
    {
        bool queued = false;
        try { queued = MoveFileEx(path, null, MoveFileDelayUntilReboot); }
        catch { queued = false; }

        trace?.Invoke($"  {detail}" + (queued ? " (queued)" : " (could not queue it)"));

        return queued
            ? new ForceDeleteResult(DeleteStatus.ScheduledForReboot, Array.Empty<string>(), detail)
            : new ForceDeleteResult(DeleteStatus.Failed, Array.Empty<string>(), detail);
    }

    private static string Describe(FileLock fileLock)
        => string.IsNullOrEmpty(fileLock.ProcessName) ? $"pid {fileLock.ProcessId}" : fileLock.ProcessName;
}
