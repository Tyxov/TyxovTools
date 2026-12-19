using TyxovTools.Models;

namespace TyxovTools.Services;

/// <summary>
/// Assigns AppCategory and RemovalStatus.
///
/// Rules:
///   1. Windows' own "SystemComponent" registry flag → SystemComponent.
///      This is the same marker Windows uses to hide an entry from its own
///      installed-apps list, so it needs no name heuristics.
///   2. Protected Store package prefixes — exact prefix match.
///   3. Protected Win32 display name substrings — explicit verified list only.
///      OEM utilities are NOT auto-protected; only OS-critical components are.
///   4. "Microsoft Windows" publisher (OS-level packages) → Protected.
///   5. No uninstall path → NotRecommended.
///   6. All remaining apps → Optional, regardless of publisher.
///   7. RecommendedForRemoval is not used in this milestone.
/// </summary>
public static class AppClassificationService
{
    // ── Verified OS-critical Win32 name substrings ───────────────────────────
    // Only components whose removal would break Windows boot, security,
    // networking, or update infrastructure are listed here.
    // Microsoft productivity apps (Office, Teams, Edge browser) are NOT here —
    // they are user-removable and classified Optional.
    private static readonly string[] ProtectedWin32Names =
    [
        // Windows security infrastructure
        "windows defender",
        "microsoft defender",
        "windows security",
        "security health",

        // Core runtimes — removal breaks dependent software
        "microsoft .net",
        ".net runtime",
        ".net desktop runtime",
        ".net framework",
        "asp.net core",
        "windows desktop runtime",
        "redistributable",           // covers every VC++/Intel naming variant
        "microsoft visual c++ 20",   // e.g. "Microsoft Visual C++ 2022 X64"
        "vcredist",

        // Servicing components
        "update health tools",

        // DirectX — OS graphics subsystem
        "directx end-user runtime",
        "directx end-user runtimes",

        // Windows Installer infrastructure
        "windows installer",

        // WebView2 runtime — required by many OS components
        "microsoft edge webview2 runtime",

        // Universal CRT — required by virtually all native apps
        "universal c runtime",
        "microsoft visual c++ runtime",

        // WinRT framework packages (Win32 MSI variants)
        "windows app runtime",
    ];

    // ── Verified protected Store/MSIX package family name prefixes ───────────
    // Only OS-shipped packages that cannot be safely removed by a user.
    private static readonly string[] ProtectedPackagePrefixes =
    [
        // OS shell & infrastructure
        "Microsoft.Windows.",
        "MicrosoftWindows.",
        // Security
        "Microsoft.WindowsDefender",
        "Microsoft.WindowsSecurity",
        "Microsoft.SecHealthUI",
        // Store infrastructure
        "Microsoft.WindowsStore",
        "Microsoft.StorePurchaseApp",
        "Microsoft.Services.Store",
        "Microsoft.DesktopAppInstaller",
        // Runtime frameworks
        "Microsoft.UI.Xaml",
        "Microsoft.VCLibs",
        "Microsoft.NET.Native",
        "Microsoft.WinAppRuntime",
        // Edge (the browser engine, not the app)
        "Microsoft.MicrosoftEdge.Stable",
        "Microsoft.MicrosoftEdge_",
        // Web media / codec infrastructure
        "Microsoft.WebMediaExtensions",
    ];

    // ── OS-level publisher — these are OS components, not apps ───────────────
    private static readonly string[] OsPublishers =
    [
        "microsoft windows",
        "microsoft windows publisher",
    ];

    // ── Microsoft app publisher fragments (for category assignment only) ─────
    private static readonly string[] MicrosoftPublishers =
    [
        "microsoft corporation",
        "microsoft",
    ];

    public static (AppCategory category, RemovalStatus status, string reason)
        Classify(string displayName, string publisher, string uninstallString,
                 string packageFamilyName, AppType appType, bool systemComponent = false)
    {
        string nameLower      = displayName.ToLowerInvariant();
        string publisherLower = publisher.ToLowerInvariant();

        // ── 1. Windows' own component flag ───────────────────────────────────
        // Authoritative: the OS sets this to keep the entry out of its own
        // installed-apps list (runtimes, redistributables, SDK manifests…).
        if (systemComponent)
            return (AppCategory.SystemComponent,
                    RemovalStatus.ProtectedSystemComponent,
                    "OS component — Windows marks this as a system component");

        // ── 2. Store protected prefix ─────────────────────────────────────────
        if (appType == AppType.StoreApp && !string.IsNullOrEmpty(packageFamilyName))
        {
            foreach (var prefix in ProtectedPackagePrefixes)
            {
                if (packageFamilyName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return (AppCategory.SystemComponent,
                            RemovalStatus.ProtectedSystemComponent,
                            $"OS system package (prefix: {prefix})");
            }
        }

        // ── 3. Win32 protected name ───────────────────────────────────────────
        if (appType == AppType.Win32)
        {
            foreach (var fragment in ProtectedWin32Names)
            {
                if (nameLower.Contains(fragment))
                    return (AppCategory.SystemComponent,
                            RemovalStatus.ProtectedSystemComponent,
                            $"OS-critical component (matched: '{fragment}')");
            }
        }

        // ── 4. OS-level publisher → Protected ────────────────────────────────
        foreach (var pub in OsPublishers)
        {
            if (publisherLower.Contains(pub))
                return (AppCategory.SystemComponent,
                        RemovalStatus.ProtectedSystemComponent,
                        "Published by Microsoft Windows OS — system component");
        }

        // ── 5. No uninstall path → NotRecommended ────────────────────────────
        bool hasPath = !string.IsNullOrWhiteSpace(uninstallString) ||
                       (appType == AppType.StoreApp && !string.IsNullOrWhiteSpace(packageFamilyName));
        if (!hasPath)
            return (GetCategory(publisherLower, appType),
                    RemovalStatus.NotRecommended,
                    "No uninstall path registered — use Windows Settings → Apps");

        // ── 6. Everything else → Optional ────────────────────────────────────
        return (GetCategory(publisherLower, appType),
                RemovalStatus.Optional,
                "No protection criteria matched — removable at user discretion");
    }

    private static AppCategory GetCategory(string publisherLower, AppType appType)
    {
        if (appType == AppType.StoreApp) return AppCategory.StoreApp;

        foreach (var pub in MicrosoftPublishers)
            if (publisherLower.Contains(pub))
                return AppCategory.Microsoft;

        return AppCategory.ThirdParty;
    }
}
