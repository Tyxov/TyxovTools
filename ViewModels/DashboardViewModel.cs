using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using TyxovTools.Services;

namespace TyxovTools.ViewModels;

public class DashboardViewModel : BaseViewModel, IDisposable
{
    // ── Services ────────────────────────────────────────────────────────────
    private readonly SystemInfoService  _sysInfo  = new();
    private readonly PerformanceService _perf     = new();
    private readonly DiskInfoService    _disk     = new();
    private readonly WellbeingService   _wellbeing = new();

    // ── Loading / error state ───────────────────────────────────────────────
    private bool   _isLoading  = true;
    private bool   _hasError   = false;
    private string _errorMessage = string.Empty;

    public bool   IsLoading     { get => _isLoading;  private set => SetField(ref _isLoading,  value); }
    public bool   HasError      { get => _hasError;   private set => SetField(ref _hasError,   value); }
    public string ErrorMessage  { get => _errorMessage; private set => SetField(ref _errorMessage, value); }

    // ── Static system info ──────────────────────────────────────────────────
    private string _osVersion   = "Loading…";
    private string _cpuName     = "Loading…";
    private string _cpuCores    = "";
    private string _ramTotal    = "Loading…";
    private string _uptime      = "Loading…";
    private string _systemStatus = "Collecting system information…";

    public string OsVersion    { get => _osVersion;    private set => SetField(ref _osVersion,    value); }
    public string CpuName      { get => _cpuName;      private set => SetField(ref _cpuName,      value); }
    public string CpuCores     { get => _cpuCores;     private set => SetField(ref _cpuCores,     value); }
    public string RamTotal     { get => _ramTotal;     private set => SetField(ref _ramTotal,     value); }
    public string Uptime       { get => _uptime;       private set => SetField(ref _uptime,       value); }
    public string SystemStatus { get => _systemStatus; private set => SetField(ref _systemStatus, value); }

    private string _gpuName      = "Loading…";
    private string _cpuSpeedText = "";

    /// <summary>Machine name, e.g. "DESKTOP-TYXOV".</summary>
    public string DeviceName   { get; } = Environment.MachineName;
    public string GpuName      { get => _gpuName;      private set => SetField(ref _gpuName,      value); }
    /// <summary>"2.40 GHz" — the CPU's rated clock, from WMI MaxClockSpeed.</summary>
    public string CpuSpeedText { get => _cpuSpeedText; private set => SetField(ref _cpuSpeedText, value); }

    // ── Live performance (updated every 2 s) ────────────────────────────────
    private string _cpuUsage        = "—";
    private double _cpuUsagePercent = 0;
    private string _ramUsage        = "—";
    private double _ramUsedPercent  = 0;
    private bool   _perfReady       = false;

    public string CpuUsage        { get => _cpuUsage;        private set => SetField(ref _cpuUsage,        value); }
    public double CpuUsagePercent { get => _cpuUsagePercent; private set => SetField(ref _cpuUsagePercent, value); }
    public string RamUsage        { get => _ramUsage;        private set => SetField(ref _ramUsage,        value); }
    public double RamUsedPercent  { get => _ramUsedPercent;  private set => SetField(ref _ramUsedPercent,  value); }
    public bool   PerfReady       { get => _perfReady;       private set => SetField(ref _perfReady,       value); }

    /// <summary>Compact RAM figure for the stat card (e.g. "63%").</summary>
    public string RamPercentText => _perfReady ? $"{_ramUsedPercent:F0}%" : "—";

    private string _ramUsedTotalText = "—";
    /// <summary>"7.4 GB / 12.0 GB" — used-of-total RAM for the memory stat card.</summary>
    public string RamUsedTotalText { get => _ramUsedTotalText; private set => SetField(ref _ramUsedTotalText, value); }

    private string _cpuDeltaText = "—";
    private bool   _cpuDeltaDown = true;
    /// <summary>Change in CPU load across the visible 2-minute window, e.g. "12.8%".</summary>
    public string CpuDeltaText { get => _cpuDeltaText; private set => SetField(ref _cpuDeltaText, value); }
    public bool   CpuDeltaDown { get => _cpuDeltaDown; private set => SetField(ref _cpuDeltaDown, value); }

