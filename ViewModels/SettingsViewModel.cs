using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using TyxovTools.Models;
using TyxovTools.Services;

namespace TyxovTools.ViewModels;

/// <summary>
/// Settings — a small set of preferences plus the location of the local data the
/// toolkit keeps (logs and startup backups). Nothing here modifies Windows.
/// </summary>
public class SettingsViewModel : BaseViewModel
{
    private readonly SettingsService     _settings = new();
    private readonly OperationLogService _logs     = new();
    private AppSettings                  _saved;

    public SettingsViewModel()
    {
        _saved = _settings.Load();
        ApplyToFields(_saved);

        SaveCommand        = new RelayCommand<object>(_ => Save(), _ => IsDirty);
        ResetCommand       = new RelayCommand<object>(_ => Reset());
        OpenFolderCommand  = new RelayCommand<object>(_ => OpenDataFolder());
        ClearLogsCommand   = new RelayCommand<object>(_ => ClearLogs());

        StatusMessage = "Preferences loaded. Nothing is saved until you press Save.";
    }

    // ── Preferences ──────────────────────────────────────────────────────────

    public IReadOnlyList<StartPageOption> StartPages { get; } = new[]
    {
        new StartPageOption("Dashboard",        "Dashboard"),
        new StartPageOption("System Optimizer", "Optimizer"),
        new StartPageOption("Compressor",       "Compressor"),
        new StartPageOption("System Cleaner",   "Cleaner"),
        new StartPageOption("Software Manager", "SoftwareManager"),
        new StartPageOption("Safety Center",    "SafetyCenter"),
        new StartPageOption("Settings",         "Settings"),
    };

    public IReadOnlyList<int> HistoryLimits { get; } = new[] { 100, 250, 500, 1000, 2000 };

    public IReadOnlyList<ThemeOption> Themes { get; } = new[]
    {
        new ThemeOption("Dark",  ThemeService.Dark),
        new ThemeOption("Light", ThemeService.Light),
    };

    private StartPageOption _startPage = null!;
    public StartPageOption StartPage
    {
        get => _startPage;
        set { if (SetField(ref _startPage, value)) MarkDirty(); }
    }

    private ThemeOption _theme = null!;
    public ThemeOption Theme
    {
        get => _theme;
        set
        {
            if (!SetField(ref _theme, value)) return;

            // Apply straight away so the choice is visible, then leave it
            // unsaved so the Save button reflects that it is a pending change.
            ThemeService.Apply(value?.Key);
            MarkDirty();
        }
    }

    private bool _autoScanOnOpen;
    public bool AutoScanOnOpen
    {
        get => _autoScanOnOpen;
        set { if (SetField(ref _autoScanOnOpen, value)) MarkDirty(); }
    }

    private int _historyLimit;
    public int HistoryLimit
    {
        get => _historyLimit;
        set { if (SetField(ref _historyLimit, value)) MarkDirty(); }
    }

    // ── Dashboard ────────────────────────────────────────────────────────────

    private bool _dashboardShowCpuChart;
    public bool DashboardShowCpuChart
    {
        get => _dashboardShowCpuChart;
        set { if (SetField(ref _dashboardShowCpuChart, value)) MarkDirty(); }
    }

    private bool _dashboardShowRamChart;
    public bool DashboardShowRamChart
    {
        get => _dashboardShowRamChart;
        set { if (SetField(ref _dashboardShowRamChart, value)) MarkDirty(); }
    }

    // ── Per-tab scan-on-open ─────────────────────────────────────────────────

    private bool _optimizerScanOnOpen;
    public bool OptimizerScanOnOpen
    {
        get => _optimizerScanOnOpen;
        set { if (SetField(ref _optimizerScanOnOpen, value)) MarkDirty(); }
    }

    private bool _cleanerScanOnOpen;
    public bool CleanerScanOnOpen
    {
        get => _cleanerScanOnOpen;
        set { if (SetField(ref _cleanerScanOnOpen, value)) MarkDirty(); }
    }

