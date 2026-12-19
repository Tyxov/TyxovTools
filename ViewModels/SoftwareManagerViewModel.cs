using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using System.Windows.Input;
using TyxovTools.Models;
using TyxovTools.Services;

namespace TyxovTools.ViewModels;

/// <summary>
/// Software Manager — the single place installed applications are listed. It is
/// the union of the old read-only inventory and the old Debloater: the same
/// validated <see cref="AppRemovalService"/> flow (explicit confirmation + log)
/// for removal, plus search, category chips, type filter, sorting, grouping,
/// export and the storage-by-category breakdown. No system modification happens
/// unless the user explicitly requests a removal.
/// </summary>
public class SoftwareManagerViewModel : BaseViewModel
{
    // ── Services ─────────────────────────────────────────────────────────────
    private readonly AppDiscoveryService _discovery = new();
    private readonly RemovalLogService   _log       = new();
    private readonly AppRemovalService   _removal;

    // ── Data ─────────────────────────────────────────────────────────────────
    private readonly ObservableCollection<AppEntryViewModel> _allApps = new();
    public ICollectionView AppsView { get; }

    /// <summary>Per-category storage roll-up for the overview chart.</summary>
    public ObservableCollection<CategorySizeEntry> CategorySizes { get; } = new();

    // ── State ────────────────────────────────────────────────────────────────
    private bool   _isLoading     = true;
    private bool   _hasError      = false;
    private string _errorMessage  = string.Empty;
    private string _statusMessage = "Loading installed applications…";
    private string _searchText    = string.Empty;
    private string _typeFilter    = "All";
    private string _groupMode     = "None";
    private string _sortMode      = "Name";
    private string _activeFilter  = "All";
    private bool   _showSystemComponents = false;
    private AppEntryViewModel? _selectedApp;

    // ── Removal confirmation state ───────────────────────────────────────────
    private bool   _showConfirmPanel = false;
    private string _confirmAppName   = string.Empty;
    private string _confirmCommand   = string.Empty;
    private string _confirmWarning   = string.Empty;
    private AppRemovalService.ValidationResult? _pendingValidation;
    private AppEntry? _pendingApp;

    // ── Removal result state ─────────────────────────────────────────────────
    private bool   _showResultPanel   = false;
    private bool   _lastResultOk      = false;
    private string _lastResultMessage = string.Empty;

    private CancellationTokenSource? _cts;

    // ── Option lists (for combo boxes) ───────────────────────────────────────
    public IReadOnlyList<string> TypeFilters { get; } = ["All", "Win32", "Microsoft Store"];
    public IReadOnlyList<string> SortOptions { get; } = ["Name", "Publisher", "Type", "Install date", "Size"];
    public IReadOnlyList<string> GroupOptions { get; } = ["None", "Type", "Publisher", "Category", "Install year"];

    /// <summary>Category chips, shown as a row of buttons above the filter card.</summary>
    public IReadOnlyList<string> Filters { get; } =
        ["All", "Microsoft", "Third-party", "Store App", "System Component"];

    // ── Properties ───────────────────────────────────────────────────────────
    public bool   IsLoading     { get => _isLoading;     private set => SetField(ref _isLoading, value); }
    public bool   HasError      { get => _hasError;      private set => SetField(ref _hasError, value); }
    public string ErrorMessage  { get => _errorMessage;  private set => SetField(ref _errorMessage, value); }
    public string StatusMessage { get => _statusMessage; set => SetField(ref _statusMessage, value); }

    public string SearchText
    {
        get => _searchText;
        set { SetField(ref _searchText, value); RefreshView(); }
    }

    public string TypeFilter
    {
        get => _typeFilter;
        set { SetField(ref _typeFilter, value); RefreshView(); }
    }

    /// <summary>The active category chip. Kept out of the storage chart, which
    /// always describes the whole visible set rather than one slice of it.</summary>
    public string ActiveFilter
    {
        get => _activeFilter;
        set { SetField(ref _activeFilter, value); RefreshView(); }
    }

