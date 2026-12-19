using System.Windows.Media;
using TyxovTools.Models;
using TyxovTools.Services;

namespace TyxovTools.ViewModels;

/// <summary>One labelled fact about the machine, with the supporting detail underneath it.</summary>
public sealed record SpecRow(string Label, string Value, string Detail)
{
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
}

/// <summary>One rung of the ladder, marked if it is the rung this machine is on.</summary>
public sealed class DeviceLevelRow
{
    public DeviceLevelRow(DeviceLevelInfo info, bool isCurrent)
    {
        Grade        = info.Grade;
        Name         = info.Name;
        Blurb        = info.Blurb;
        IsCurrent    = isCurrent;
        FillFraction = info.BarFraction;

        // Frozen here rather than in the view: the row is built once per window
        // and never mutated, so there is no reason to leave it thread-affine.
        var accent = new SolidColorBrush(info.Accent);
        accent.Freeze();
        Accent = accent;
    }

    public string Grade        { get; }
    public string Name         { get; }
    public string Blurb        { get; }
    public bool   IsCurrent    { get; }
    public double FillFraction { get; }
    public Brush  Accent       { get; }
}

/// <summary>
/// Backs the system information window: reads the machine once, then holds
/// everything the window draws about it.
///
/// Detection is blocking WMI work measured in hundreds of milliseconds, so it
/// runs on a background thread and the window shows "reading" until it lands.
/// Nothing here writes to the system — the whole window is a read-out.
/// </summary>
public sealed class SystemInfoViewModel : BaseViewModel
{
    private static readonly Brush NeutralAccent = Frozen(Color.FromRgb(0x99, 0xB8, 0xB4));

    private readonly HardwareProfileService _hardware = new();

    private bool   _isLoading   = true;
    private string _statusText  = "Reading the machine…";
    private string _osLine      = "";
    private string _deviceKind  = "";
    private string _scoreText   = "—";
    private double _scoreFraction;
    private string _grade       = "—";
    private string _levelName   = "";
    private string _levelBlurb  = "";
    private Brush  _levelAccent = NeutralAccent;

    private IReadOnlyList<SpecRow>        _specs  = Array.Empty<SpecRow>();
    private IReadOnlyList<DeviceLevelRow> _levels = BuildLevels(null);
    private IReadOnlyList<string>         _notes  = Array.Empty<string>();

    public SystemInfoViewModel() => _ = LoadAsync();

    public string DeviceName => Environment.MachineName;

    /// <summary>False once detection has finished, whether or not it succeeded.</summary>
    public bool IsLoading { get => _isLoading; private set => SetField(ref _isLoading, value); }

