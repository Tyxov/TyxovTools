namespace TyxovTools.Models;

/// <summary>
/// User preferences persisted to %LocalAppData%\TyxovTools\settings.json.
///
/// These only tune how the application behaves for the person using it — they
/// never change anything about Windows. The safety rules (confirm before a
/// change, back up before a change, log every change) are built in and are not
/// optional preferences.
/// </summary>
public sealed class AppSettings
{
    public const int    DefaultHistoryLimit = 500;
    public const int    MinHistoryLimit     = 50;
    public const int    MaxHistoryLimit     = 5000;
    public const string DefaultStartPage    = "Dashboard";
    public const string DefaultTheme        = "Dark";
    public const string DefaultCompressorAlgorithm = "Xpress8K";
    public const int    MaxCompressorThreads        = 16;

    /// <summary>Navigation key of the page shown when the app launches.</summary>
    public string StartPage { get; set; } = DefaultStartPage;

    /// <summary>Colour palette: "Dark" or "Light".</summary>
    public string Theme { get; set; } = DefaultTheme;

    /// <summary>
    /// Master switch: let each module run its read-only scan automatically when it
    /// opens. A module only scans when this is on AND its own toggle below is on.
    /// </summary>
    public bool AutoScanOnOpen { get; set; } = true;

    /// <summary>Maximum number of log entries per module shown in the Safety Center.</summary>
    public int HistoryLimit { get; set; } = DefaultHistoryLimit;

    // ── Dashboard ────────────────────────────────────────────────────────────

    /// <summary>Show the live CPU chart on the Dashboard when it opens.</summary>
    public bool DashboardShowCpuChart { get; set; } = true;

    /// <summary>Show the live RAM chart on the Dashboard when it opens.</summary>
    public bool DashboardShowRamChart { get; set; } = true;

    // ── Per-module scan-on-open (subject to the master switch) ────────────────

    public bool OptimizerScanOnOpen       { get; set; } = true;
    public bool CleanerScanOnOpen         { get; set; } = true;
    public bool SoftwareManagerScanOnOpen { get; set; } = true;
    public bool SafetyCenterScanOnOpen    { get; set; } = true;

    // ── Game Space ───────────────────────────────────────────────────────────

    private List<GameEntry> _games = new();

    /// <summary>
    /// Games pinned to the Game Space grid, in the order they were added. The
    /// setter refuses null so a hand-edited "Games": null in the file can never
    /// trip the rest of the loader.
    /// </summary>
    public List<GameEntry> Games
    {
        get => _games;
        set => _games = value ?? new();
    }

    /// <summary>
    /// The optimisation tier the Game Space boost is set to (a
    /// <see cref="PerformanceProfile"/> name). Empty means "use the tier the
    /// hardware assessment recommends", so the tool adapts on first run.
    /// </summary>
    public string GamingProfile { get; set; } = "";

    // ── Game Space HUD ───────────────────────────────────────────────────────

    private HudSettings   _hud   = new();
    private VoiceSettings _voice = new();

    /// <summary>
    /// Look and behaviour of the Game Space HUD bar. The setter refuses null so
    /// a hand-edited "Hud": null can never trip the overlay's loader.
    /// </summary>
    public HudSettings Hud
    {
        get => _hud;
        set => _hud = value ?? new();
    }

    /// <summary>Voice changer preferences. The setter refuses null, same reason.</summary>
    public VoiceSettings Voice
    {
        get => _voice;
        set => _voice = value ?? new();
    }

    // ── Desktop music island ─────────────────────────────────────────────────

    /// <summary>Folder the music island plays local media (MP4 etc.) from.</summary>
    public string MusicFolder { get; set; } = "";

    /// <summary>Folder the YouTube downloader saves music tracks into.</summary>
    public string DownloadFolder { get; set; } = "";

    /// <summary>Folder the YouTube downloader saves videos (MP4) into.</summary>
    public string VideoDownloadFolder { get; set; } = "";

    // ── Compressor ───────────────────────────────────────────────────────────

    /// <summary>Algorithm pre-selected when the Compressor opens (an enum name).</summary>
    public string CompressorAlgorithm { get; set; } = DefaultCompressorAlgorithm;

