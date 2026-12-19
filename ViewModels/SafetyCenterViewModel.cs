using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using TyxovTools.Models;
using TyxovTools.Services;

namespace TyxovTools.ViewModels;

/// <summary>
/// Safety Center — a read-only review of everything the toolkit has changed:
/// a unified operation history across all modules, the startup items that are
/// backed up and can be re-enabled, and the location of every log and backup.
///
/// The only action this screen can perform is a rollback of a startup item, which
/// delegates to the already-validated <see cref="StartupManagerService"/>.
/// </summary>
public class SafetyCenterViewModel : BaseViewModel
{
    private readonly OperationLogService  _logs    = new();
    private readonly StartupManagerService _startup = new();

    private readonly ObservableCollection<SafetyLogEntry> _entries = new();

    public SafetyCenterViewModel()
    {
        EntriesView = CollectionViewSource.GetDefaultView(_entries);
        EntriesView.Filter = MatchesFilter;

        RefreshCommand     = new RelayCommand<object>(_ => _ = LoadAsync(), _ => !IsBusy);
        ExportCommand      = new RelayCommand<object>(_ => Export(), _ => FilteredCount > 0);
        ClearFiltersCommand= new RelayCommand<object>(_ => { SearchText = string.Empty; ModuleFilter = "All"; });
        OpenFolderCommand  = new RelayCommand<string>(OpenFolder);
        RestoreCommand     = new RelayCommand<object>(o => _ = RestoreAsync(o as StartupEntry),
                                                     o => !IsBusy && o is StartupEntry);
        SetSectionCommand  = new RelayCommand<string>(s => { if (!string.IsNullOrEmpty(s)) ActiveSection = s; });

        if (SettingsService.Current.AutoScanEnabled("SafetyCenter"))
            _ = LoadAsync();
        else
            StatusMessage = "Automatic scan is off — press Refresh to read the operation history.";
    }

    // ── Collections ──────────────────────────────────────────────────────────
    public ICollectionView EntriesView { get; }
    public ObservableCollection<StartupEntry> DisabledStartupItems { get; } = new();
    public ObservableCollection<LogSourceInfo> Sources            { get; } = new();

    public IReadOnlyList<string> ModuleFilters { get; } =
        new[] { "All", "Cleaner", "Optimizer", "Compressor", "Software" };

    // ── Sections (tab display) ───────────────────────────────────────────────
    public IReadOnlyList<string> Sections { get; } =
        new[] { "Operation history", "Backups & rollback", "Log & backup locations" };

    private string _activeSection = "Operation history";
    public string ActiveSection
    {
        get => _activeSection;
        set => SetField(ref _activeSection, value);
    }

    // ── Elevation ────────────────────────────────────────────────────────────
    public bool   IsElevated    => StartupManagerService.IsElevated;
    public string ElevationText => IsElevated ? "Administrator" : "Standard user";

    // ── Filters ──────────────────────────────────────────────────────────────
    private string _moduleFilter = "All";
    public string ModuleFilter
    {
        get => _moduleFilter;
        set { if (SetField(ref _moduleFilter, value)) RefreshView(); }
    }

    private string _searchText = string.Empty;
    public string SearchText
    {
        get => _searchText;
        set { if (SetField(ref _searchText, value)) RefreshView(); }
    }

    // ── Counts ───────────────────────────────────────────────────────────────
    public int TotalCount => _entries.Count;

    public int FilteredCount
    {
        get
        {
            int n = 0;
            foreach (var e in _entries)
                if (MatchesFilter(e)) n++;
            return n;
        }
    }

    public bool HasEntries       => _entries.Count > 0;
    public bool HasRollbackItems => DisabledStartupItems.Count > 0;

    private string _summary = "Reading logs…";
    public string Summary
    {
        get => _summary;
        private set => SetField(ref _summary, value);
    }

