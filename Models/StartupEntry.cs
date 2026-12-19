namespace TyxovTools.Models;

/// <summary>Where a startup item is registered.</summary>
public enum StartupLocation
{
    /// <summary>A value under a Windows "...\CurrentVersion\Run" key.</summary>
    RegistryRun,

    /// <summary>A file in a Windows Startup folder.</summary>
    StartupFolder,
}

/// <summary>Whether the item applies to the current user or all users (needs admin to change).</summary>
public enum StartupScope
{
    CurrentUser,
    LocalMachine,
}

/// <summary>
/// One program that Windows launches at sign-in, as found in the Run keys or a
/// Startup folder. <see cref="Enabled"/> reflects Tyxov Tools' own record: an item
/// that is present is enabled, an item that was disabled here is kept in a backup
/// and reported once so it can be re-enabled.
/// </summary>
public sealed record StartupEntry(
    string Id,
    string Name,
    string Command,
    StartupLocation Location,
    StartupScope Scope,
    string Source,
    bool Enabled,
    bool RequiresAdmin)
{
    public string ScopeDisplay    => Scope == StartupScope.CurrentUser ? "User" : "All users";
    public string LocationDisplay => Location == StartupLocation.RegistryRun ? "Registry" : "Startup folder";
    public string StatusDisplay   => Enabled ? "Enabled" : "Disabled";
}
