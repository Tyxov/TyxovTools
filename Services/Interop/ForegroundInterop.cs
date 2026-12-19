using System.Runtime.InteropServices;

namespace TyxovTools.Services.Interop;

/// <summary>
/// Native helpers for reading the current foreground window and user idle time.
/// Used by <see cref="WellbeingService"/> to measure screen usage.
///
/// Every call fails safe: a missing DLL, an unsupported entry point, or any other
/// failure reports "unknown" (0) rather than throwing, so the sampling timer can
/// never crash the app.
/// </summary>
internal static class ForegroundInterop
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll", SetLastError = false)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = false)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = false)]
    private static extern bool GetLastInputInfo(ref LastInputInfo plii);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    /// <summary>Process id that owns the foreground window, or 0 when unknown.</summary>
    internal static uint GetForegroundProcessId()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return 0;

            GetWindowThreadProcessId(hwnd, out uint pid);
            return pid;
        }
        catch (DllNotFoundException)        { return 0; }
        catch (EntryPointNotFoundException) { return 0; }
        catch                                { return 0; }
    }

    /// <summary>Milliseconds since the last keyboard / mouse input, or 0 when unknown.</summary>
    internal static uint GetIdleMilliseconds()
    {
        try
        {
            var info = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (!GetLastInputInfo(ref info)) return 0;

            return unchecked((uint)Environment.TickCount - info.dwTime);
        }
        catch (DllNotFoundException)        { return 0; }
        catch (EntryPointNotFoundException) { return 0; }
        catch                                { return 0; }
    }

    private const int SW_RESTORE = 9;

    /// <summary>
    /// Bring a window to the foreground, restoring it first if it is minimized.
    /// Best-effort: returns false on any failure.
    /// </summary>
    internal static bool BringToForeground(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return false;
        try
        {
            ShowWindow(hWnd, SW_RESTORE);
            return SetForegroundWindow(hWnd);
        }
        catch
        {
            return false;
        }
    }
}
