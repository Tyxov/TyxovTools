using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using TyxovTools.Models;
using TyxovTools.Services;

namespace TyxovTools.ViewModels;

/// <summary>
/// UI wrapper around AppEntry — formats values for display, adds selection state.
/// </summary>
public class AppEntryViewModel : BaseViewModel
{
    public AppEntry Entry { get; }

    private readonly Dispatcher _dispatcher;

    public AppEntryViewModel(AppEntry entry)
    {
        Entry = entry;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    }

    // ── Icon ─────────────────────────────────────────────────────────────────
    // Resolved lazily the first time a row is displayed, off the UI thread, so
    // the (potentially slow) disk read never blocks scrolling. Rows are
    // virtualised, so only the icons actually on screen are ever extracted.

    private ImageSource? _icon;
    private bool _iconRequested;

    /// <summary>The application's icon, or null until resolved / when none exists.</summary>
    public ImageSource? Icon
    {
        get
        {
            RequestIcon();
            return _icon;
        }
    }

    public bool HasIcon => _icon is not null;

    /// <summary>First alphanumeric character of the name — the fallback tile.</summary>
    public string Initial
    {
        get
        {
            foreach (char c in DisplayName)
                if (char.IsLetterOrDigit(c))
                    return char.ToUpperInvariant(c).ToString();
            return "?";
        }
    }

    private void RequestIcon()
    {
        if (_iconRequested) return;
        _iconRequested = true;

        string path = Entry.IconPath;
        if (string.IsNullOrWhiteSpace(path)) return;

        _ = Task.Run(() =>
        {
            var icon = AppIconService.Load(path);
            if (icon is null) return;

            _dispatcher.BeginInvoke(() =>
            {
                _icon = icon;
                OnPropertyChanged(nameof(Icon));
                OnPropertyChanged(nameof(HasIcon));
            });
        });
    }

    // ── Forwarded identity ───────────────────────────────────────────────────
    public string DisplayName   => Entry.DisplayName;
    public string Publisher     => string.IsNullOrWhiteSpace(Entry.Publisher) ? "Unknown publisher" : Entry.Publisher;
    public string Version       => string.IsNullOrWhiteSpace(Entry.Version)   ? "—" : Entry.Version;
    public string InstallDate   => string.IsNullOrWhiteSpace(Entry.InstallDate) ? "—" : Entry.InstallDate;
    public string EstimatedSize
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Entry.EstimatedSizeMb)) return "Unknown";
            if (long.TryParse(Entry.EstimatedSizeMb, out long kb) && kb > 0)
            {
                string formatted = kb >= 1024
                    ? $"{kb / 1024.0:F1} MB (app-reported)"
                    : $"{kb} KB (app-reported)";
                return formatted;
            }
            return "Unknown";
        }
    }
    public string InstallLocation => string.IsNullOrWhiteSpace(Entry.InstallLocation) ? "—" : Entry.InstallLocation;

    /// <summary>Raw app-reported size in KB (0 when unknown) — used for numeric sorting.</summary>
    public long EstimatedSizeKb =>
        long.TryParse(Entry.EstimatedSizeMb, out long kb) && kb > 0 ? kb : 0;

    /// <summary>Install year extracted from a yyyy-MM-dd date, or "Unknown". Used for grouping.</summary>
    public string InstallYear =>
        Entry.InstallDate.Length >= 4 && int.TryParse(Entry.InstallDate[..4], out _)
            ? Entry.InstallDate[..4]
            : "Unknown";

    // ── Type / category labels ───────────────────────────────────────────────
    public string TypeLabel => Entry.Type switch
    {
        AppType.StoreApp => "Microsoft Store",
        _                => "Win32"
    };

    public string CategoryLabel => Entry.Category switch
    {
        AppCategory.Microsoft       => "Microsoft",
        AppCategory.ThirdParty      => "Third-party",
        AppCategory.SystemComponent => "System Component",
        AppCategory.StoreApp        => "Store App",
        _                           => "Unknown"
    };

    // ── Removal status ───────────────────────────────────────────────────────
    public RemovalStatus RemovalStatus => Entry.RemovalStatus;

    public string RemovalStatusLabel => Entry.RemovalStatus switch
    {
        RemovalStatus.Optional                => "Optional",
        RemovalStatus.NotRecommended          => "Not recommended",
        RemovalStatus.ProtectedSystemComponent => "Protected",
        _                                     => "Unknown"
    };

    public string StatusReason => Entry.StatusReason;

    // ── Removal eligibility ──────────────────────────────────────────────────
    public bool CanBeRemoved =>
        Entry.RemovalStatus != RemovalStatus.ProtectedSystemComponent;

    public bool HasUninstallPath =>
        !string.IsNullOrWhiteSpace(Entry.UninstallString) ||
        (Entry.Type == AppType.StoreApp && !string.IsNullOrWhiteSpace(Entry.PackageFullName));

    // ── Uninstall command preview (never executed — display only) ───────────
    public string UninstallPreview
    {
        get
        {
            if (Entry.Type == AppType.StoreApp)
                return string.IsNullOrWhiteSpace(Entry.PackageFullName)
                    ? "(no package name available)"
                    : $"PackageManager.RemovePackageAsync(\"{Entry.PackageFullName}\")";

            if (!string.IsNullOrWhiteSpace(Entry.QuietUninstallString))
                return Entry.QuietUninstallString;
            if (!string.IsNullOrWhiteSpace(Entry.UninstallString))
                return Entry.UninstallString;
            return "(no uninstall command available)";
        }
    }

    // ── Selection state ──────────────────────────────────────────────────────
    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
    }
}