    public string GroupMode
    {
        get => _groupMode;
        set
        {
            SetField(ref _groupMode, value);
            ApplyGroup();
            OnPropertyChanged(nameof(IsGrouped));
        }
    }

    public string SortMode
    {
        get => _sortMode;
        set { SetField(ref _sortMode, value); ApplySort(); }
    }

    public bool IsGrouped => _groupMode != "None";

    /// <summary>
    /// Whether runtime/redistributable OS components are listed. Off by default:
    /// those entries carry no user-facing icon and would swamp the app list.
    /// </summary>
    public bool ShowSystemComponents
    {
        get => _showSystemComponents;
        set { SetField(ref _showSystemComponents, value); RefreshView(); }
    }

    public AppEntryViewModel? SelectedApp
    {
        get => _selectedApp;
        set
        {
            SetField(ref _selectedApp, value);
            OnPropertyChanged(nameof(HasSelection));
            ShowConfirmPanel = false;
            ShowResultPanel  = false;
        }
    }

    public bool HasSelection => _selectedApp != null;
    public bool HasApps      => _allApps.Count > 0;

    public int TotalCount => _allApps.Count;

    public int FilteredCount
    {
        get
        {
            int n = 0;
            foreach (var a in _allApps)
                if (MatchesFilter(a)) n++;
            return n;
        }
    }

    public string Summary
    {
        get
        {
            long kb = 0;
            int  n  = 0;
            foreach (var a in _allApps)
            {
                if (!MatchesFilter(a)) continue;
                n++;
                kb += a.EstimatedSizeKb;
            }
            string size = kb > 0
                ? AppInventoryExportService.FormatSizeKb(kb) + " (app-reported)"
                : "no size data";
            return $"{n} applications installed · {size}";
        }
    }

    /// <summary>Installer-reported total for everything the chart covers.</summary>
    public string TotalDiscoveredSizeMb
    {
        get
        {
            double total = CategorySizes.Sum(e => e.TotalMb);
            if (total <= 0) return "Size data unavailable";
            return total >= 1024
                ? $"{total / 1024.0:F1} GB (app-reported)"
                : $"{total:F0} MB (app-reported)";
        }
    }

    // ── Confirmation panel ───────────────────────────────────────────────────
    public bool   ShowConfirmPanel { get => _showConfirmPanel; private set => SetField(ref _showConfirmPanel, value); }
    public string ConfirmAppName   { get => _confirmAppName;   private set => SetField(ref _confirmAppName,   value); }
    public string ConfirmCommand   { get => _confirmCommand;   private set => SetField(ref _confirmCommand,   value); }
    public string ConfirmWarning   { get => _confirmWarning;   private set => SetField(ref _confirmWarning,   value); }

    // ── Result panel ─────────────────────────────────────────────────────────
    public bool   ShowResultPanel   { get => _showResultPanel;   private set => SetField(ref _showResultPanel,   value); }
    public bool   LastResultOk      { get => _lastResultOk;      private set => SetField(ref _lastResultOk,      value); }
    public string LastResultMessage { get => _lastResultMessage; private set => SetField(ref _lastResultMessage, value); }

    // ── Commands ─────────────────────────────────────────────────────────────
    public ICommand RefreshCommand        { get; }
    public ICommand CancelScanCommand     { get; }
    public ICommand ExportCsvCommand      { get; }
    public ICommand ExportJsonCommand     { get; }
    public ICommand RequestRemovalCommand { get; }
    public ICommand ConfirmRemovalCommand { get; }
    public ICommand CancelRemovalCommand  { get; }
    public ICommand DismissResultCommand  { get; }
    public ICommand ClearFiltersCommand   { get; }
    public ICommand SetFilterCommand      { get; }

