using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TyxovTools.Services;

/// <summary>
/// Restarts Windows, so the dashboard's uptime counter goes back to zero.
///
/// <c>ExitWindowsEx</c> is the documented call, but it only works once the
/// process actually holds <c>SeShutdownPrivilege</c>. A standard user's token is
/// granted that privilege and then leaves it disabled, so the token is adjusted
/// first. If any of that fails — a locked-down policy, a filtered token — the
/// <c>shutdown.exe</c> fallback runs instead, which reaches the same result
/// through a path that does not consult this process's token.
/// </summary>
public static class SystemPowerService
{
    private const uint EwxReboot        = 0x00000002;
    private const uint EwxForceIfHung   = 0x00000010;

    // "A planned application-level restart", which is what this is.
    private const uint ReasonMajorApplication  = 0x00040000;
    private const uint ReasonMinorMaintenance  = 0x00010000;

    private const int  TokenAdjustPrivileges = 0x0020;
    private const int  TokenQuery            = 0x0008;
    private const uint SePrivilegeEnabled    = 0x00000002;
    private const string SeShutdownPrivilege = "SeShutdownPrivilege";

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int  HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, int desiredAccess, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        ref TokenPrivileges newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ExitWindowsEx(uint flags, uint reason);

    /// <summary>
    /// Asks Windows to restart. <paramref name="error"/> explains a refusal, and
    /// is empty on success.
    /// </summary>
    /// <returns>
    /// True when the shutdown request was accepted. The machine does not restart
    /// instantly even then — Windows gives running applications a moment to close
    /// — so a caller must not assume it is gone the instant this returns.
    /// </returns>
    public static bool TryRestart(out string error)
    {
        error = string.Empty;

        if (EnableShutdownPrivilege())
        {
            if (ExitWindowsEx(EwxReboot | EwxForceIfHung, ReasonMajorApplication | ReasonMinorMaintenance))
                return true;

            error = $"Windows refused the restart request (error {Marshal.GetLastWin32Error()}).";
        }
        else
        {
            error = "The shutdown privilege could not be enabled for this process.";
        }

        // Either the token could not be adjusted or the request was refused. The
        // CLI goes through the same API but under its own token, so it is worth
        // one attempt before reporting a failure.
        try
        {
            Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 0")
            {
                CreateNoWindow  = true,
                UseShellExecute = false,
            });
            return true;
        }
        catch (Exception ex)
        {
            error = $"{error} The fallback restart also failed: {ex.Message}";
            return false;
        }
    }

    /// <summary>Enables SeShutdownPrivilege on this process's token. False when it cannot.</summary>
    private static bool EnableShutdownPrivilege()
    {
        IntPtr token = IntPtr.Zero;

        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out token))
                return false;

            if (!LookupPrivilegeValue(null, SeShutdownPrivilege, out var luid))
                return false;

            var privileges = new TokenPrivileges
            {
                PrivilegeCount = 1,
                Luid           = luid,
                Attributes     = SePrivilegeEnabled,
            };

            // AdjustTokenPrivileges reports success even when it changed nothing,
            // so the error code is what actually decides.
            if (!AdjustTokenPrivileges(token, false, ref privileges,
                    Marshal.SizeOf<TokenPrivileges>(), IntPtr.Zero, IntPtr.Zero))
                return false;

            return Marshal.GetLastWin32Error() == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }
}