    // ── Storage ─────────────────────────────────────────────────────────────
    private string _storageSummary    = "Loading…";
    private double _storageUsedPercent = 0;

    public string StorageSummary { get => _storageSummary; private set => SetField(ref _storageSummary, value); }

    public double StorageUsedPercent
    {
        get => _storageUsedPercent;
        private set
        {
            if (SetField(ref _storageUsedPercent, value))
                OnPropertyChanged(nameof(StorageUsedText));
        }
    }

    /// <summary>Compact storage figure for the stat card (e.g. "72%").</summary>
    public string StorageUsedText => $"{_storageUsedPercent:F0}%";

    private string _storageUsedTotalText = "—";
    private string _storageUsedGbText    = "—";
    private string _storageFreeGbText    = "—";
    private string _storageTotalGbText   = "—";
    private double _storageUsedFraction  = 0;

    /// <summary>"110.4 GB / 118.2 GB (C:)" for the storage stat card.</summary>
    public string StorageUsedTotalText { get => _storageUsedTotalText; private set => SetField(ref _storageUsedTotalText, value); }
    /// <summary>"110.4 GB" for the storage donut legend.</summary>
    public string StorageUsedGbText    { get => _storageUsedGbText;    private set => SetField(ref _storageUsedGbText, value); }
    /// <summary>"7.8 GB" for the storage donut legend.</summary>
    public string StorageFreeGbText    { get => _storageFreeGbText;    private set => SetField(ref _storageFreeGbText, value); }
    /// <summary>"118.2 GB" for the storage donut legend.</summary>
    public string StorageTotalGbText   { get => _storageTotalGbText;   private set => SetField(ref _storageTotalGbText, value); }
    /// <summary>Used ÷ total across the primary drive, 0–1, for the donut ring.</summary>
    public double StorageUsedFraction  { get => _storageUsedFraction;  private set => SetField(ref _storageUsedFraction, value); }

    public ObservableCollection<DriveRowViewModel> DriveEntries { get; } = new();

    private DriveRowViewModel? _selectedDrive;
    /// <summary>Drive the storage donut is currently showing (drives the ring + legend).</summary>
    public DriveRowViewModel? SelectedDrive
    {
        get => _selectedDrive;
        set { if (SetField(ref _selectedDrive, value) && value is not null) ApplyDriveSummary(value); }
    }

    private void ApplyDriveSummary(DriveRowViewModel d)
    {
        StorageUsedPercent      = d.UsedPercent;
        StorageUsedFraction     = d.TotalGb > 0 ? d.UsedGb / d.TotalGb : 0;
        StorageUsedGbText       = $"{d.UsedGb} GB";
        StorageFreeGbText       = $"{d.FreeGb} GB";
        StorageTotalGbText      = $"{d.TotalGb} GB";
        StorageUsedTotalText    = $"{d.UsedGb} GB / {d.TotalGb} GB  ({d.Name.TrimEnd('\\')})";
        StorageSummary          = $"{d.UsedGb} GB used of {d.TotalGb} GB  ({d.Name.TrimEnd('\\')})";
        StorageDonutCenterValue = $"{d.UsedPercent:F0}%";
        StorageDonutCaption     = "Used";
    }

    // ── Pending modules (not yet implemented) ───────────────────────────────
    public string JunkEstimate  => "Not yet scanned";
    public string StartupItems  => "Not yet scanned";
    public string InstalledApps => "Not yet scanned";

    // ── Recent activity ──────────────────────────────────────────────────────
    public ObservableCollection<ActivityEntry> RecentActivity { get; } = new();

    // ── Digital wellbeing (Mon–Sat screen time + app leaderboard) ───────────
    public ObservableCollection<ScreenTimeBar> ScreenTimeBars { get; } = new();
    public ObservableCollection<AppRankRow>    AppRanks       { get; } = new();

