using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using TyxovTools.Models;
using TyxovTools.Services;

namespace TyxovTools.ViewModels;

/// <summary>
/// Storage Compressor (CompactGUI-style).
///
/// Flow: pick a folder → analyze it → pick a WOF algorithm → compress or
/// decompress in place. Progress and results are measured by re-analyzing the
/// folder (logical + allocated size), never by trusting compact.exe's exit code.
///
/// Safety behaviour enforced here:
///   - Nothing runs without an explicit user action; compress/decompress always
///     show a confirmation first.
///   - Refuses to operate on a drive root or a non-existent folder.
///   - The folder is never auto-selected and no operation is auto-started.
///   - Cancellation is available for every long-running step.
/// </summary>
public class CompressorViewModel : BaseViewModel
{
    private readonly CompressionAnalysisService _analyzer = new();
    private readonly WindowsCompressionService  _native   = new();
    private readonly CompressionHistoryService  _history  = new();

    private CancellationTokenSource? _cts;

    // ═════════════════════════════════════════════════════════════════════════
    // Folder selection
    // ═════════════════════════════════════════════════════════════════════════

    private string _selectedFolderPath = string.Empty;
    public string SelectedFolderPath
    {
        get => _selectedFolderPath;
        set
        {
            if (!SetField(ref _selectedFolderPath, value)) return;
            OnPropertyChanged(nameof(HasFolderSelected));
            // A new folder invalidates any previous analysis/result.
            ResetAnalysis();
            ShowResult = false;
            HasError   = false;
        }
    }

    /// <summary>False on the landing screen; true once a folder has been chosen.</summary>
    public bool HasFolderSelected => !string.IsNullOrWhiteSpace(_selectedFolderPath);

    // ── Elevation (shown as a badge on the landing screen) ───────────────────

    public bool IsElevated { get; } = IsRunningElevated();

    public string ElevationText => IsElevated ? "Administrator" : "Standard user";

