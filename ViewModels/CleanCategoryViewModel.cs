using TyxovTools.Models;
using TyxovTools.Services;

namespace TyxovTools.ViewModels;

/// <summary>
/// One row of the System Cleaner: a cleanup category with its scan result and a
/// tick box. Read-only until the user selects it and confirms a clean.
/// </summary>
public class CleanCategoryViewModel : BaseViewModel
{
    private readonly bool _elevated;
    private bool _scanned;

    public CleanCategoryViewModel(CleanCategory category, bool elevated)
    {
        Category = category;
        _elevated = elevated;
    }

    public CleanCategory Category { get; }

    public string Name        => Category.Name;
    public string Description => Category.Description;
    public string AdminNote   => Category.RequiresAdmin ? "Administrator" : string.Empty;

    /// <summary>False when this category needs admin and the process is not elevated.</summary>
    public bool IsEnabled => !Category.RequiresAdmin || _elevated;

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
    }

    private long _bytes;
    public long Bytes
    {
        get => _bytes;
        private set { if (SetField(ref _bytes, value)) OnPropertyChanged(nameof(SizeDisplay)); }
    }

    private int _fileCount;
    public int FileCount
    {
        get => _fileCount;
        private set { if (SetField(ref _fileCount, value)) OnPropertyChanged(nameof(DetailsDisplay)); }
    }

    private int _skipped;
    public int Skipped
    {
        get => _skipped;
        private set { if (SetField(ref _skipped, value)) OnPropertyChanged(nameof(DetailsDisplay)); }
    }

    public string SizeDisplay    => _scanned ? SystemCleanerService.FormatBytes(Bytes) : "—";

    public string DetailsDisplay
    {
        get
        {
            if (!_scanned) return "Not scanned yet.";
            if (!IsAvailable) return "Not present on this machine.";
            string text = $"{FileCount:N0} file(s)";
            if (Skipped > 0) text += $"  ·  {Skipped:N0} in use, skipped";
            return text;
        }
    }

    private bool _isAvailable;
    public bool IsAvailable
    {
        get => _isAvailable;
        private set => SetField(ref _isAvailable, value);
    }

    /// <summary>
    /// Raised to <c>true</c> right after this category is cleaned successfully,
    /// so the row can play a one-shot success animation. The cleaner view model
    /// drops it back to <c>false</c> shortly after, which lets the next clean
    /// replay the animation.
    /// </summary>
    private bool _justCleaned;
    public bool JustCleaned
    {
        get => _justCleaned;
        set => SetField(ref _justCleaned, value);
    }

    public void Apply(CleanScanResult result)
    {
        IsAvailable = result.Available;
        Bytes       = result.Bytes;
        FileCount   = result.FileCount;
        Skipped     = result.Skipped;
        _scanned    = true;
        OnPropertyChanged(nameof(SizeDisplay));
        OnPropertyChanged(nameof(DetailsDisplay));
    }
}