    private string _wellbeingTotalText = "—";
    private bool   _hasWellbeingData   = false;
    private bool   _hasApps            = false;

    public string WellbeingTotalText { get => _wellbeingTotalText; private set => SetField(ref _wellbeingTotalText, value); }
    public bool   HasWellbeingData   { get => _hasWellbeingData;   private set => SetField(ref _hasWellbeingData,   value); }
    public bool   HasApps            { get => _hasApps;            private set => SetField(ref _hasApps,            value); }

    // ═════════════════════════════════════════════════════════════════════════
    //  Chart data  —  rolling history of real CPU / RAM samples
    // ═════════════════════════════════════════════════════════════════════════

    private const int    MaxHistory = 60;    // 2 minutes at one sample / 2 s
    private const double ChartWidth  = 640;
    private const double ChartHeight = 200;

    private readonly List<double> _cpuHistory = new();
    private readonly List<double> _ramHistory = new();

    private Geometry _cpuAreaGeometry = Geometry.Empty;
    private Geometry _cpuLineGeometry = Geometry.Empty;
    private Geometry _ramAreaGeometry = Geometry.Empty;
    private Geometry _ramLineGeometry = Geometry.Empty;
    private Geometry _heroAreaGeometry = Geometry.Empty;
    private Geometry _heroLineGeometry = Geometry.Empty;
    private Geometry _ramHeroAreaGeometry = Geometry.Empty;
    private Geometry _ramHeroLineGeometry = Geometry.Empty;

    public Geometry CpuAreaGeometry  { get => _cpuAreaGeometry;  private set => SetField(ref _cpuAreaGeometry,  value); }
    public Geometry CpuLineGeometry  { get => _cpuLineGeometry;  private set => SetField(ref _cpuLineGeometry,  value); }
    public Geometry RamAreaGeometry  { get => _ramAreaGeometry;  private set => SetField(ref _ramAreaGeometry,  value); }
    public Geometry RamLineGeometry  { get => _ramLineGeometry;  private set => SetField(ref _ramLineGeometry,  value); }
    public Geometry HeroAreaGeometry { get => _heroAreaGeometry; private set => SetField(ref _heroAreaGeometry, value); }
    public Geometry HeroLineGeometry { get => _heroLineGeometry; private set => SetField(ref _heroLineGeometry, value); }

    // ── Live Monitor metric switch (CPU / RAM dropdown on the hero card) ────
    private int _monitorMetric;   // 0 = CPU, 1 = RAM

    public int MonitorMetric
    {
        get => _monitorMetric;
        set
        {
            if (!SetField(ref _monitorMetric, value)) return;
            OnPropertyChanged(nameof(MonitorIsCpu));
            OnPropertyChanged(nameof(MonitorIsRam));
            OnPropertyChanged(nameof(MonitorValueText));
            OnPropertyChanged(nameof(MonitorLabelText));
            OnPropertyChanged(nameof(MonitorAreaGeometry));
            OnPropertyChanged(nameof(MonitorLineGeometry));
            OnPropertyChanged(nameof(MonitorAccent));
        }
    }

    public bool MonitorIsCpu { get => _monitorMetric == 0; set { if (value) MonitorMetric = 0; } }
    public bool MonitorIsRam { get => _monitorMetric == 1; set { if (value) MonitorMetric = 1; } }

    public string MonitorValueText => _monitorMetric == 1 ? RamPercentText : CpuUsage;
    public string MonitorLabelText => _monitorMetric == 1 ? "Memory utilization" : "CPU utilization";
    public Geometry MonitorAreaGeometry => _monitorMetric == 1 ? _ramHeroAreaGeometry : _heroAreaGeometry;
    public Geometry MonitorLineGeometry => _monitorMetric == 1 ? _ramHeroLineGeometry : _heroLineGeometry;
    /// <summary>Amber for CPU, green for memory — matches the hero trace colour.</summary>
    public Brush MonitorAccent => _monitorMetric == 1 ? _accentGreen : _accentAmber;

