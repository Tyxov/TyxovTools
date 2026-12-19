namespace TyxovTools.Models;

/// <summary>
/// Represents a discovered installed application.
/// All fields are read from the system; none are modified during discovery.
/// </summary>
public class AppEntry
{
    // ── Identity ────────────────────────────────────────────────────────────
    public string   Id               { get; init; } = string.Empty;  // unique key
    public string   DisplayName      { get; init; } = string.Empty;
    public string   Publisher        { get; init; } = string.Empty;
    public string   Version          { get; init; } = string.Empty;
    public string   InstallLocation  { get; init; } = string.Empty;

    /// <summary>
    /// Where to read the app's display icon from — a .exe/.dll (icon resource),
    /// a .ico/.png, or an image file. Empty when none could be determined.
    /// Read-only: the icon is only ever read, never written.
    /// </summary>
    public string   IconPath         { get; init; } = string.Empty;

    // ── Type ────────────────────────────────────────────────────────────────
    public AppType      Type         { get; init; } = AppType.Win32;
    public AppCategory  Category     { get; init; } = AppCategory.ThirdParty;
    public RemovalStatus RemovalStatus { get; init; } = RemovalStatus.Optional;

    // ── Removal ─────────────────────────────────────────────────────────────
    /// <summary>Raw uninstall string from registry (Win32 only). Never executed without validation.</summary>
    public string   UninstallString  { get; init; } = string.Empty;

    /// <summary>Quiet uninstall string from registry if present (Win32 only).</summary>
    public string   QuietUninstallString { get; init; } = string.Empty;

    /// <summary>Package family name for Store/MSIX apps.</summary>
    public string   PackageFamilyName { get; init; } = string.Empty;

    /// <summary>Full package name for Store/MSIX apps (used for removal).</summary>
    public string   PackageFullName  { get; init; } = string.Empty;

    // ── Metadata ────────────────────────────────────────────────────────────
    public string   InstallDate      { get; init; } = string.Empty;
    public string   EstimatedSizeMb  { get; init; } = string.Empty;

    /// <summary>Human-readable reason why removal status was assigned.</summary>
    public string   StatusReason     { get; init; } = string.Empty;
}

public enum AppType
{
    Win32,
    StoreApp
}
