using Microsoft.Win32;

namespace TyxovTools.Services;

/// <summary>
/// Adds or removes Tyxov Tools from the per-user "Run" key, so the HUD can come
/// up with the desktop. This is the one place the overlay touches Windows, and
/// only when the person turns the switch on themselves — nothing here runs on
/// its own.
/// </summary>
public static class StartupRegistrationService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName  = "TyxovTools";

    /// <summary>True when this app is already listed to start at sign-in.</summary>
    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string command && command.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Writes or clears the Run entry. Best effort — a locked profile may refuse.</summary>
    public static void Apply(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null) return;

            if (enabled)
            {
                string? exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                    key.SetValue(ValueName, $"\"{exe}\"", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // The switch simply will not stick; the rest of the deck is unaffected.
        }
    }
}