    private static readonly Brush _accentAmber =
        Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x9E, 0x2C)));
    private static readonly Brush _accentGreen =
        Freeze(new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)));
    private static Brush Freeze(Brush b) { b.Freeze(); return b; }

    private bool _showCpuSeries = true;
    private bool _showRamSeries = true;

    public bool ShowCpuSeries { get => _showCpuSeries; set => SetField(ref _showCpuSeries, value); }
    public bool ShowRamSeries { get => _showRamSeries; set => SetField(ref _showRamSeries, value); }

    // ── Performance scope — the "CPU & RAM / CPU / RAM" segmented control ───
    private int _perfScope;   // 0 = both, 1 = CPU only, 2 = RAM only

    public int PerfScope
    {
        get => _perfScope;
        set
        {
            if (!SetField(ref _perfScope, value)) return;
            OnPropertyChanged(nameof(IsBothScope));
            OnPropertyChanged(nameof(IsCpuScope));
            OnPropertyChanged(nameof(IsRamScope));
            ShowCpuSeries = value != 2;
            ShowRamSeries = value != 1;
        }
    }

    public bool IsBothScope { get => _perfScope == 0; set { if (value) PerfScope = 0; } }
    public bool IsCpuScope  { get => _perfScope == 1; set { if (value) PerfScope = 1; } }
    public bool IsRamScope  { get => _perfScope == 2; set { if (value) PerfScope = 2; } }

    // ── Storage donut centre label (ring is drawn from StorageUsedFraction) ──
    private string _storageDonutCenterValue = "—";
    private string _storageDonutCaption     = "Used";

    public string StorageDonutCenterValue { get => _storageDonutCenterValue; private set => SetField(ref _storageDonutCenterValue, value); }
    public string StorageDonutCaption     { get => _storageDonutCaption;     private set => SetField(ref _storageDonutCaption,     value); }

    // ── Constructor ─────────────────────────────────────────────────────────
    public DashboardViewModel()
    {
        var settings = SettingsService.Current;
        _showCpuSeries = settings.DashboardShowCpuChart;
        _showRamSeries = settings.DashboardShowRamChart;

        _ = InitialiseAsync();
    }

    private async Task InitialiseAsync()
    {
        try
        {
            // Static info and disk can run in parallel
            var sysTask  = _sysInfo.GetSystemInfoAsync();
            var diskTask = _disk.GetDiskInfoAsync();

            await Task.WhenAll(sysTask, diskTask);

            // ── Apply static system info ────────────────────────────────────
            var info = sysTask.Result;
            OsVersion    = info.OsCaption;
            CpuName      = info.CpuName;
            CpuCores     = info.CpuCores > 0
                ? $"{info.CpuCores} cores / {info.CpuLogicalProcessors} logical"
                : "";
            RamTotal     = info.RamTotalGb > 0 ? $"{info.RamTotalGb} GB total" : "Unavailable";
            Uptime       = info.Uptime;
            GpuName      = info.GpuName;
            CpuSpeedText = info.CpuSpeedMhz > 0 ? $"{info.CpuSpeedMhz / 1000.0:0.00} GHz" : "";
            SystemStatus = "System information loaded.";

            // ── Apply disk info ─────────────────────────────────────────────
            var disk = diskTask.Result;
            if (disk.IsValid && disk.Drives.Count > 0)
            {
                DriveEntries.Clear();
                foreach (var d in disk.Drives)
                    DriveEntries.Add(new DriveRowViewModel(d));

                // Default the storage donut + legend to the system drive.
                SelectedDrive = DriveEntries.FirstOrDefault(d => d.IsSystemDrive)
                             ?? DriveEntries[0];
            }
            else
            {
                StorageSummary = "Drive information unavailable";
            }

            // ── Seed recent activity with real facts ────────────────────────
            RecentActivity.Clear();
            RecentActivity.Add(new ActivityEntry(
                "System information loaded",
                $"{info.OsCaption}  ·  up {info.Uptime}",
                "Just now"));
            if (disk.IsValid && disk.Drives.Count > 0)
            {
                var primary = disk.Drives.FirstOrDefault(d => d.IsSystemDrive) ?? disk.Drives[0];
                RecentActivity.Add(new ActivityEntry(
                    "Storage snapshot taken",
                    $"{primary.UsedGb} GB used of {primary.TotalGb} GB on {primary.Name.TrimEnd('\\')}",
                    "Just now"));
            }
            RecentActivity.Add(new ActivityEntry(
                "Live monitoring starting",
                "CPU and RAM counters initialising…",
                "Just now"));

            IsLoading = false;

            // ── Start live performance counters (after UI is unblocked) ─────
            _perf.SampleUpdated += OnPerfSample;
            await _perf.StartAsync();   // internally waits 1.1 s then starts timer

            // ── Start wellbeing tracking and paint the initial chart ───────
            _wellbeing.Updated += OnWellbeingUpdated;
            _wellbeing.Start();
            RefreshWellbeing();
        }
        catch (Exception ex)
        {
            IsLoading    = false;
            HasError     = true;
            ErrorMessage = $"Failed to load system information: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[DashboardViewModel] Init error: {ex}");
        }
    }

    private void OnPerfSample(PerformanceService.PerformanceSample sample)
    {
        if (!sample.IsValid) return;

        CpuUsagePercent = sample.CpuPercent;
        CpuUsage        = $"{sample.CpuPercent:F1}%";

        RamUsedPercent  = sample.RamUsedPercent;
        RamUsage        = sample.RamTotalGb > 0
            ? $"{sample.RamUsedGb:F1} GB / {sample.RamTotalGb:F1} GB  ({sample.RamUsedPercent:F1}%)"
            : $"{sample.RamUsedPercent:F1}%";
        RamUsedTotalText = sample.RamTotalGb > 0
            ? $"{sample.RamUsedGb:F1} GB / {sample.RamTotalGb:F1} GB"
            : $"{sample.RamUsedPercent:F0}%";
        OnPropertyChanged(nameof(RamPercentText));

        // Append to rolling history and rebuild the chart geometry
        PushSample(_cpuHistory, sample.CpuPercent);
        PushSample(_ramHistory, sample.RamUsedPercent);

        // CPU delta across the visible window (current vs the oldest sample)
        if (_cpuHistory.Count >= 2)
        {
            double delta = sample.CpuPercent - _cpuHistory[0];
            CpuDeltaText = $"{Math.Abs(delta):0.0}%";
            CpuDeltaDown = delta < 0;
        }

        RefreshCharts();

        if (!PerfReady)
        {
            PerfReady = true;
            SystemStatus = "Live monitoring active.";

            // Update the activity entry
            if (RecentActivity.Count > 0)
            {
                var last = RecentActivity[RecentActivity.Count - 1];
                if (last.Title == "Live monitoring starting")
                    RecentActivity[RecentActivity.Count - 1] =
                        new ActivityEntry("Live monitoring active", "CPU and RAM updating every 2 seconds", "Just now");
            }
        }
    }

    private static void PushSample(List<double> buffer, double value)
    {
        buffer.Add(value);
        if (buffer.Count > MaxHistory)
            buffer.RemoveRange(0, buffer.Count - MaxHistory);
    }

    private void RefreshCharts()
    {
        // Fixed 0–100 scale everywhere: the trace's height is the real
        // percentage, so it agrees with the axis ticks (0/25/50/75/100). Both
        // the hero card and the performance chart share this scale, so the same
        // sample lands at the same height in each instead of each chart
        // stretching its own data to fill the plot.
        const double Min = 0;
        const double Max = 100;

        CpuLineGeometry = BuildLineGeometry(_cpuHistory, ChartWidth, ChartHeight, Min, Max);
        CpuAreaGeometry = BuildAreaGeometry(_cpuHistory, ChartWidth, ChartHeight, Min, Max);
        RamLineGeometry = BuildLineGeometry(_ramHistory, ChartWidth, ChartHeight, Min, Max);
        RamAreaGeometry = BuildAreaGeometry(_ramHistory, ChartWidth, ChartHeight, Min, Max);

        HeroLineGeometry = BuildLineGeometry(_cpuHistory, ChartWidth, ChartHeight, Min, Max);
        HeroAreaGeometry = BuildAreaGeometry(_cpuHistory, ChartWidth, ChartHeight, Min, Max);

        _ramHeroAreaGeometry = BuildAreaGeometry(_ramHistory, ChartWidth, ChartHeight, Min, Max);
        _ramHeroLineGeometry = BuildLineGeometry(_ramHistory, ChartWidth, ChartHeight, Min, Max);

        OnPropertyChanged(nameof(MonitorAreaGeometry));
        OnPropertyChanged(nameof(MonitorLineGeometry));
        OnPropertyChanged(nameof(MonitorValueText));
    }

    // ── Geometry helpers ────────────────────────────────────────────────────

    private static Point MapPoint(int index, int count, double value, double w, double h, double min, double max)
    {
        double x     = count <= 1 ? 0 : w * index / (count - 1.0);
        double range = Math.Max(0.0001, max - min);
        double norm  = Math.Clamp((value - min) / range, 0, 1);
        double y     = h - norm * h;
        return new Point(x, y);
    }

    private static Geometry BuildLineGeometry(IReadOnlyList<double> values, double w, double h, double min, double max)
    {
        var geo = new PathGeometry();
        if (values.Count == 0) return geo;

        // One sample: draw it as a flat trace across the full width, so the
        // plot is never blank while the history is still filling (first tick
        // after launch, and again after a metric switch that clears it).
        if (values.Count == 1)
        {
            double y = MapPoint(0, 1, values[0], w, h, min, max).Y;
            var flat = new PathFigure { StartPoint = new Point(0, y), IsClosed = false, IsFilled = false };
            flat.Segments.Add(new PolyLineSegment(new[] { new Point(w, y) }, true));
            geo.Figures.Add(flat);
            geo.Freeze();
            return geo;
        }

        var fig = new PathFigure
        {
            StartPoint = MapPoint(0, values.Count, values[0], w, h, min, max),
            IsClosed   = false,
            IsFilled   = false
        };
        var seg = new PolyLineSegment();
        for (int i = 1; i < values.Count; i++)
            seg.Points.Add(MapPoint(i, values.Count, values[i], w, h, min, max));
        fig.Segments.Add(seg);
        geo.Figures.Add(fig);
        geo.Freeze();
        return geo;
    }

    private static Geometry BuildAreaGeometry(IReadOnlyList<double> values, double w, double h, double min, double max)
    {
        var geo = new PathGeometry();
        if (values.Count == 0) return geo;

        // Single sample: flat slab across the full width (see BuildLineGeometry).
        if (values.Count == 1)
        {
            double y = MapPoint(0, 1, values[0], w, h, min, max).Y;
            var slab = new PathFigure { StartPoint = new Point(0, y), IsClosed = true, IsFilled = true };
            slab.Segments.Add(new PolyLineSegment(new[] { new Point(w, y), new Point(w, h), new Point(0, h) }, true));
            geo.Figures.Add(slab);
            geo.Freeze();
            return geo;
        }

        var fig = new PathFigure
        {
            StartPoint = MapPoint(0, values.Count, values[0], w, h, min, max),
            IsClosed   = true,
            IsFilled   = true
        };
        var seg = new PolyLineSegment();
        for (int i = 1; i < values.Count; i++)
            seg.Points.Add(MapPoint(i, values.Count, values[i], w, h, min, max));
        seg.Points.Add(new Point(w, h));
        seg.Points.Add(new Point(0, h));
        fig.Segments.Add(seg);
        geo.Figures.Add(fig);
        geo.Freeze();
        return geo;
    }

    private static Brush BrushFromHex(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    // ── Digital wellbeing ───────────────────────────────────────────────────

    private const double MaxBarPx = 120;

    private void OnWellbeingUpdated() => RefreshWellbeing();

    private void RefreshWellbeing()
    {
        // ── Weekly screen-time bars (Mon–Sat) ───────────────────────────────
        // Each day's bar is stacked with the apps used that day, coloured and
        // icon-tagged by the app's rank across the week.
        var week = _wellbeing.GetWeekBreakdown();
        var top  = _wellbeing.GetTopApps(6);
        var topNames = new HashSet<string>(top.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);

        long peak = Math.Max(1, week.Count == 0 ? 1 : week.Max(d => d.Seconds));

        ScreenTimeBars.Clear();
        foreach (var day in week)
        {
            double barHeight = Math.Max(day.Seconds > 0 ? 5 : 2, day.Seconds / (double)peak * MaxBarPx);
            ScreenTimeBars.Add(new ScreenTimeBar(
                day.Label, day.IsToday, FormatDuration(day.Seconds), barHeight,
                BuildDaySegments(day, top, topNames, barHeight)));
        }

        long weekTotal = week.Sum(d => d.Seconds);
        HasWellbeingData = weekTotal > 0;
        WellbeingTotalText = weekTotal > 0 ? FormatDuration(weekTotal) : "—";

        // ── Application leaderboard ─────────────────────────────────────────
        // Colour + icon mirror the weekly chart: each app keeps its rank colour.
        var apps = _wellbeing.GetTopApps();
        long appPeak = apps.Count > 0 ? Math.Max(1, apps.Max(a => a.Seconds)) : 1;

        AppRanks.Clear();
        int rank = 1;
        foreach (var app in apps)
        {
            var icon  = string.IsNullOrEmpty(app.Path) ? null : AppIconService.Load(app.Path);
            string display = PrettyName(app.Name);
            AppRanks.Add(new AppRankRow(
                rank, display, FormatDuration(app.Seconds),
                app.Seconds / (double)appPeak * 100.0, app.IsGame,
                icon, BrushFromHex(RankPalette[(rank - 1) % RankPalette.Length]), Initial(display)));
            rank++;
        }

        HasApps = AppRanks.Count > 0;
    }

    /// <summary>
    /// Builds the stacked wedges for one day: the week's ranked apps (colour +
    /// icon by rank) from the bottom up, then everything else merged into a grey
    /// "Other". Heights are in pixels and sum exactly to the bar height.
    /// </summary>
    private static List<ScreenTimeSegment> BuildDaySegments(
        WellbeingService.DayBreakdown day,
        IReadOnlyList<WellbeingService.AppRow> top,
        HashSet<string> topNames,
        double barHeight)
    {
        var segs = new List<ScreenTimeSegment>();
        if (day.Seconds <= 0) return segs;

        // Top-down order: rank 1 ends up last, i.e. at the bottom of the stack.
        for (int r = top.Count - 1; r >= 0; r--)
        {
            var app = day.Apps.FirstOrDefault(
                a => string.Equals(a.Name, top[r].Name, StringComparison.OrdinalIgnoreCase));
            if (app is null || app.Seconds <= 0) continue;

            var icon = string.IsNullOrEmpty(app.Path) ? null : AppIconService.Load(app.Path);
            segs.Insert(0, new ScreenTimeSegment(
                PrettyName(app.Name), app.Seconds, barHeight, day.Seconds,
                BrushFromHex(RankPalette[r % RankPalette.Length]), icon));
        }

        long other = day.Apps.Where(a => !topNames.Contains(a.Name)).Sum(a => a.Seconds);
        if (other > 0)
            segs.Insert(0, new ScreenTimeSegment(
                "Other", other, barHeight, day.Seconds, BrushFromHex("#FF8E8E93"), null));

        return segs;
    }

    private static readonly string[] RankPalette =
    {
        "#FF0A84FF", "#FF30D158", "#FFFF9F0A", "#FFFF453A", "#FFBF5AF2", "#FF64D2FF"
    };

    private static string FormatDuration(long seconds)
    {
        if (seconds <= 0) return "0m";
        long hours = seconds / 3600;
        long mins  = seconds % 3600 / 60;
        return hours > 0 ? $"{hours}h {mins}m" : $"{Math.Max(1, mins)}m";
    }

    private static string PrettyName(string processName)
        => string.IsNullOrEmpty(processName)
            ? processName
            : char.ToUpperInvariant(processName[0]) + processName[1..];

    private static string Initial(string name)
    {
        foreach (char c in name)
            if (char.IsLetterOrDigit(c))
                return char.ToUpperInvariant(c).ToString();
        return "?";
    }

    public void Dispose()
    {
        _perf.SampleUpdated -= OnPerfSample;
        _perf.Dispose();
        _wellbeing.Updated -= OnWellbeingUpdated;
        _wellbeing.Dispose();
    }
}