    private static bool IsRunningElevated()
    {
        try
        {
            using var identity  = WindowsIdentity.GetCurrent();
            var       principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Algorithm selection
    // ═════════════════════════════════════════════════════════════════════════

    public sealed record AlgorithmOption(CompressionAlgorithm Value, string Display, string Description);

    public IReadOnlyList<AlgorithmOption> Algorithms { get; }

    private AlgorithmOption _selectedAlgorithm;
    public AlgorithmOption SelectedAlgorithm
    {
        get => _selectedAlgorithm;
        set
        {
            if (SetField(ref _selectedAlgorithm, value))
            {
                OnPropertyChanged(nameof(SelectedAlgorithmDescription));
                RefreshProjection();
            }
        }
    }

    public string SelectedAlgorithmDescription => _selectedAlgorithm.Description;

    private bool _recompressExisting;
    public bool RecompressExisting
    {
        get => _recompressExisting;
        set
        {
            if (SetField(ref _recompressExisting, value))
                RefreshProjection();
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Status / errors
    // ═════════════════════════════════════════════════════════════════════════

    private string _statusMessage = "Select a folder to begin.";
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
    // Analysis state
    // ═════════════════════════════════════════════════════════════════════════

    private bool _isAnalyzing;
    public bool IsAnalyzing
    {
        get => _isAnalyzing;
        private set => SetField(ref _isAnalyzing, value);
    }

    private string _analysisProgressText = string.Empty;
    public string AnalysisProgressText
    {
        get => _analysisProgressText;
        private set => SetField(ref _analysisProgressText, value);
    }

    private bool _hasAnalysis;
    public bool HasAnalysis
    {
        get => _hasAnalysis;
        private set => SetField(ref _hasAnalysis, value);
    }

    private string _totalSizeDisplay = "—";
    public string TotalSizeDisplay
    {
        get => _totalSizeDisplay;
        private set => SetField(ref _totalSizeDisplay, value);
    }

    private string _onDiskSizeDisplay = "—";
    public string OnDiskSizeDisplay
    {
        get => _onDiskSizeDisplay;
        private set => SetField(ref _onDiskSizeDisplay, value);
    }

    private string _fileCountDisplay = "—";
    public string FileCountDisplay
    {
        get => _fileCountDisplay;
        private set => SetField(ref _fileCountDisplay, value);
    }

    private string _folderCountDisplay = "—";
    public string FolderCountDisplay
    {
        get => _folderCountDisplay;
        private set => SetField(ref _folderCountDisplay, value);
    }

    private string _wofFilesDisplay = "—";
    public string WofFilesDisplay
    {
        get => _wofFilesDisplay;
        private set => SetField(ref _wofFilesDisplay, value);
    }

    private string _ntfsFilesDisplay = "—";
    public string NtfsFilesDisplay
    {
        get => _ntfsFilesDisplay;
        private set => SetField(ref _ntfsFilesDisplay, value);
    }

    private string _uncompressedFilesDisplay = "—";
    public string UncompressedFilesDisplay
    {
        get => _uncompressedFilesDisplay;
        private set => SetField(ref _uncompressedFilesDisplay, value);
    }

    private string _otherReparseDisplay = "—";
    public string OtherReparseDisplay
    {
        get => _otherReparseDisplay;
        private set => SetField(ref _otherReparseDisplay, value);
    }

    private string _inaccessibleDisplay = "—";
    public string InaccessibleDisplay
    {
        get => _inaccessibleDisplay;
        private set => SetField(ref _inaccessibleDisplay, value);
    }

    private bool _hasDirectoryLinks;
    public bool HasDirectoryLinks
    {
        get => _hasDirectoryLinks;
        private set => SetField(ref _hasDirectoryLinks, value);
    }

    private string _directoryLinksText = string.Empty;
    public string DirectoryLinksText
    {
        get => _directoryLinksText;
        private set => SetField(ref _directoryLinksText, value);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Operation state (compress / decompress)
    // ═════════════════════════════════════════════════════════════════════════

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set => SetField(ref _isBusy, value);
    }

    private bool _isCompressing;
    public bool IsCompressing
    {
        get => _isCompressing;
        private set => SetField(ref _isCompressing, value);
    }

    private int _operationProgressValue;
    public int OperationProgressValue
    {
        get => _operationProgressValue;
        private set => SetField(ref _operationProgressValue, value);
    }

    private string _operationProgressText = string.Empty;
    public string OperationProgressText
    {
        get => _operationProgressText;
        private set => SetField(ref _operationProgressText, value);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Result
    // ═════════════════════════════════════════════════════════════════════════

    private bool _showResult;
    public bool ShowResult
    {
        get => _showResult;
        private set => SetField(ref _showResult, value);
    }

    private bool _lastResultOk;
    public bool LastResultOk
    {
        get => _lastResultOk;
        private set => SetField(ref _lastResultOk, value);
    }

    private string _resultTitle = string.Empty;
    public string ResultTitle
    {
        get => _resultTitle;
        private set => SetField(ref _resultTitle, value);
    }

    private string _resultBeforeDisplay = "—";
    public string ResultBeforeDisplay
    {
        get => _resultBeforeDisplay;
        private set => SetField(ref _resultBeforeDisplay, value);
    }

    private string _resultAfterDisplay = "—";
    public string ResultAfterDisplay
    {
        get => _resultAfterDisplay;
        private set => SetField(ref _resultAfterDisplay, value);
    }

    private string _resultSavedDisplay = "—";
    public string ResultSavedDisplay
    {
        get => _resultSavedDisplay;
        private set => SetField(ref _resultSavedDisplay, value);
    }

    private string _resultSummary = string.Empty;
    public string ResultSummary
    {
        get => _resultSummary;
        private set => SetField(ref _resultSummary, value);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Projection (BEFORE / AFTER estimate)
    // ═════════════════════════════════════════════════════════════════════════

    private bool _hasProjection;
    public bool HasProjection
    {
        get => _hasProjection;
        private set => SetField(ref _hasProjection, value);
    }

    private string _projectionBeforeDisplay = "—";
    public string ProjectionBeforeDisplay
    {
        get => _projectionBeforeDisplay;
        private set => SetField(ref _projectionBeforeDisplay, value);
    }

    private string _projectionAfterDisplay = "—";
    public string ProjectionAfterDisplay
    {
        get => _projectionAfterDisplay;
        private set => SetField(ref _projectionAfterDisplay, value);
    }

    private string _projectionSavedDisplay = "—";
    public string ProjectionSavedDisplay
    {
        get => _projectionSavedDisplay;
        private set => SetField(ref _projectionSavedDisplay, value);
    }

    private string _projectionSavedPercentText = string.Empty;
    public string ProjectionSavedPercentText
    {
        get => _projectionSavedPercentText;
        private set => SetField(ref _projectionSavedPercentText, value);
    }

    private string _projectionNote = "Analyze a folder to see the projected result.";
    public string ProjectionNote
    {
        get => _projectionNote;
        private set => SetField(ref _projectionNote, value);
    }

    private double _projectionAfterPercent;
    private double _projectionSavedPercent;

    /// <summary>Projected on-disk size after compression, in bytes (0 when unknown).</summary>
    private long _projectionAfterBytes;

    /// <summary>Share of the bar taken by the projected (post-compression) size.</summary>
    public GridLength ProjectionAfterStar =>
        new(Math.Max(0.0001, _projectionAfterPercent), GridUnitType.Star);

    /// <summary>Share of the bar taken by the estimated saving.</summary>
    public GridLength ProjectionSavedStar =>
        new(Math.Max(0.0001, _projectionSavedPercent), GridUnitType.Star);

    /// <summary>
    /// Recomputes the before/after projection. Only untouched files are rewritten
    /// unless the user asked to recompress, and the projected size comes from the
    /// algorithm's nominal ratio — this is an estimate shown before the operation,
    /// never a substitute for the measured result afterwards.
    /// </summary>
    private void RefreshProjection()
    {
        if (_analysis is null || _analysis.TotalAllocatedBytes <= 0)
        {
            _projectionAfterPercent = 0;
            _projectionSavedPercent = 0;
            _projectionAfterBytes   = 0;

            HasProjection              = false;
            ProjectionBeforeDisplay    = "—";
            ProjectionAfterDisplay     = "—";
            ProjectionSavedDisplay     = "—";
            ProjectionSavedPercentText = string.Empty;
            ProjectionNote             = "Analyze a folder to see the projected result.";
            RaiseProjectionBar();
            return;
        }

        long before = _analysis.TotalAllocatedBytes;
        int  total  = _analysis.TotalFiles;

        int eligible = _recompressExisting ? total : _analysis.UncompressedFiles;
        double eligibleShare = total > 0 ? Math.Clamp((double)eligible / total, 0.0, 1.0) : 0.0;

        double ratio        = _selectedAlgorithm.Value.NominalRatio();
        long   eligibleBuf  = (long)(before * eligibleShare);
        long   compressed   = (long)Math.Round(eligibleBuf / ratio);
        long   after        = before - eligibleBuf + compressed;
        long   saved        = Math.Max(0, before - after);

        _projectionAfterPercent = Math.Clamp(after * 100.0 / before, 0, 100);
        _projectionSavedPercent = Math.Clamp(saved * 100.0 / before, 0, 100);
        _projectionAfterBytes   = after;

        HasProjection              = true;
        ProjectionBeforeDisplay    = FormatBytes(before);
        ProjectionAfterDisplay     = FormatBytes(after);
        ProjectionSavedDisplay     = FormatBytes(saved);
        ProjectionSavedPercentText = $"{_projectionSavedPercent:F0}% smaller";
        ProjectionNote = eligible == 0
            ? "Every file is already WOF-compressed, so the projection shows no change. " +
              "Enable recompression above to include them."
            : $"Estimate based on a typical {ratio:F2}× ratio for {_selectedAlgorithm.Value.DisplayName()} " +
              $"across the {FormatBytes(eligibleBuf)} that is not compressed yet. " +
              "Actual savings depend on file content — the real size is measured after the operation.";
        RaiseProjectionBar();
    }

    private void RaiseProjectionBar()
    {
        OnPropertyChanged(nameof(ProjectionAfterStar));
        OnPropertyChanged(nameof(ProjectionSavedStar));
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Compression history — the files compact.exe reported during the last run
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>One row of the operation history (display-ready).</summary>
    public sealed record CompressedFileRow(string Name, string BeforeDisplay, string AfterDisplay, string RatioDisplay);

    private IReadOnlyList<CompressedFileRow> _compressionHistory = Array.Empty<CompressedFileRow>();
    public IReadOnlyList<CompressedFileRow> CompressionHistory
    {
        get => _compressionHistory;
        private set => SetField(ref _compressionHistory, value);
    }

    private bool _hasCompressionHistory;
    public bool HasCompressionHistory
    {
        get => _hasCompressionHistory;
        private set => SetField(ref _hasCompressionHistory, value);
    }

    private string _compressionHistoryTitle = "Compressed files";
    public string CompressionHistoryTitle
    {
        get => _compressionHistoryTitle;
        private set => SetField(ref _compressionHistoryTitle, value);
    }

    private string _compressionHistorySummary = string.Empty;
    public string CompressionHistorySummary
    {
        get => _compressionHistorySummary;
        private set => SetField(ref _compressionHistorySummary, value);
    }

    /// <summary>
    /// Builds the history from the files compact.exe reported for the last operation.
    /// The per-file figures come straight from compact.exe's own output lines, so they
    /// describe what it did to each file (not the folder totals, which are measured).
    /// </summary>
    private void SetCompressionHistory(string title, IReadOnlyList<WindowsCompressionService.CompressedFileEntry> entries)
    {
        if (entries.Count == 0)
        {
            ClearCompressionHistory();
            return;
        }

        var rows = entries
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Select(e => new CompressedFileRow(
                e.Name,
                FormatBytes(e.Before),
                FormatBytes(e.After),
                e.After > 0 ? $"{e.Before / (double)e.After:F2}×" : "—"))
            .ToList();

        long beforeTotal = entries.Sum(e => e.Before);
        long afterTotal  = entries.Sum(e => e.After);

        CompressionHistoryTitle   = title;
        CompressionHistory        = rows;
        HasCompressionHistory     = true;
        CompressionHistorySummary =
            $"{rows.Count:N0} file(s) · {FormatBytes(beforeTotal)} → {FormatBytes(afterTotal)} " +
            $"(on-disk {FormatBytes(Math.Max(0, beforeTotal - afterTotal))} smaller)";
    }

    private void ClearCompressionHistory()
    {
        CompressionHistory        = Array.Empty<CompressedFileRow>();
        HasCompressionHistory     = false;
        CompressionHistorySummary = string.Empty;
    }

    /// <summary>
    /// Shows the persisted file history from previous runs (survives a restart).
    /// Called on startup and whenever the folder selection is reset, so past
    /// activity remains visible until a new run replaces it.
    /// </summary>
    private void LoadPersistedHistory()
    {
        var recent = _history.ReadRecent();
        if (recent.Count > 0)
            SetCompressionHistory("Recent file activity", recent);
        else
            ClearCompressionHistory();
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Already-compressed files — WOF files found by the scan. Unlike the live
    // history above, this is discovered from the filesystem, so it also lists
    // files that were compressed before this feature existed.
    // ═════════════════════════════════════════════════════════════════════════

    private IReadOnlyList<WofFileInfo> _alreadyCompressed = Array.Empty<WofFileInfo>();
    public IReadOnlyList<WofFileInfo> AlreadyCompressedFiles
    {
        get => _alreadyCompressed;
        private set => SetField(ref _alreadyCompressed, value);
    }

    private bool _hasAlreadyCompressed;
    public bool HasAlreadyCompressed
    {
        get => _hasAlreadyCompressed;
        private set => SetField(ref _hasAlreadyCompressed, value);
    }

    private string _alreadyCompressedSummary = string.Empty;
    public string AlreadyCompressedSummary
    {
        get => _alreadyCompressedSummary;
        private set => SetField(ref _alreadyCompressedSummary, value);
    }

    private void ApplyAlreadyCompressed(FolderAnalysis a)
    {
        AlreadyCompressedFiles = a.WofFiles;
        HasAlreadyCompressed   = a.WofFiles.Count > 0;
        AlreadyCompressedSummary = a.WofFiles.Count == 0
            ? string.Empty
            : $"{a.WofCompressedFiles:N0} WOF-compressed file(s) found" +
              (a.WofFilesTruncated ? $" — showing the first {a.WofFiles.Count:N0}." : ".");
    }

    private void ClearAlreadyCompressed()
    {
        AlreadyCompressedFiles   = Array.Empty<WofFileInfo>();
        HasAlreadyCompressed     = false;
        AlreadyCompressedSummary = string.Empty;
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Commands
    // ═════════════════════════════════════════════════════════════════════════

    public ICommand BrowseFolderCommand { get; }
    public ICommand CompressCommand     { get; }
    public ICommand DecompressCommand   { get; }
    public ICommand CancelCommand       { get; }
    public ICommand OpenFolderCommand   { get; }

    // ═════════════════════════════════════════════════════════════════════════
    // Constructor
    // ═════════════════════════════════════════════════════════════════════════

    public CompressorViewModel()
    {
        var settings = SettingsService.Current;

        Algorithms = CompressionAlgorithms.All
            .Select(a => new AlgorithmOption(a, a.DisplayName(), a.Description()))
            .ToList();

        _selectedAlgorithm = Algorithms.FirstOrDefault(a => a.Value.ToString() == settings.CompressorAlgorithm)
                          ?? Algorithms.First(a => a.Value == CompressionAlgorithms.Recommended);
        _recompressExisting = settings.CompressorRecompressByDefault;

        BrowseFolderCommand = new RelayCommand<object>(_ => BrowseFolder(), _ => !IsBusy && !IsAnalyzing);
        CompressCommand     = new RelayCommand<object>(_ => _ = CompressAsync(), _ => CanStart);
        DecompressCommand   = new RelayCommand<object>(_ => _ = DecompressAsync(), _ => CanStart);
        CancelCommand       = new RelayCommand<object>(_ => _cts?.Cancel(), _ => IsBusy || IsAnalyzing);
        OpenFolderCommand   = new RelayCommand<object>(_ => OpenFolder(), _ => CanStart);

        // Surface the file history persisted by earlier runs straight away.
        LoadPersistedHistory();
    }

    private bool CanStart =>
        !IsBusy
        && !IsAnalyzing
        && !string.IsNullOrWhiteSpace(SelectedFolderPath)
        && Directory.Exists(SelectedFolderPath);

    // ═════════════════════════════════════════════════════════════════════════
    // Folder picking
    // ═════════════════════════════════════════════════════════════════════════

    private void BrowseFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select a folder to compress with Windows native compression",
        };
        if (dlg.ShowDialog() != true) return;

        string path = dlg.FolderName;
        if (string.IsNullOrWhiteSpace(path)) return;

        // Never allow a whole drive as the target.
        if (WindowsCompressionService.IsDriveRoot(path))
        {
            HasError     = true;
            ErrorMessage = "Selecting an entire drive is not allowed. Choose a specific folder.";
            StatusMessage = "Drive root rejected.";
            return;
        }

        // Never allow a protected system location (Windows, Program Files, ...).
        if (WindowsCompressionService.IsProtectedPath(path, out string protectedReason))
        {
            HasError      = true;
            ErrorMessage  = protectedReason;
            StatusMessage = "Protected location rejected.";
            return;
        }

        SelectedFolderPath = path;
        StatusMessage      = "Folder selected. Analyzing…";

        // Analysis is read-only, so it is safe to start automatically once a folder
        // is chosen — this is what populates the workspace screen.
        _ = AnalyzeAsync();
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Analysis
    // ═════════════════════════════════════════════════════════════════════════

    private async Task AnalyzeAsync()
    {
        if (!TryGetFolder(out string folder)) return;

        var ct = StartCancellable();

        IsAnalyzing          = true;
        HasError             = false;
        ShowResult           = false;
        AnalysisProgressText = "Scanning…";
        StatusMessage        = $"Analyzing {folder}…";

        try
        {
            var progress = new Progress<CompressionAnalysisService.AnalysisProgress>(p =>
                AnalysisProgressText = $"{p.ScannedFiles:N0} files, {p.ScannedDirs:N0} folders scanned…");

            var analysis = await _analyzer.AnalyzeAsync(folder, progress, ct);

            ApplyAnalysis(analysis);
            StatusMessage = analysis.TotalFiles == 0
                ? "Analysis complete — the folder contains no files."
                : $"Analysis complete — {analysis.TotalFiles:N0} files, {FormatBytes(analysis.TotalLogicalBytes)}.";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Analysis cancelled.";
        }
        catch (Exception ex)
        {
            HasError      = true;
            ErrorMessage  = ex.Message;
            StatusMessage = "Analysis failed.";
        }
        finally
        {
            IsAnalyzing = false;
        }
    }

    private void ApplyAnalysis(FolderAnalysis a)
    {
        _analysis = a;
        HasAnalysis = true;

        TotalSizeDisplay        = FormatBytes(a.TotalLogicalBytes);
        OnDiskSizeDisplay       = FormatBytes(a.TotalAllocatedBytes);
        FileCountDisplay        = a.TotalFiles.ToString("N0");
        FolderCountDisplay      = a.TotalFolders.ToString("N0");
        WofFilesDisplay         = a.WofCompressedFiles.ToString("N0");
        NtfsFilesDisplay        = a.NtfsCompressedFiles.ToString("N0");
        UncompressedFilesDisplay = a.UncompressedFiles.ToString("N0");
        OtherReparseDisplay     = a.OtherReparseFiles.ToString("N0");
        InaccessibleDisplay     = a.InaccessibleFiles.ToString("N0");

        HasDirectoryLinks = a.HasDirectoryLinks;
        DirectoryLinksText = a.HasDirectoryLinks
            ? $"{a.DirectoryLinkCount:N0} junction/symlink folder(s) were found and will NOT be entered."
            : string.Empty;

        ApplyAlreadyCompressed(a);
        RefreshProjection();
    }

    private void ResetAnalysis()
    {
        _analysis               = null;
        HasAnalysis             = false;
        TotalSizeDisplay        = "—";
        OnDiskSizeDisplay       = "—";
        FileCountDisplay        = "—";
        FolderCountDisplay      = "—";
        WofFilesDisplay         = "—";
        NtfsFilesDisplay        = "—";
        UncompressedFilesDisplay = "—";
        OtherReparseDisplay     = "—";
        InaccessibleDisplay     = "—";
        HasDirectoryLinks       = false;
        DirectoryLinksText      = string.Empty;
        AnalysisProgressText    = string.Empty;
        ClearAlreadyCompressed();
        LoadPersistedHistory();
        RefreshProjection();
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Compress / decompress
    // ═════════════════════════════════════════════════════════════════════════

    private async Task CompressAsync()
    {
        if (!TryGetFolder(out string folder)) return;

        // Safety: never start a compression that cannot finish for lack of space.
        if (!HasRoomFor(folder, _projectionAfterBytes, "compress this folder")) return;

        if (!Confirm(
                "Compress this folder?",
                $"Windows native (WOF) compression will be applied in place to:\n\n{folder}\n\n" +
                $"Algorithm: {SelectedAlgorithm.Display}\n" +
                (RecompressExisting ? "Already-compressed files will be recompressed.\n" : "") +
                "\nFiles are modified in place — nothing is moved or deleted. " +
                "Junctions and symbolic links are not followed.\n\n" +
                "You may need to run Tyxov Tools as administrator for full access.\n\nContinue?"))
            return;

        var ct = StartCancellable();

        IsBusy            = true;
        IsCompressing     = true;
        HasError          = false;
        ShowResult        = false;
        OperationProgressValue = 0;
        OperationProgressText  = "Starting…";
        StatusMessage     = "Compressing…";

        try
        {
            FolderAnalysis? before = await EnsureBaselineAsync(folder, ct);
            if (before is null) return;

            var progress = new Progress<WindowsCompressionService.CompressionOpProgress>(p =>
            {
                OperationProgressValue = Percentage(p.ProcessedFiles, p.TotalFiles);
                OperationProgressText  = p.CurrentLine;
            });

            var result = await _native.CompressAsync(
                folder, SelectedAlgorithm.Value, RecompressExisting,
                before.TotalFiles, progress, ct, SettingsService.Current.CompressorMaxThreads);

            if (result.Canceled)
            {
                StatusMessage = "Compression cancelled.";
                await RefreshAnalysisAsync(folder);
                return;
            }

            _history.Append("COMPRESS", folder, result.Files);
            SetCompressionHistory("Compressed files", result.Files);

            long beforeAllocated = before.TotalAllocatedBytes;
            var  after           = await RefreshAnalysisAsync(folder);

            if (result.Succeeded)
            {
                OperationProgressValue = 100;
                LastResultOk           = true;
                ResultTitle            = $"Compression complete — {SelectedAlgorithm.Display}";
                ResultBeforeDisplay    = FormatBytes(beforeAllocated);
                ResultAfterDisplay     = FormatBytes(after.TotalAllocatedBytes);
                long saved             = beforeAllocated - after.TotalAllocatedBytes;
                ResultSavedDisplay     = FormatBytes(saved > 0 ? saved : 0);
                ResultSummary          = $"{after.WofCompressedFiles:N0} of {after.TotalFiles:N0} files are now WOF-compressed. " +
                                         $"Logical size: {FormatBytes(after.TotalLogicalBytes)}.";
                ShowResult    = true;
                StatusMessage = "Compression complete.";
            }
            else
            {
                LastResultOk  = false;
                ShowResult    = true;
                HasError      = true;
                ErrorMessage  = result.ErrorMessage;
                ResultTitle   = "Compression failed";
                ResultSummary = result.ErrorMessage;
                StatusMessage = "Compression failed.";
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Compression cancelled.";
        }
        catch (Exception ex)
        {
            HasError      = true;
            ErrorMessage  = ex.Message;
            StatusMessage = "Compression failed.";
        }
        finally
        {
            IsCompressing = false;
            IsBusy        = false;
        }
    }

    private async Task DecompressAsync()
    {
        if (!TryGetFolder(out string folder)) return;

        // Safety: decompression EXPANDS files, so it needs room for the growth.
        if (_analysis is { } decAnalysis)
        {
            long growth = Math.Max(0, decAnalysis.TotalLogicalBytes - decAnalysis.TotalAllocatedBytes);
            if (!HasRoomFor(folder, growth, "decompress this folder")) return;
        }

        if (!Confirm(
                "Decompress this folder?",
                $"Windows native (WOF) compression will be removed in place from:\n\n{folder}\n\n" +
                "Only executable (WOF) compression is removed. Ordinary NTFS compression is left untouched. " +
                "Nothing is moved or deleted. Junctions and symbolic links are not followed.\n\n" +
                "You may need to run Tyxov Tools as administrator for full access.\n\nContinue?"))
            return;

        var ct = StartCancellable();

        IsBusy            = true;
        IsCompressing     = true;
        HasError          = false;
        ShowResult        = false;
        OperationProgressValue = 0;
        OperationProgressText  = "Starting…";
        StatusMessage     = "Decompressing…";

        try
        {
            FolderAnalysis? before = await EnsureBaselineAsync(folder, ct);
            if (before is null) return;

            var progress = new Progress<WindowsCompressionService.CompressionOpProgress>(p =>
            {
                OperationProgressValue = Percentage(p.ProcessedFiles, p.TotalFiles);
                OperationProgressText  = p.CurrentLine;
            });

            var result = await _native.DecompressAsync(
                folder, before.TotalFiles, progress, ct, SettingsService.Current.CompressorMaxThreads);

            if (result.Canceled)
            {
                StatusMessage = "Decompression cancelled.";
                await RefreshAnalysisAsync(folder);
                return;
            }

            _history.Append("DECOMPRESS", folder, result.Files);
            SetCompressionHistory("Decompressed files", result.Files);

            long beforeAllocated = before.TotalAllocatedBytes;
            var  after           = await RefreshAnalysisAsync(folder);

            if (result.Succeeded)
            {
                OperationProgressValue = 100;
                LastResultOk           = true;
                ResultTitle            = "Decompression complete";
                ResultBeforeDisplay    = FormatBytes(beforeAllocated);
                ResultAfterDisplay     = FormatBytes(after.TotalAllocatedBytes);
                long grew              = after.TotalAllocatedBytes - beforeAllocated;
                ResultSavedDisplay     = FormatBytes(grew > 0 ? grew : 0);
                ResultSummary          = $"{after.WofCompressedFiles:N0} WOF-compressed file(s) remain. " +
                                         $"Logical size: {FormatBytes(after.TotalLogicalBytes)}.";
                ShowResult    = true;
                StatusMessage = "Decompression complete.";
            }
            else
            {
                LastResultOk  = false;
                ShowResult    = true;
                HasError      = true;
                ErrorMessage  = result.ErrorMessage;
                ResultTitle   = "Decompression failed";
                ResultSummary = result.ErrorMessage;
                StatusMessage = "Decompression failed.";
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Decompression cancelled.";
        }
        catch (Exception ex)
        {
            HasError      = true;
            ErrorMessage  = ex.Message;
            StatusMessage = "Decompression failed.";
        }
        finally
        {
            IsCompressing = false;
            IsBusy        = false;
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Helpers
    // ═════════════════════════════════════════════════════════════════════════

    private FolderAnalysis? _analysis;

    /// <summary>Returns the current analysis, producing a fresh one when needed.</summary>
    private async Task<FolderAnalysis?> EnsureBaselineAsync(string folder, CancellationToken ct)
    {
        string full = Path.GetFullPath(folder);
        if (_analysis is not null &&
            string.Equals(_analysis.RootPath, full, StringComparison.OrdinalIgnoreCase))
            return _analysis;

        var fresh = await _analyzer.AnalyzeAsync(folder, null, ct);
        ApplyAnalysis(fresh);
        return fresh;
    }

    private async Task<FolderAnalysis> RefreshAnalysisAsync(string folder)
    {
        var fresh = await _analyzer.AnalyzeAsync(folder, null, CancellationToken.None);
        ApplyAnalysis(fresh);
        return fresh;
    }

    private CancellationToken StartCancellable()
    {
        // Cancel any previous operation but do not dispose its source here: a still-running
        // operation may hold registrations on the old token, and disposing would race it.
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        return _cts.Token;
    }

    private bool TryGetFolder(out string folder)
    {
        folder = SelectedFolderPath;

        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            HasError      = true;
            ErrorMessage  = "Select an existing folder first.";
            StatusMessage = "No folder selected.";
            return false;
        }
        if (WindowsCompressionService.IsDriveRoot(folder))
        {
            HasError      = true;
            ErrorMessage  = "An entire drive cannot be compressed. Choose a specific folder.";
            StatusMessage = "Drive root rejected.";
            return false;
        }
        if (WindowsCompressionService.IsProtectedPath(folder, out string protectedReason))
        {
            HasError      = true;
            ErrorMessage  = protectedReason;
            StatusMessage = "Protected location rejected.";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Refuses an operation when the target volume does not have enough free space for
    /// the projected on-disk change. Compression needs room for the projected result;
    /// decompression needs room for the space the files will expand into. The check is
    /// skipped when the figure is unknown (0).
    /// </summary>
    private bool HasRoomFor(string folder, long neededBytes, string what)
    {
        if (neededBytes <= 0) return true;

        // The user can opt out of the free-space guard in Settings when they know
        // what they are doing (e.g. the space will be freed another way first).
        if (SettingsService.Current.CompressorBypassLowDiskGuard) return true;

        long free;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace; }
        catch { return true; }   // cannot determine: do not block on a guess

        if (free >= neededBytes) return true;

        HasError      = true;
        ErrorMessage  = $"Not enough free space to {what}. About {FormatBytes(neededBytes)} is needed, " +
                        $"but only {FormatBytes(free)} is available on this drive. " +
                        "Free up space or choose another folder.";
        StatusMessage = "Insufficient free space.";
        return false;
    }

    private void OpenFolder()
    {
        if (string.IsNullOrWhiteSpace(SelectedFolderPath)) return;
        try { System.Diagnostics.Process.Start("explorer.exe", $"\"{SelectedFolderPath}\""); }
        catch { /* best-effort */ }
    }

    private bool Confirm(string title, string message) =>
        MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) == MessageBoxResult.Yes;

    private static int Percentage(int processed, int total)
    {
        if (total <= 0) return 0;
        int pct = (int)(processed * 100.0 / total);
        return pct < 0 ? 0 : pct > 100 ? 100 : pct;
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Formatting
    // ═════════════════════════════════════════════════════════════════════════

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 0)             return "0 B";
        if (bytes < 1_024)         return $"{bytes} B";
        if (bytes < 1_048_576)     return $"{bytes / 1_024.0:F1} KB";
        if (bytes < 1_073_741_824) return $"{bytes / 1_048_576.0:F1} MB";
        return $"{bytes / 1_073_741_824.0:F2} GB";
    }
}