    public SoftwareManagerViewModel()
    {
        _removal = new AppRemovalService(_log);

        AppsView = CollectionViewSource.GetDefaultView(_allApps);
        AppsView.Filter = MatchesFilter;
        ApplySort();
        ApplyGroup();

        RefreshCommand        = new RelayCommand<object>(_ => _ = LoadAsync());
        CancelScanCommand     = new RelayCommand<object>(_ => _cts?.Cancel());
        ExportCsvCommand      = new RelayCommand<object>(_ => Export(ExportFormat.Csv));
        ExportJsonCommand     = new RelayCommand<object>(_ => Export(ExportFormat.Json));
        RequestRemovalCommand = new RelayCommand<object>(_ => RequestRemoval(),
                                    _ => SelectedApp?.CanBeRemoved == true);
        ConfirmRemovalCommand = new RelayCommand<object>(_ => _ = ExecuteRemovalAsync());
        CancelRemovalCommand  = new RelayCommand<object>(_ => CancelRemoval());
        DismissResultCommand  = new RelayCommand<object>(_ => ShowResultPanel = false);
        ClearFiltersCommand   = new RelayCommand<object>(_ =>
        {
            SearchText   = string.Empty;
            TypeFilter   = "All";
            ActiveFilter = "All";
        });
        SetFilterCommand      = new RelayCommand<string>(f => { if (f != null) ActiveFilter = f; });

        if (SettingsService.Current.AutoScanEnabled("SoftwareManager"))
            _ = LoadAsync();
        else
            StatusMessage = "Automatic scan is off — press Refresh to list installed applications.";
    }

    // ── Load ─────────────────────────────────────────────────────────────────
    private async Task LoadAsync()
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        IsLoading     = true;
        HasError      = false;
        ErrorMessage  = string.Empty;
        StatusMessage = "Scanning…";
        ShowConfirmPanel = false;
        ShowResultPanel  = false;
        SelectedApp      = null;