// ── Supporting view models / records ────────────────────────────────────────

public class DriveRowViewModel
{
    public string Name         { get; }
    public string Label        { get; }
    public string Format       { get; }
    public double TotalGb      { get; }
    public double UsedGb       { get; }
    public double FreeGb       { get; }
    public double UsedPercent  { get; }
    public bool   IsSystemDrive { get; }
    public string Summary      { get; }

    public DriveRowViewModel(DiskInfoService.DriveEntry d)
    {
        Name          = d.Name;
        Label         = d.Label;
        Format        = d.Format;
        TotalGb       = d.TotalGb;
        UsedGb        = d.UsedGb;
        FreeGb        = d.FreeGb;
        UsedPercent   = d.UsedPercent;
        IsSystemDrive = d.IsSystemDrive;
        Summary       = $"{d.UsedGb} GB used of {d.TotalGb} GB  ({d.UsedPercent}%)";
    }
}

public record ActivityEntry(string Title, string Description, string TimeAgo);

/// <summary>One weekday column of the digital-wellbeing screen-time chart.</summary>
public sealed class ScreenTimeBar
{
    public string Label      { get; }
    public bool   IsToday    { get; }
    public string TimeText   { get; }
    public double BarHeight  { get; }
    public List<ScreenTimeSegment> Segments { get; }
    public bool   HasSegments => Segments.Count > 0;