    /// <summary>What the window says while it works, then whatever went wrong, then nothing.</summary>
    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }

    /// <summary>e.g. "Windows 11 Pro  ·  build 26100".</summary>
    public string OsLine { get => _osLine; private set => SetField(ref _osLine, value); }

    /// <summary>e.g. "Laptop (battery present)".</summary>
    public string DeviceKind { get => _deviceKind; private set => SetField(ref _deviceKind, value); }

    /// <summary>The hardware score as a bare number; the meter beside it carries the scale.</summary>
    public string ScoreText { get => _scoreText; private set => SetField(ref _scoreText, value); }

    /// <summary>The score as a 0–1 fraction, for the score meter.</summary>
    public double ScoreFraction { get => _scoreFraction; private set => SetField(ref _scoreFraction, value); }

    public string Grade      { get => _grade;      private set => SetField(ref _grade, value); }
    public string LevelName  { get => _levelName;  private set => SetField(ref _levelName, value); }
    public string LevelBlurb { get => _levelBlurb; private set => SetField(ref _levelBlurb, value); }
    public Brush  LevelAccent { get => _levelAccent; private set => SetField(ref _levelAccent, value); }

    public IReadOnlyList<SpecRow>         Specs  { get => _specs;  private set => SetField(ref _specs,  value); }
    public IReadOnlyList<DeviceLevelRow>  Levels { get => _levels; private set => SetField(ref _levels, value); }
    public IReadOnlyList<string>          Notes  { get => _notes;  private set => SetField(ref _notes,  value); }

    /// <summary>The notes section is only drawn when there is something to say.</summary>
    public bool HasNotes => Notes.Count > 0;

    private async Task LoadAsync()
    {
        try
        {
            HardwareProfile profile = await Task.Run(_hardware.Detect);

            OsLine     = $"{profile.OsCaption}  ·  build {profile.OsBuild}";
            DeviceKind = profile.FormFactorText;

            var assessment = profile.Assessment;

            ScoreText     = assessment.Score.ToString();
            ScoreFraction = assessment.Score / 100.0;

            var level = DeviceLevels.For(assessment.Score);
            Grade       = level.Grade;
            LevelName   = level.Name;
            LevelBlurb  = level.Blurb;
            LevelAccent = Frozen(level.Accent);

            Specs = BuildSpecs(profile);
            Levels = BuildLevels(level);
            Notes  = assessment.Notes;

            OnPropertyChanged(nameof(HasNotes));
            StatusText = "";
        }
        catch (Exception ex)
        {
            // The window is still worth opening when detection fails, so it says
            // what happened rather than throwing behind a click.
            StatusText = "The hardware could not be read on this machine — " + ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    /// The ladder, with <paramref name="current"/> marked. Passed null while the
    /// score is still unknown, which draws the same ladder with no rung lit.
    /// </summary>
    private static IReadOnlyList<DeviceLevelRow> BuildLevels(DeviceLevelInfo? current)
        => DeviceLevels.All
            .Select(info => new DeviceLevelRow(info, current is not null && info.Level == current.Level))
            .ToList();

    private static IReadOnlyList<SpecRow> BuildSpecs(HardwareProfile profile)
    {
        var rows = new List<SpecRow>
        {
            new("OPERATING SYSTEM", profile.OsCaption, $"Build {profile.OsBuild}"),
            new("PROCESSOR", profile.CpuName, ProcessorDetail(profile)),
            new("MEMORY", profile.RamTotalGb > 0 ? $"{profile.RamTotalGb:0.#} GB" : "Unavailable",
                "Installed physical memory"),
            new("SYSTEM DRIVE", profile.StorageName, StorageDetail(profile.Storage)),
            new("DEVICE TYPE", profile.IsPortable ? "Laptop" : "Desktop", profile.FormFactorText),
        };

        if (profile.Adapters.Count == 0)
        {
            rows.Add(new SpecRow("GRAPHICS", "Unavailable",
                "No display adapter could be identified, so nothing graphics-related is assumed"));
        }
        else
        {
            // One row per adapter: a hybrid laptop has two, and which one a game
            // renders on is exactly the thing worth showing.
            foreach (var adapter in profile.Adapters)
                rows.Add(new SpecRow("GRAPHICS", adapter.Name, AdapterDetail(adapter)));
        }

        return rows;
    }

    private static string ProcessorDetail(HardwareProfile profile)
    {
        string parts = $"{profile.PhysicalCores} cores  ·  {profile.LogicalProcessors} threads";

        if (profile.MaxClockMhz > 0)
            parts += $"  ·  {profile.MaxClockMhz / 1000.0:0.00} GHz";

        return parts;
    }

    private static string StorageDetail(StorageKind kind) => kind switch
    {
        StorageKind.HardDisk => "Mechanical hard disk",
        StorageKind.SataSsd  => "SATA solid-state drive",
        StorageKind.NvmeSsd  => "NVMe solid-state drive",
        _                    => "Drive type could not be read",
    };

    private static string AdapterDetail(GpuInfo adapter)
    {
        string kind = adapter.Kind switch
        {
            GraphicsKind.Dedicated  => "Discrete",
            GraphicsKind.Integrated => "Integrated",
            GraphicsKind.Hybrid     => "Hybrid",
            _                       => "Unknown",
        };

        string parts = $"{adapter.Vendor}  ·  {kind}";

        if (adapter.VramGb is { } vram)
            parts += $"  ·  {vram:0.#} GB";

        parts += $"  ·  driver {adapter.DriverVersion} ({adapter.DriverDate})";

        return parts;
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