        try
        {
            var progress = new Progress<string>(msg => StatusMessage = msg);
            var apps = await _discovery.DiscoverAsync(progress, ct);

            _allApps.Clear();
            foreach (var app in apps)
                _allApps.Add(new AppEntryViewModel(app));

            RefreshView();
            OnPropertyChanged(nameof(HasApps));
            OnPropertyChanged(nameof(TotalCount));
            OnPropertyChanged(nameof(Summary));
            StatusMessage = $"Found {_allApps.Count} applications.";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Scan cancelled.";
        }
        catch (Exception ex)
        {
            HasError      = true;
            ErrorMessage  = ex.Message;
            StatusMessage = "Scan failed — see error above.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    // ── View (filter / sort / group) ─────────────────────────────────────────
    private void RefreshView()
    {
        AppsView.Refresh();

        // Drop a selection that the current filter just hid.
        if (_selectedApp is not null && !MatchesFilter(_selectedApp))
            SelectedApp = null;

        OnPropertyChanged(nameof(FilteredCount));
        OnPropertyChanged(nameof(Summary));
        ComputeCategorySizes();
    }

    private bool MatchesFilter(object o)
    {
        if (o is not AppEntryViewModel vm) return false;
        return MatchesVisibility(vm) && MatchesType(vm) && MatchesSearch(vm) && MatchesCategory(vm);
    }

    /// <summary>
    /// OS components (runtimes, redistributables, SDK manifests…) are hidden
    /// unless the user asks for them — they have no user-facing icon and would
    /// otherwise dominate the list.
    /// </summary>
    private bool MatchesVisibility(AppEntryViewModel vm)
        => _showSystemComponents || vm.Entry.Category != AppCategory.SystemComponent;

    private bool MatchesType(AppEntryViewModel vm) => _typeFilter switch
    {
        "Win32"           => vm.Entry.Type == AppType.Win32,
        "Microsoft Store" => vm.Entry.Type == AppType.StoreApp,
        _                 => true
    };

    private bool MatchesCategory(AppEntryViewModel vm) => _activeFilter switch
    {
        "Microsoft"        => vm.Entry.Category == AppCategory.Microsoft,
        "Third-party"      => vm.Entry.Category == AppCategory.ThirdParty,
        "Store App"        => vm.Entry.Category == AppCategory.StoreApp,
        "System Component" => vm.Entry.Category == AppCategory.SystemComponent,
        _                  => true
    };

    private bool MatchesSearch(AppEntryViewModel vm)
    {
        string search = _searchText.Trim();
        if (search.Length == 0) return true;
        return vm.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase)
            || vm.Publisher.Contains(search,   StringComparison.OrdinalIgnoreCase)
            || vm.InstallLocation.Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    private void ApplySort()
    {
        using (AppsView.DeferRefresh())
        {
            AppsView.SortDescriptions.Clear();
            AppsView.SortDescriptions.Add(_sortMode switch
            {
                "Publisher"    => new SortDescription("Publisher",       ListSortDirection.Ascending),
                "Type"         => new SortDescription("TypeLabel",       ListSortDirection.Ascending),
                "Install date" => new SortDescription("InstallDate",     ListSortDirection.Descending),
                "Size"         => new SortDescription("EstimatedSizeKb", ListSortDirection.Descending),
                _              => new SortDescription("DisplayName",     ListSortDirection.Ascending),
            });
        }
    }

    private void ApplyGroup()
    {
        using (AppsView.DeferRefresh())
        {
            AppsView.GroupDescriptions.Clear();
            switch (_groupMode)
            {
                case "Type":         AppsView.GroupDescriptions.Add(new PropertyGroupDescription("TypeLabel"));     break;
                case "Publisher":    AppsView.GroupDescriptions.Add(new PropertyGroupDescription("Publisher"));     break;
                case "Category":     AppsView.GroupDescriptions.Add(new PropertyGroupDescription("CategoryLabel")); break;
                case "Install year": AppsView.GroupDescriptions.Add(new PropertyGroupDescription("InstallYear"));   break;
            }
        }
    }

    // ── Storage stats ────────────────────────────────────────────────────────
    /// <summary>
    /// Rebuilds the per-category roll-up behind the overview chart. The category
    /// chip is deliberately ignored: picking "Microsoft" should still show the
    /// whole machine's breakdown, otherwise the chart collapses to one slice.
    /// </summary>
    private void ComputeCategorySizes()
    {
        // AppEntryViewModel.EstimatedSizeKb exposes the raw installer-reported KB
        // value; EstimatedSize is a formatted display string ("1.2 MB
        // (app-reported)") and cannot be parsed back to a number.
        var groups = _allApps
            .Where(a => MatchesVisibility(a) && MatchesType(a) && MatchesSearch(a))
            .GroupBy(a => a.CategoryLabel)
            .Select(g =>
            {
                double total = g.Sum(a => a.EstimatedSizeKb / 1024.0); // KB → MB
                return new CategorySizeEntry(g.Key, g.Count(), total);
            })
            .OrderByDescending(e => e.TotalMb)
            .ToList();

        double grandTotal = groups.Sum(e => e.TotalMb);

        CategorySizes.Clear();
        for (int i = 0; i < groups.Count; i++)
            CategorySizes.Add(groups[i] with { GrandTotalMb = grandTotal, ColorIndex = i });

        OnPropertyChanged(nameof(TotalDiscoveredSizeMb));
    }

    // ── Export ───────────────────────────────────────────────────────────────
    private enum ExportFormat { Csv, Json }

    private void Export(ExportFormat format)
    {
        var rows = _allApps.Where(MatchesFilter).Select(a => a.Entry).ToList();
        if (rows.Count == 0)
        {
            StatusMessage = "Nothing to export — the current list is empty.";
            return;
        }

        string ext  = format == ExportFormat.Csv ? "csv" : "json";
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName        = $"tyxov-software-inventory.{ext}",
            DefaultExt      = ext,
            Filter          = format == ExportFormat.Csv
                                ? "CSV file (*.csv)|*.csv"
                                : "JSON file (*.json)|*.json",
            AddExtension    = true,
            OverwritePrompt = true,
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            string content = format == ExportFormat.Csv
                ? AppInventoryExportService.ToCsv(rows)
                : AppInventoryExportService.ToJson(rows);

            File.WriteAllText(dlg.FileName, content);
            StatusMessage = $"Exported {rows.Count} applications to {dlg.FileName}.";
        }
        catch (Exception ex)
        {
            HasError      = true;
            ErrorMessage  = ex.Message;
            StatusMessage = "Export failed — see error above.";
        }
    }