    /// <summary>Start with "recompress already-compressed files" ticked.</summary>
    public bool CompressorRecompressByDefault { get; set; } = false;

    /// <summary>Maximum concurrent compact.exe batches. 0 means choose automatically.</summary>
    public int CompressorMaxThreads { get; set; } = 0;

    /// <summary>Skip the free-space check before a compression (use with care).</summary>
    public bool CompressorBypassLowDiskGuard { get; set; } = false;

    public static AppSettings CreateDefault() => new();

    /// <summary>
    /// Whether the given module should run its scan when it opens. The master
    /// switch and the module's own toggle must both be on.
    /// </summary>
    public bool AutoScanEnabled(string moduleKey) => AutoScanOnOpen && moduleKey switch
    {
        "Optimizer"       => OptimizerScanOnOpen,
        "Cleaner"         => CleanerScanOnOpen,
        "SoftwareManager" => SoftwareManagerScanOnOpen,
        "SafetyCenter"    => SafetyCenterScanOnOpen,
        _                 => true,
    };

    public AppSettings Clone() => new()
    {
        StartPage      = StartPage,
        Theme          = Theme,
        AutoScanOnOpen = AutoScanOnOpen,
        HistoryLimit   = HistoryLimit,

        DashboardShowCpuChart = DashboardShowCpuChart,
        DashboardShowRamChart = DashboardShowRamChart,

        OptimizerScanOnOpen       = OptimizerScanOnOpen,
        CleanerScanOnOpen         = CleanerScanOnOpen,
        SoftwareManagerScanOnOpen = SoftwareManagerScanOnOpen,
        SafetyCenterScanOnOpen    = SafetyCenterScanOnOpen,

        Games = Games.Select(g => g.Copy()).ToList(),
        GamingProfile = GamingProfile,

        Hud   = Hud.Copy(),
        Voice = Voice.Copy(),

        MusicFolder = MusicFolder,
        DownloadFolder = DownloadFolder,
        VideoDownloadFolder = VideoDownloadFolder,

        CompressorAlgorithm         = CompressorAlgorithm,
        CompressorRecompressByDefault = CompressorRecompressByDefault,
        CompressorMaxThreads        = CompressorMaxThreads,
        CompressorBypassLowDiskGuard = CompressorBypassLowDiskGuard,
    };

    /// <summary>Returns a copy with every value inside the range the app supports.</summary>
    public AppSettings Normalized()
    {
        var copy = Clone();

        if (string.IsNullOrWhiteSpace(copy.StartPage))
            copy.StartPage = DefaultStartPage;

        if (!string.Equals(copy.Theme, "Light", StringComparison.OrdinalIgnoreCase))
            copy.Theme = DefaultTheme;

        copy.HistoryLimit         = Math.Clamp(copy.HistoryLimit, MinHistoryLimit, MaxHistoryLimit);
        copy.CompressorMaxThreads = Math.Clamp(copy.CompressorMaxThreads, 0, MaxCompressorThreads);

        if (!Enum.TryParse<CompressionAlgorithm>(copy.CompressorAlgorithm, ignoreCase: true, out var algorithm)
            || !Enum.IsDefined(algorithm))
            copy.CompressorAlgorithm = DefaultCompressorAlgorithm;

        // Drop pinned games that lost their target, and collapse duplicates, so
        // the grid can never show the same executable twice.
        var games = new List<GameEntry>();
        var seen  = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in copy.Games)
        {
            string path = game.Path.Trim();
            if (path.Length == 0 || !seen.Add(path)) continue;

            string name = game.Name.Trim();
            if (name.Length == 0)
                name = System.IO.Path.GetFileNameWithoutExtension(path);

            games.Add(new GameEntry(name, path));
        }
        copy.Games = games;

        if (copy.GamingProfile.Length > 0
            && !Enum.TryParse<PerformanceProfile>(copy.GamingProfile, ignoreCase: true, out _))
            copy.GamingProfile = "";

        copy.Hud   = copy.Hud.Normalized();
        copy.Voice = copy.Voice.Normalized();

        return copy;
    }
}
