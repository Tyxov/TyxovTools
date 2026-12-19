using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using TyxovTools.Models;
using TyxovTools.Services;

namespace TyxovTools.ViewModels;

/// <summary>
/// Backs the Hardware-Adaptive Gaming Boost panel.
///
/// Three ideas shape this view-model:
///   - It detects the machine first and shows what it found, so the tier and the
///     available switches are visibly a consequence of this hardware rather than
///     a fixed preset.
///   - Nothing is applied until the user agrees to a plain-language list of the
///     exact changes, and everything applied can be undone here.
///   - Rows are rebuilt from live system state after every apply or revert, so a
///     row can never claim to be applied (or available) when it is not.
/// </summary>
public class GamingBoostViewModel : BaseViewModel
{
    private readonly HardwareProfileService _hardware = new();
    private readonly GamingBoostService _boost;

    private HardwareProfile? _hardwareProfile;
    private bool _suppressProfileSave;

    private bool _isDetecting = true;
    private bool _isBusy;
    private string _statusMessage = "Reading the machine's hardware…";

    private PerformanceProfileInfo _selectedProfile = PerformanceProfiles.For(PerformanceProfile.Balanced);

    public GamingBoostViewModel() : this(new GamingBoostService()) { }

    public GamingBoostViewModel(GamingBoostService boost)
    {
        _boost = boost;
        Profiles = PerformanceProfiles.All;

        RescanCommand            = new RelayCommand<object>(_ => _ = DetectAsync(), _ => !IsDetecting && !IsBusy);
        ApplyRecommendedCommand  = new RelayCommand<object>(_ => ApplyRecommended(), _ => HasHardware && !IsBusy);
        ApplyItemCommand         = new RelayCommand<BoostItem>(ApplyItem, i => i is { CanApply: true } && !IsBusy);
        RevertItemCommand        = new RelayCommand<BoostItem>(RevertItem, i => i is { IsApplied: true } && !IsBusy);
        RestoreDefaultsCommand   = new RelayCommand<object>(_ => RestoreDefaults(), _ => HasApplied && !IsBusy);
        UseRecommendedCommand    = new RelayCommand<object>(_ => UseRecommendedProfile(),
                                                           _ => HasHardware && !IsOnRecommendedProfile);

        _ = DetectAsync();
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Detection
    // ═════════════════════════════════════════════════════════════════════════

    public bool HasHardware => _hardwareProfile is not null;

    public bool IsDetecting
    {
        get => _isDetecting;
        private set => SetField(ref _isDetecting, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetField(ref _isBusy, value);
    }

    /// <summary>One line: the last result, or what is happening now.</summary>
    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetField(ref _statusMessage, value);
    }

    // Detected hardware, already resolved for display.

    private string _hardwareCpu = "—";
    private string _hardwareRam = "—";
    private string _hardwareStorage = "—";
    private string _hardwareGraphics = "—";
    private string _hardwareFormFactor = "—";
    private string _hardwareOs = "—";
    private string _hardwareScore = "";
    private string _recommendedProfileName = "";

    public string HardwareCpu        { get => _hardwareCpu;        private set => SetField(ref _hardwareCpu, value); }
    public string HardwareRam        { get => _hardwareRam;        private set => SetField(ref _hardwareRam, value); }
    public string HardwareStorage    { get => _hardwareStorage;    private set => SetField(ref _hardwareStorage, value); }
    public string HardwareGraphics   { get => _hardwareGraphics;   private set => SetField(ref _hardwareGraphics, value); }
    public string HardwareFormFactor { get => _hardwareFormFactor; private set => SetField(ref _hardwareFormFactor, value); }
    public string HardwareOs         { get => _hardwareOs;         private set => SetField(ref _hardwareOs, value); }
    public string HardwareScore      { get => _hardwareScore;      private set => SetField(ref _hardwareScore, value); }

    /// <summary>The tier the assessment suggests for this machine.</summary>
    public string RecommendedProfileName
    {
        get => _recommendedProfileName;
        private set
        {
            if (SetField(ref _recommendedProfileName, value))
                OnPropertyChanged(nameof(RecommendedProfileText));
        }
    }

    public string RecommendedProfileText =>
        _hardwareProfile is null
            ? "Recommended tier: —"
            : $"Recommended tier: {_recommendedProfileName}";

    /// <summary>Each display adapter with its driver, so the user can see what was identified.</summary>
    public ObservableCollection<string> Adapters { get; } = new();
    public bool HasAdapters => Adapters.Count > 0;

    /// <summary>Why the assessment landed where it did.</summary>
    public ObservableCollection<string> Notes { get; } = new();
    public bool HasNotes => Notes.Count > 0;

    // ═════════════════════════════════════════════════════════════════════════
    // Profile
    // ═════════════════════════════════════════════════════════════════════════

    public IReadOnlyList<PerformanceProfileInfo> Profiles { get; }

    /// <summary>The tier the panel is set to. Changing it re-evaluates which switches apply.</summary>
    public PerformanceProfileInfo SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (value is null || !SetField(ref _selectedProfile, value)) return;

            OnPropertyChanged(nameof(ProfileHeadline));
            OnPropertyChanged(nameof(ProfileDetail));
            OnPropertyChanged(nameof(IsOnRecommendedProfile));

            if (_suppressProfileSave) return;

            SaveProfile(value.Profile);
            _ = RebuildCatalogueAsync();
        }
    }

    public string ProfileHeadline => _selectedProfile.Headline;
    public string ProfileDetail   => _selectedProfile.Detail;

    public bool IsOnRecommendedProfile =>
        _hardwareProfile is not null
        && _selectedProfile.Profile == _hardwareProfile.Assessment.RecommendedProfile;

    // ═════════════════════════════════════════════════════════════════════════
    // Boost rows
    // ═════════════════════════════════════════════════════════════════════════

    public ObservableCollection<BoostItem> Items { get; } = new();
    public bool HasItems => Items.Count > 0;

    /// <summary>One line describing what is applied right now.</summary>
    public string AppliedSummary { get; private set; } = "No boost applied";

    public bool HasApplied { get; private set; }

    public string LogText { get; private set; } = "";
    public bool HasLog => LogText.Length > 0;

    // ═════════════════════════════════════════════════════════════════════════
    // Elevation
    // ═════════════════════════════════════════════════════════════════════════

    public bool IsElevated => GamingBoostService.IsElevated;

    public string ElevationText => IsElevated
        ? "Running as administrator — every supported change is available."
        : "Running as a standard user — changes that need administrator rights are marked.";

    // ═════════════════════════════════════════════════════════════════════════
    // Commands
    // ═════════════════════════════════════════════════════════════════════════

    public ICommand RescanCommand           { get; }
    public ICommand ApplyRecommendedCommand { get; }
    public ICommand ApplyItemCommand        { get; }
    public ICommand RevertItemCommand       { get; }
    public ICommand RestoreDefaultsCommand  { get; }
    public ICommand UseRecommendedCommand   { get; }

    // ═════════════════════════════════════════════════════════════════════════
    // Detection flow
    // ═════════════════════════════════════════════════════════════════════════

    private async Task DetectAsync()
    {
        IsDetecting = true;
        StatusMessage = "Reading the machine's hardware…";
        CommandManager.InvalidateRequerySuggested();

        try
        {
            var detected = await Task.Run(() => _hardware.Detect());
            _hardwareProfile = detected;

            HardwareCpu        = detected.CpuSummary;
            HardwareRam        = detected.RamSummary;
            HardwareStorage    = detected.StorageSummary;
            HardwareGraphics   = detected.GraphicsSummary;
            HardwareFormFactor = detected.FormFactorText;
            HardwareOs         = $"{detected.OsCaption}  ·  build {detected.OsBuild}";
            HardwareScore      = detected.ScoreText;
            RecommendedProfileName = detected.RecommendedProfileName;

            Adapters.Clear();
            foreach (var adapter in detected.Adapters)
                Adapters.Add(FormatAdapter(adapter));

            Notes.Clear();
            foreach (string note in detected.Assessment.Notes)
                Notes.Add(note);

            OnPropertyChanged(nameof(HasAdapters));
            OnPropertyChanged(nameof(HasNotes));
            OnPropertyChanged(nameof(HasHardware));
            OnPropertyChanged(nameof(RecommendedProfileText));

            // Restore the saved tier, or start on the one this machine's
            // assessment suggests. Suppressed so the setter does not fire a
            // second catalogue build while detection is still settling.
            _suppressProfileSave = true;
            SelectedProfile = PerformanceProfiles.For(ResolveStartingProfile(detected));
            _suppressProfileSave = false;

            OnPropertyChanged(nameof(IsOnRecommendedProfile));

            StatusMessage = detected.RamTotalGb > 0
                ? $"Detected {detected.CpuName} · {detected.RamTotalGb:0.#} GB memory · {detected.GraphicsSummary.ToLowerInvariant()}."
                : $"Detected {detected.CpuName}.";

            await RebuildCatalogueAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = "Hardware detection failed: " + ex.Message;
        }
        finally
        {
            IsDetecting = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private static PerformanceProfile ResolveStartingProfile(HardwareProfile detected)
    {
        string stored = SettingsService.Current.GamingProfile;

        if (stored.Length > 0
            && Enum.TryParse<PerformanceProfile>(stored, ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed))
            return parsed;

        return detected.Assessment.RecommendedProfile;
    }

    private static string FormatAdapter(GpuInfo adapter)
    {
        string driver = adapter.DriverVersion == "unknown"
            ? "driver version unavailable"
            : $"driver {adapter.DriverVersion}";

        if (adapter.DriverDate != "unknown")
            driver += $" ({adapter.DriverDate})";

        return $"{adapter.Summary}  ·  {driver}";
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Catalogue refresh
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Rebuilds the boost rows from live system state. Runs off the UI thread
    /// because it reads the active power plan, the service states and the
    /// startup store.
    /// </summary>
    private async Task RebuildCatalogueAsync()
    {
        var hardware = _hardwareProfile;
        if (hardware is null) return;

        IsBusy = true;
        CommandManager.InvalidateRequerySuggested();

        try
        {
            var tier  = _selectedProfile.Profile;
            var items = await Task.Run(() => _boost.BuildCatalogue(tier, hardware));

            Items.Clear();
            foreach (var item in items)
                Items.Add(item);

            OnPropertyChanged(nameof(HasItems));
            RefreshAppliedState();
        }
        catch (Exception ex)
        {
            StatusMessage = "Could not read the current settings: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private void RefreshAppliedState()
    {
        HasApplied     = _boost.HasAppliedChanges;
        AppliedSummary = _boost.AppliedSummary;

        OnPropertyChanged(nameof(HasApplied));
        OnPropertyChanged(nameof(AppliedSummary));

        LogText = string.Join(Environment.NewLine, _boost.RecentLog(60));
        OnPropertyChanged(nameof(LogText));
        OnPropertyChanged(nameof(HasLog));
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Apply / revert
    // ═════════════════════════════════════════════════════════════════════════

    private void ApplyRecommended()
    {
        var hardware = _hardwareProfile;
        if (hardware is null) return;

        var wanted  = BoostRecommendations.For(_selectedProfile.Profile);
        var pending = Items.Where(i => i.CanApply && wanted.Contains(i.Id)).ToList();

        if (pending.Count == 0)
        {
            StatusMessage = "Nothing to apply: every change this tier wants is already in place, " +
                            "unsupported on this hardware, or waiting on administrator rights.";
            return;
        }

        if (!ConfirmApply(pending, $"Apply the {_selectedProfile.Name} boost")) return;

        var tier = _selectedProfile.Profile;
        _ = RunBoostAsync(() => _boost.Apply(pending.Select(i => i.Id).ToList(), tier, hardware));
    }

    private void ApplyItem(BoostItem? item)
    {
        var hardware = _hardwareProfile;
        if (item is null || hardware is null || !item.CanApply) return;

        if (!ConfirmApply(new[] { item }, $"Apply \u201c{item.Title}\u201d")) return;

        var tier = _selectedProfile.Profile;
        _ = RunBoostAsync(() => _boost.Apply(new[] { item.Id }, tier, hardware));
    }

    private void RevertItem(BoostItem? item)
    {
        if (item is null || !item.IsApplied) return;

        var answer = MessageBox.Show(
            $"Restore the original setting for \u201c{item.Title}\u201d?\n\n" +
            "The value recorded before the boost was applied will be put back. " +
            "If the setting did not exist before, it is removed again.",
            "Tyxov Tools — Game Space",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);

        if (answer != MessageBoxResult.OK) return;

        _ = RunBoostAsync(() => _boost.Revert(item.Id));
    }

    private void RestoreDefaults()
    {
        if (!HasApplied) return;

        var answer = MessageBox.Show(
            "Restore default settings?\n\n" +
            "Every change Tyxov Tools applied for the gaming boost is undone and the original " +
            "Windows settings are put back — the power plan, the startup programs, the optional " +
            "services and the per-user game settings.\n\n" +
            $"Currently applied: {AppliedSummary}",
            "Tyxov Tools — Game Space",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning);

        if (answer != MessageBoxResult.OK) return;

        _ = RunBoostAsync(() => _boost.Revert());
    }

    private void UseRecommendedProfile()
    {
        if (_hardwareProfile is null) return;
        SelectedProfile = PerformanceProfiles.For(_hardwareProfile.Assessment.RecommendedProfile);
    }

    /// <summary>
    /// Explains the exact changes before they are made: every row's title, the
    /// one-line effect and any caveat, so nothing is applied sight unseen.
    /// </summary>
    private bool ConfirmApply(IReadOnlyList<BoostItem> items, string title)
    {
        var blocks = items.Select(i =>
            $"\u2022  {i.Title} — {i.Summary}"
            + (i.StateReason.Length > 0 ? $"\n      {i.StateReason}" : string.Empty));

        string message =
            title + "\n\n" +
            "These changes will be made:\n\n" +
            string.Join("\n\n", blocks) +
            "\n\nEvery change is written to a backup file first, and Restore defaults puts " +
            "everything back the way it was." +
            (IsElevated ? string.Empty : "\n\nSome changes need administrator rights and are skipped otherwise.");

        return MessageBox.Show(message, "Tyxov Tools — Game Space",
                               MessageBoxButton.OKCancel, MessageBoxImage.Information) == MessageBoxResult.OK;
    }

    /// <summary>Runs an apply or revert off the UI thread, then re-reads real state.</summary>
    private async Task RunBoostAsync(Func<GamingBoostService.BoostOutcome> work)
    {
        IsBusy = true;
        CommandManager.InvalidateRequerySuggested();

        try
        {
            var outcome = await Task.Run(work);
            StatusMessage = outcome.Message;

            var hardware = _hardwareProfile;
            if (hardware is not null)
            {
                var tier  = _selectedProfile.Profile;
                var items = await Task.Run(() => _boost.BuildCatalogue(tier, hardware));

                Items.Clear();
                foreach (var item in items)
                    Items.Add(item);

                OnPropertyChanged(nameof(HasItems));
            }

            RefreshAppliedState();
        }
        catch (Exception ex)
        {
            StatusMessage = "The change failed: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private static void SaveProfile(PerformanceProfile profile)
    {
        try
        {
            var settings = SettingsService.Current;
            settings.GamingProfile = profile.ToString();
            SettingsService.Instance.Save(settings, out _);
        }
        catch
        {
            // A settings file that cannot be written simply means the choice is
            // not remembered; it must never break the boost itself.
        }
    }
}