    // ── Removal flow (delegates to AppRemovalService) ────────────────────────
    private void RequestRemoval()
    {
        if (SelectedApp == null) return;
        var app = SelectedApp.Entry;

        var validation = app.Type == AppType.StoreApp
            ? _removal.ValidateStoreRemoval(app)
            : _removal.ValidateWin32Removal(app);

        if (!validation.IsValid)
        {
            LastResultOk      = false;
            LastResultMessage = $"Cannot remove this application:\n\n{validation.RefusalReason}";
            ShowResultPanel   = true;
            ShowConfirmPanel  = false;

            _log.Log(app.DisplayName, app.Version, app.Publisher,
                     RemovalLogService.OperationResult.Refused, validation.RefusalReason);
            return;
        }

        _pendingApp        = app;
        _pendingValidation = validation;

        ConfirmAppName = app.DisplayName;
        ConfirmCommand = validation.DisplayCommand;
        ConfirmWarning = app.RemovalStatus == RemovalStatus.NotRecommended
            ? "⚠ Removal is not recommended for this application. Proceed only if you are sure."
            : "Review the details above before confirming. This action cannot be automatically undone.";

        ShowResultPanel  = false;
        ShowConfirmPanel = true;
    }

    private async Task ExecuteRemovalAsync()
    {
        if (_pendingApp == null || _pendingValidation == null) return;

        ShowConfirmPanel = false;
        IsLoading        = true;
        StatusMessage    = $"Removing {_pendingApp.DisplayName}…";

        AppRemovalService.RemovalResult result;
        try
        {
            result = _pendingApp.Type == AppType.StoreApp
                ? await _removal.RemoveStoreAppAsync(_pendingApp, _pendingValidation, confirmed: true)
                : await _removal.RemoveWin32Async(_pendingApp, _pendingValidation, confirmed: true);
        }
        catch (Exception ex)
        {
            result = new AppRemovalService.RemovalResult(false, $"Removal failed: {ex.Message}");
        }
        finally
        {
            IsLoading = false;
        }

        LastResultOk      = result.Succeeded;
        LastResultMessage = result.Message;
        ShowResultPanel   = true;
        StatusMessage     = result.Succeeded
            ? $"{_pendingApp.DisplayName} removed successfully."
            : $"Removal of {_pendingApp.DisplayName} failed.";

        _pendingApp        = null;
        _pendingValidation = null;

        if (result.Succeeded)
            _ = LoadAsync();
    }

    private void CancelRemoval()
    {
        if (_pendingApp != null)
            _log.Log(_pendingApp.DisplayName, _pendingApp.Version, _pendingApp.Publisher,
                     RemovalLogService.OperationResult.Cancelled, "User cancelled confirmation dialog.");

        _pendingApp        = null;
        _pendingValidation = null;
        ShowConfirmPanel   = false;
    }
}

/// <summary>Storage usage summary for one category, computed after a scan.</summary>
public record CategorySizeEntry(
    string Label,
    int    AppCount,
    double TotalMb,
    double GrandTotalMb = 0,
    int    ColorIndex   = 0)
{
    // Per-category palette — vivid saturated colours
    private static readonly string[] Palette =
    [
        "#FF00B4FF",  // 0  vivid cyan-blue
        "#FF00E676",  // 1  vivid green
        "#FFFFA000",  // 2  vivid amber
        "#FFFF1744",  // 3  vivid red
        "#FFD500F5",  // 4  vivid purple
    ];

    public string HexColor => Palette[ColorIndex % Palette.Length];

    public string TotalLabel => TotalMb <= 0
        ? "Unknown"
        : TotalMb >= 1024
            ? $"{TotalMb / 1024.0:F1} GB"
            : $"{TotalMb:F0} MB";

    public string CountLabel => $"{AppCount} app{(AppCount != 1 ? "s" : "")}";

    /// <summary>0–1 fraction of grand total.</summary>
    public double Fraction => GrandTotalMb > 0 ? TotalMb / GrandTotalMb : 0;

    /// <summary>Bar width in a 200px track.</summary>
    public double BarWidth => Math.Max(2, Fraction * 200);
}