    private bool _softwareManagerScanOnOpen;
    public bool SoftwareManagerScanOnOpen
    {
        get => _softwareManagerScanOnOpen;
        set { if (SetField(ref _softwareManagerScanOnOpen, value)) MarkDirty(); }
    }

    private bool _safetyCenterScanOnOpen;
    public bool SafetyCenterScanOnOpen
    {
        get => _safetyCenterScanOnOpen;
        set { if (SetField(ref _safetyCenterScanOnOpen, value)) MarkDirty(); }
    }

    // ── Compressor ───────────────────────────────────────────────────────────

    public IReadOnlyList<AlgorithmChoice> CompressorAlgorithms { get; } =
        CompressionAlgorithms.All
            .Select(a => new AlgorithmChoice(a.DisplayName(), a.ToString()))
            .ToList();

    private AlgorithmChoice _compressorAlgorithm = null!;
    public AlgorithmChoice CompressorAlgorithm
    {
        get => _compressorAlgorithm;
        set { if (SetField(ref _compressorAlgorithm, value)) MarkDirty(); }
    }

    private bool _compressorRecompressByDefault;
    public bool CompressorRecompressByDefault
    {
        get => _compressorRecompressByDefault;
        set { if (SetField(ref _compressorRecompressByDefault, value)) MarkDirty(); }
    }

    private int _compressorMaxThreads;
    public int CompressorMaxThreads
    {
        get => _compressorMaxThreads;
        set
        {
            if (!SetField(ref _compressorMaxThreads, value)) return;
            OnPropertyChanged(nameof(CompressorThreadsText));
            MarkDirty();
        }
    }

    public int MaxCompressorThreads => AppSettings.MaxCompressorThreads;

    public string CompressorThreadsText =>
        _compressorMaxThreads <= 0 ? "Automatic" : _compressorMaxThreads.ToString();

    private bool _compressorBypassLowDiskGuard;
    public bool CompressorBypassLowDiskGuard
    {
        get => _compressorBypassLowDiskGuard;
        set { if (SetField(ref _compressorBypassLowDiskGuard, value)) MarkDirty(); }
    }

    // ── Dirty / status ───────────────────────────────────────────────────────

