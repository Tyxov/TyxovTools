using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using TyxovTools.Models;
using TyxovTools.Services;

namespace TyxovTools.ViewModels;

/// <summary>
/// System Cleaner — scan the predefined cache/temp categories, show what is
/// reclaimable, and (only after an explicit confirmation) remove the selected
/// ones. Scanning is read-only; nothing is deleted on load.
/// </summary>
public class CleanerViewModel : BaseViewModel
{
    private readonly SystemCleanerService _cleaner;

    public CleanerViewModel() : this(new SystemCleanerService()) { }

    public CleanerViewModel(SystemCleanerService cleaner)
    {
        _cleaner = cleaner;

        Categories = new List<CleanCategoryViewModel>(
            SystemCleanerService.Categories.Select(c => new CleanCategoryViewModel(c, IsElevated)));

        foreach (var item in Categories)
            item.PropertyChanged += OnItemChanged;

        ScanCommand  = new RelayCommand<object>(_ => _ = ScanAsync(null), _ => !IsBusy);
        CleanCommand = new RelayCommand<object>(_ => _ = CleanAsync(),   _ => !IsBusy && HasSelection);

        if (SettingsService.Current.AutoScanEnabled("Cleaner"))
            _ = ScanAsync(null);
        else
            StatusMessage = "Automatic scan is off — press Scan to look for reclaimable files.";
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Elevation / paths
    // ═════════════════════════════════════════════════════════════════════════

    public bool   IsElevated    => SystemCleanerService.IsElevated;
    public string ElevationText => IsElevated ? "Administrator" : "Standard user";
    public string LogFilePath   => _cleaner.LogFilePath;

    // ═════════════════════════════════════════════════════════════════════════
    // Items
    // ═════════════════════════════════════════════════════════════════════════

    public IReadOnlyList<CleanCategoryViewModel> Categories { get; }

    private string _summary = "Preparing to scan…";
    public string Summary
    {
        get => _summary;
        private set => SetField(ref _summary, value);
    }

    /// <summary>
    /// Whether a clean should release and remove files that other processes are
    /// holding, instead of skipping them. On by default: temporary files, caches
    /// and Recycle Bin items are routinely left behind by a background process,
    /// and leaving them there is the failure this option exists to fix.
    /// </summary>
    private bool _forceLocked = true;
    public bool ForceLocked
    {
        get => _forceLocked;
        set => SetField(ref _forceLocked, value);
    }

    /// <summary>
    /// Empty until a clean actually had to force something. When it is not, the
    /// UI shows it, so "additional processing happened" is visible rather than
    /// only written to the log.
    /// </summary>
    private string _lockedNotice = string.Empty;
    public string LockedNotice
    {
        get => _lockedNotice;
        private set
        {
            if (SetField(ref _lockedNotice, value))
                OnPropertyChanged(nameof(HasLockedNotice));
        }
    }

    public bool HasLockedNotice => LockedNotice.Length > 0;

    public bool HasSelection => Categories.Any(c => c.IsSelected && c.IsEnabled);

    public string SelectedSummary
    {
        get
        {
            var selected = Categories.Where(c => c.IsSelected && c.IsEnabled).ToList();
            if (selected.Count == 0) return "Tick the categories you want to clean.";
            long bytes = selected.Sum(c => c.Bytes);
            return $"Selected: {selected.Count} category(ies)  ·  {SystemCleanerService.FormatBytes(bytes)}";
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Status
    // ═════════════════════════════════════════════════════════════════════════

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set => SetField(ref _isBusy, value);
    }

    private bool _isScanning;
    public bool IsScanning
    {
        get => _isScanning;
        private set => SetField(ref _isScanning, value);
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

    // ═════════════════════════════════════════════════════════════════════════
    // Commands
    // ═════════════════════════════════════════════════════════════════════════

    public ICommand ScanCommand  { get; }
    public ICommand CleanCommand { get; }

    // ═════════════════════════════════════════════════════════════════════════
    // Behaviour
    // ═════════════════════════════════════════════════════════════════════════

    private List<(CleanCategoryViewModel Item, CleanScanResult Result)> ScanAll()
        => Categories.Select(item => (item, _cleaner.Scan(item.Category))).ToList();

    private void Apply(IReadOnlyList<(CleanCategoryViewModel Item, CleanScanResult Result)> results)
    {
        long total = 0;
        int  found = 0;

        foreach (var (item, result) in results)
        {
            item.Apply(result);
            total += result.Bytes;
            if (result.Available) found++;
        }

        Summary = found == 0
            ? "None of the cleanup categories were found on this machine."
            : $"{found} of {Categories.Count} categories found  ·  {SystemCleanerService.FormatBytes(total)} reclaimable";
        OnPropertyChanged(nameof(SelectedSummary));
        OnPropertyChanged(nameof(HasSelection));
    }

    private async Task ScanAsync(string? status)
    {
        IsBusy     = true;
        IsScanning = true;
        HasError   = false;
        StatusMessage = "Scanning categories…";

        try
        {
            var results = await Task.Run(ScanAll);
            Apply(results);
            StatusMessage = status ?? "Scan complete. Nothing has been deleted.";
        }
        catch (Exception ex)
        {
            HasError      = true;
            ErrorMessage  = ex.Message;
            StatusMessage = "Scan failed.";
        }
        finally
        {
            IsScanning = false;
            IsBusy     = false;
        }
    }

    private async Task CleanAsync()
    {
        var selected = Categories.Where(c => c.IsSelected && c.IsEnabled).ToList();
        if (selected.Count == 0)
        {
            StatusMessage = "Nothing is selected.";
            return;
        }

        long total = selected.Sum(c => c.Bytes);
        string list = string.Join("\n", selected.Select(c =>
            $"      •  {c.Name}  —  {c.SizeDisplay}, {c.FileCount:N0} file(s)"));

        string lockPolicy = ForceLocked
            ? "Files that are in use will have whatever is holding them closed, and are then removed. " +
              "A program that refuses to close has its file queued for removal during the next restart. " +
              "Programs may briefly close and reopen while this happens."
            : "Files that are in use are skipped, never forced.";

        bool confirmed = MessageBox.Show(
            $"Permanently delete files from {selected.Count} categor{(selected.Count == 1 ? "y" : "ies")}:\n\n" +
            $"{list}\n\n" +
            $"Total to remove: {SystemCleanerService.FormatBytes(total)}\n\n" +
            $"Recycle Bin contents cannot be recovered after this. {lockPolicy}\n\n" +
            "This only affects the listed cache and temporary locations.\n\nContinue?",
            "Clean now?",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

        if (!confirmed)
        {
            StatusMessage = "Cleaning cancelled. Nothing was deleted.";
            return;
        }

        IsBusy     = true;
        IsScanning = true;
        HasError   = false;
        LockedNotice = string.Empty;
        StatusMessage = "Cleaning…";

        try
        {
            bool force = ForceLocked;

            var outcomes = await Task.Run(
                () => selected.Select(c => (Item: c, Outcome: _cleaner.Clean(c.Category, force))).ToList());

            long freed = 0;
            int  deleted = 0, skipped = 0, released = 0, queued = 0;
            var  failures = new List<string>();

            foreach (var (_, outcome) in outcomes)
            {
                freed    += outcome.BytesFreed;
                deleted  += outcome.FilesDeleted;
                skipped  += outcome.Skipped;
                released += outcome.LockedReleased;
                queued   += outcome.ScheduledForReboot;
                if (!outcome.Succeeded && outcome.Error is not null)
                    failures.Add($"{outcome.Category.Name}: {outcome.Error}");
            }

            Apply(await Task.Run(ScanAll));

            // One success animation per category that actually gave space back.
            // The flag is dropped again shortly after so a later clean replays it.
            var celebrated = outcomes
                .Where(o => o.Outcome.Succeeded &&
                            (o.Outcome.BytesFreed > 0 || o.Outcome.FilesDeleted > 0))
                .Select(o => o.Item)
                .ToList();
            foreach (var item in celebrated)
                item.JustCleaned = true;
            if (celebrated.Count > 0)
                _ = ResetSuccessAsync(celebrated);

            if (failures.Count > 0)
            {
                HasError     = true;
                ErrorMessage = string.Join("\n", failures);
            }

            LockedNotice = DescribeLockWork(released, queued);

            StatusMessage = $"Cleaned {deleted:N0} file(s)  ·  {SystemCleanerService.FormatBytes(freed)} freed" +
                            (released > 0 ? $"  ·  {released:N0} locked file(s) released" : string.Empty) +
                            (queued   > 0 ? $"  ·  {queued:N0} queued for the next restart" : string.Empty) +
                            (skipped  > 0 ? $"  ·  {skipped:N0} could not be removed" : string.Empty) + ".";
        }
        catch (Exception ex)
        {
            HasError      = true;
            ErrorMessage  = ex.Message;
            StatusMessage = "Cleaning failed.";
        }
        finally
        {
            IsScanning = false;
            IsBusy     = false;
        }
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(CleanCategoryViewModel.IsSelected)) return;
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectedSummary));
    }

    /// <summary>
    /// The line shown after a clean that had to do more than delete: how many
    /// files were unlocked by closing their holder, and how many are waiting for
    /// the next restart. Empty when nothing needed either.
    /// </summary>
    private static string DescribeLockWork(int released, int queued)
    {
        var parts = new List<string>();

        if (released > 0)
            parts.Add($"{released:N0} file(s) were in use. The program holding them was closed so they " +
                      "could be removed.");

        if (queued > 0)
            parts.Add($"{queued:N0} file(s) were still locked by something that must not be interrupted. " +
                      "Windows will delete them during the next restart.");

        return parts.Count == 0 ? string.Empty : string.Join(" ", parts);
    }

    /// <summary>Clears the one-shot success flags so the next clean replays it.</summary>
    private static async Task ResetSuccessAsync(IReadOnlyList<CleanCategoryViewModel> items)
    {
        await Task.Delay(1200);
        foreach (var item in items)
            item.JustCleaned = false;
    }
}