    public ScreenTimeBar(string label, bool isToday, string timeText, double barHeight,
                         List<ScreenTimeSegment> segments)
    {
        Label = label; IsToday = isToday; TimeText = timeText;
        BarHeight = barHeight; Segments = segments;
    }
}

/// <summary>
/// One stacked wedge of a weekday bar: an app's slice of that day, tinted by its
/// weekly rank and showing its icon when the wedge is tall enough to hold one.
/// </summary>
public sealed class ScreenTimeSegment
{
    private const double IconMinHeight = 16;

    public string  Name    { get; }
    public Brush   Fill    { get; }
    public double  Height  { get; }
    public ImageSource? Icon { get; }
    public bool    ShowIcon   { get; }
    public bool    ShowLetter { get; }
    public string  Initial    { get; }

    public ScreenTimeSegment(string name, long seconds, double barHeight, long daySeconds,
                             Brush fill, ImageSource? icon)
    {
        Name = name;
        Fill = fill;
        Icon = icon;

        Height = daySeconds > 0 ? seconds / (double)daySeconds * barHeight : 0;
        if (Height < 1) Height = 1;

        bool tall = Height >= IconMinHeight;
        ShowIcon   = tall && icon is not null;
        ShowLetter = tall && icon is null;

        Initial = "?";
        foreach (char c in name)
            if (char.IsLetterOrDigit(c)) { Initial = char.ToUpperInvariant(c).ToString(); break; }
    }
}

/// <summary>One row of the digital-wellbeing application leaderboard.</summary>
public sealed class AppRankRow
{
    public int    Rank       { get; }
    public string Name       { get; }
    public string TimeText   { get; }
    public double BarPercent { get; }
    public bool   IsGame     { get; }
    public ImageSource? Icon { get; }
    public bool   HasIcon    => Icon is not null;
    public string Initial    { get; }
    public Brush  Accent     { get; }

    public AppRankRow(int rank, string name, string timeText, double barPercent,
                      bool isGame, ImageSource? icon, Brush accent, string initial)
    {
        Rank = rank; Name = name; TimeText = timeText; BarPercent = barPercent;
        IsGame = isGame; Icon = icon; Accent = accent; Initial = initial;
    }
}