    // ── Status ───────────────────────────────────────────────────────────────
    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set => SetField(ref _isBusy, value);
    }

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

    // ── Commands ─────────────────────────────────────────────────────────────
    public ICommand RefreshCommand      { get; }
    public ICommand ExportCommand       { get; }
    public ICommand ClearFiltersCommand { get; }
    public ICommand OpenFolderCommand   { get; }
    public ICommand RestoreCommand      { get; }
    public ICommand SetSectionCommand   { get; }

    // ── Behaviour ────────────────────────────────────────────────────────────
    private void RefreshView()
    {
        EntriesView.Refresh();
        OnPropertyChanged(nameof(FilteredCount));
        OnPropertyChanged(nameof(HasEntries));
    }

    private bool MatchesFilter(object o)
    {
        if (o is not SafetyLogEntry e) return false;

        if (!_moduleFilter.Equals("All", StringComparison.OrdinalIgnoreCase) &&
            !e.ModuleLabel.Equals(_moduleFilter, StringComparison.OrdinalIgnoreCase))
            return false;

        string search = _searchText.Trim();
        if (search.Length == 0) return true;

        return e.Summary.Contains(search, StringComparison.OrdinalIgnoreCase)
            || e.Action.Contains(search,  StringComparison.OrdinalIgnoreCase)
            || e.Detail.Contains(search,  StringComparison.OrdinalIgnoreCase)
            || e.ModuleLabel.Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    private async Task LoadAsync()
    {
        IsBusy        = true;
        HasError      = false;
        StatusMessage = "Reading operation logs…";

        try
        {
            int limit = SettingsService.Current.HistoryLimit;
            var entries  = await Task.Run(() => _logs.ReadAll(limit));
            var disabled = await Task.Run(() => _startup.Discover().Where(e => !e.Enabled).ToList());
            var sources  = _logs.GetSources();

            _entries.Clear();
            foreach (var e in entries) _entries.Add(e);

            DisabledStartupItems.Clear();
            foreach (var e in disabled) DisabledStartupItems.Add(e);

            Sources.Clear();
            foreach (var s in sources) Sources.Add(s);

            RefreshView();
            OnPropertyChanged(nameof(TotalCount));
            OnPropertyChanged(nameof(HasRollbackItems));

            Summary = $"{_entries.Count} recorded operation(s)  ·  " +
                      $"{DisabledStartupItems.Count} startup item(s) available to re-enable";
            StatusMessage = "Loaded. This screen does not change anything.";
        }
        catch (Exception ex)
        {
            HasError      = true;
            ErrorMessage  = ex.Message;
            StatusMessage = "Could not read the logs.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ── Export ───────────────────────────────────────────────────────────────
    private void Export()
    {
        var rows = _entries.Where(MatchesFilter).ToList();
        if (rows.Count == 0)
        {
            StatusMessage = "Nothing to export — the current filter matches no operations.";
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName        = "tyxov-operation-history.csv",
            DefaultExt      = "csv",
            Filter          = "CSV file (*.csv)|*.csv|Text file (*.txt)|*.txt",
            AddExtension    = true,
            OverwritePrompt = true,
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            var sb = new StringBuilder();
            sb.Append("Timestamp,Module,Action,Summary,Detail\n");
            foreach (var e in rows)
                sb.Append(string.Join(",", new[] { e.TimeDisplay, e.ModuleLabel, e.Action, e.Summary, e.Detail }
                                            .Select(CsvField)))
                  .Append('\n');

            File.WriteAllText(dlg.FileName, sb.ToString());
            StatusMessage = $"Exported {rows.Count} operation(s) to {dlg.FileName}.";
        }
        catch (Exception ex)
        {
            HasError      = true;
            ErrorMessage  = ex.Message;
            StatusMessage = "Export failed.";
        }
    }

    private static string CsvField(string field)
    {
        if (!field.Contains(',') && !field.Contains('"') && !field.Contains('\n') && !field.Contains('\r'))
            return field;
        return "\"" + field.Replace("\"", "\"\"") + "\"";
    }

    // ── Open folder ──────────────────────────────────────────────────────────
    private void OpenFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            string target = Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path;
            if (!Directory.Exists(target))
            {
                StatusMessage = "That folder does not exist yet — nothing has been written there.";
                return;
            }
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            HasError      = true;
            ErrorMessage  = ex.Message;
            StatusMessage = "Could not open the folder.";
        }
    }

    // ── Rollback ─────────────────────────────────────────────────────────────
    private async Task RestoreAsync(StartupEntry? entry)
    {
        if (entry is null) return;

        bool confirmed = MessageBox.Show(
            $"Re-enable \"{entry.Name}\" so it runs again the next time you sign in?\n\n" +
            $"Source:  {entry.Source}\n" +
            $"Command: {entry.Command}",
            "Re-enable startup item?",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

        if (!confirmed)
        {
            StatusMessage = "Rollback cancelled. Nothing was changed.";
            return;
        }

        IsBusy        = true;
        HasError      = false;
        StatusMessage = $"Re-enabling \"{entry.Name}\"…";

        try
        {
            string error = string.Empty;
            bool ok = await Task.Run(() => _startup.SetEnabled(entry, enabled: true, out error));

            if (ok)
            {
                await LoadAsync();
                StatusMessage = $"\"{entry.Name}\" was re-enabled.";
            }
            else
            {
                HasError      = true;
                ErrorMessage  = string.IsNullOrWhiteSpace(error) ? "The item could not be re-enabled." : error;
                StatusMessage = "Rollback failed.";
            }
        }
        catch (Exception ex)
        {
            HasError      = true;
            ErrorMessage  = ex.Message;
            StatusMessage = "Rollback failed.";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