    private bool _isDirty;
    public bool IsDirty
    {
        get => _isDirty;
        private set
        {
            if (SetField(ref _isDirty, value))
            {
                OnPropertyChanged(nameof(SaveButtonText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string SaveButtonText => IsDirty ? "Save changes" : "Saved";

    private string _statusMessage = "Loading…";
    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    private bool _hasError;
    public bool HasError
    {
        get => _hasError;
        private set => SetField(ref _hasError, value);
    }

    private string _errorMessage = string.Empty;
    public string ErrorMessage
    {
        get => _errorMessage;
        private set => SetField(ref _errorMessage, value);
    }

    // ── Storage / About ──────────────────────────────────────────────────────

    public string DataDirectory     => _settings.DataDirectory;
    public string SettingsFilePath  => _settings.SettingsPath;

    public string AppName    => "Tyxov Tools";
    public string Version    => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
    public string Runtime    => RuntimeInformation.FrameworkDescription;

    // ── Commands ─────────────────────────────────────────────────────────────

    public ICommand SaveCommand       { get; }
    public ICommand ResetCommand      { get; }
    public ICommand OpenFolderCommand { get; }
    public ICommand ClearLogsCommand  { get; }

    // ── Behaviour ────────────────────────────────────────────────────────────

    private void ApplyToFields(AppSettings s)
    {
        _startPage      = StartPages.FirstOrDefault(p => p.Key == s.StartPage) ?? StartPages[0];
        _theme          = Themes.FirstOrDefault(t => t.Key == s.Theme) ?? Themes[0];
        _autoScanOnOpen = s.AutoScanOnOpen;
        _historyLimit   = s.HistoryLimit;

        _dashboardShowCpuChart = s.DashboardShowCpuChart;
        _dashboardShowRamChart = s.DashboardShowRamChart;

        _optimizerScanOnOpen       = s.OptimizerScanOnOpen;
        _cleanerScanOnOpen         = s.CleanerScanOnOpen;
        _softwareManagerScanOnOpen = s.SoftwareManagerScanOnOpen;
        _safetyCenterScanOnOpen    = s.SafetyCenterScanOnOpen;

        _compressorAlgorithm = CompressorAlgorithms.FirstOrDefault(a => a.Key == s.CompressorAlgorithm)
                            ?? CompressorAlgorithms[0];
        _compressorRecompressByDefault = s.CompressorRecompressByDefault;
        _compressorMaxThreads          = s.CompressorMaxThreads;
        _compressorBypassLowDiskGuard  = s.CompressorBypassLowDiskGuard;

        OnPropertyChanged(nameof(StartPage));
        OnPropertyChanged(nameof(Theme));
        OnPropertyChanged(nameof(AutoScanOnOpen));
        OnPropertyChanged(nameof(HistoryLimit));

        OnPropertyChanged(nameof(DashboardShowCpuChart));
        OnPropertyChanged(nameof(DashboardShowRamChart));

        OnPropertyChanged(nameof(OptimizerScanOnOpen));
        OnPropertyChanged(nameof(CleanerScanOnOpen));
        OnPropertyChanged(nameof(SoftwareManagerScanOnOpen));
        OnPropertyChanged(nameof(SafetyCenterScanOnOpen));

        OnPropertyChanged(nameof(CompressorAlgorithm));
        OnPropertyChanged(nameof(CompressorRecompressByDefault));
        OnPropertyChanged(nameof(CompressorMaxThreads));
        OnPropertyChanged(nameof(CompressorThreadsText));
        OnPropertyChanged(nameof(CompressorBypassLowDiskGuard));
    }

    private void MarkDirty()
    {
        IsDirty =
            StartPage.Key != _saved.StartPage
         || Theme.Key     != _saved.Theme
         || AutoScanOnOpen != _saved.AutoScanOnOpen
         || HistoryLimit   != _saved.HistoryLimit

         || DashboardShowCpuChart != _saved.DashboardShowCpuChart
         || DashboardShowRamChart != _saved.DashboardShowRamChart

         || OptimizerScanOnOpen       != _saved.OptimizerScanOnOpen
         || CleanerScanOnOpen         != _saved.CleanerScanOnOpen
         || SoftwareManagerScanOnOpen != _saved.SoftwareManagerScanOnOpen
         || SafetyCenterScanOnOpen    != _saved.SafetyCenterScanOnOpen

         || CompressorAlgorithm.Key       != _saved.CompressorAlgorithm
         || CompressorRecompressByDefault != _saved.CompressorRecompressByDefault
         || CompressorMaxThreads          != _saved.CompressorMaxThreads
         || CompressorBypassLowDiskGuard  != _saved.CompressorBypassLowDiskGuard;
    }

    /// <summary>Writes every field currently shown on the page into <paramref name="target"/>.</summary>
    private void WriteTo(AppSettings target)
    {
        target.StartPage = StartPage.Key;
        target.Theme     = Theme.Key;
        target.AutoScanOnOpen = AutoScanOnOpen;
        target.HistoryLimit   = HistoryLimit;

        target.DashboardShowCpuChart = DashboardShowCpuChart;
        target.DashboardShowRamChart = DashboardShowRamChart;

        target.OptimizerScanOnOpen       = OptimizerScanOnOpen;
        target.CleanerScanOnOpen         = CleanerScanOnOpen;
        target.SoftwareManagerScanOnOpen = SoftwareManagerScanOnOpen;
        target.SafetyCenterScanOnOpen    = SafetyCenterScanOnOpen;

        target.CompressorAlgorithm          = CompressorAlgorithm.Key;
        target.CompressorRecompressByDefault = CompressorRecompressByDefault;
        target.CompressorMaxThreads          = CompressorMaxThreads;
        target.CompressorBypassLowDiskGuard  = CompressorBypassLowDiskGuard;
    }

    private void Save()
    {
        var updated = new AppSettings();
        WriteTo(updated);

        if (!_settings.Save(updated, out string? error))
        {
            HasError      = true;
            ErrorMessage  = error ?? "The settings file could not be written.";
            StatusMessage = "Could not save your preferences.";
            return;
        }

        HasError      = false;
        ErrorMessage  = string.Empty;
        // Keep the in-memory snapshot in step so IsDirty returns to false.
        WriteTo(_saved);
        MarkDirty();

        StatusMessage = "Preferences saved. The start page takes effect the next time you open Tyxov Tools.";
    }

    private void Reset()
    {
        bool confirmed = MessageBox.Show(
            "Reset every preference back to its default value?\n\n" +
            "This only affects Tyxov Tools' own settings — no system change is made.",
            "Reset preferences?",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

        if (!confirmed)
        {
            StatusMessage = "Reset cancelled. Nothing was changed.";
            return;
        }

        if (!_settings.Reset(out string? error))
        {
            HasError      = true;
            ErrorMessage  = error ?? "The settings file could not be written.";
            StatusMessage = "Could not reset your preferences.";
            return;
        }

        var defaults = AppSettings.CreateDefault();
        _saved = defaults.Clone();
        ApplyToFields(defaults);
        ThemeService.Apply(defaults.Theme);

        HasError      = false;
        ErrorMessage  = string.Empty;
        MarkDirty();
        StatusMessage = "Preferences reset to their defaults.";
    }

    private void OpenDataFolder()
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{DataDirectory}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            HasError      = true;
            ErrorMessage  = ex.Message;
            StatusMessage = "Could not open the data folder.";
        }
    }

    private void ClearLogs()
    {
        bool confirmed = MessageBox.Show(
            "Delete the recorded operation logs?\n\n" +
            "This removes the Cleaner, Optimizer, Compressor and Software histories shown in the " +
            "Safety Center. The startup backup is kept, so items you disabled can still be re-enabled.\n\nContinue?",
            "Clear operation logs?",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

        if (!confirmed)
        {
            StatusMessage = "Clear cancelled. Nothing was deleted.";
            return;
        }

        string[] targets =
        {
            _logs.CleanerLogPath, _logs.StartupLogPath,
            _logs.CompressionLogPath, _logs.RemovalLogPath,
        };

        int removed = 0;
        var failures = new List<string>();

        foreach (string path in targets)
        {
            try
            {
                if (File.Exists(path)) { File.Delete(path); removed++; }
            }
            catch (Exception ex)
            {
                failures.Add($"{Path.GetFileName(path)}: {ex.Message}");
            }
        }

        if (failures.Count > 0)
        {
            HasError      = true;
            ErrorMessage  = string.Join("\n", failures);
            StatusMessage = $"Cleared {removed} log file(s); {failures.Count} could not be removed.";
        }
        else
        {
            HasError      = false;
            ErrorMessage  = string.Empty;
            StatusMessage = removed == 0
                ? "There were no log files to clear."
                : $"Cleared {removed} log file(s). The startup backup was kept.";
        }
    }
}

/// <summary>A selectable start page: a friendly label plus the navigation key.</summary>
public sealed record StartPageOption(string Label, string Key);

/// <summary>A selectable colour palette: a friendly label plus the theme key.</summary>
public sealed record ThemeOption(string Label, string Key);

/// <summary>A selectable compression algorithm: a friendly label plus the enum name.</summary>
public sealed record AlgorithmChoice(string Label, string Key);
