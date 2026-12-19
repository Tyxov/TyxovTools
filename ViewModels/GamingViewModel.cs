using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using TyxovTools.Models;
using TyxovTools.Services;
using TyxovTools.Services.Interop;
using TyxovTools.Views;

namespace TyxovTools.ViewModels;

/// <summary>
/// Backs the Game Space hub: the pinned-games grid, the two live dials and the
/// one-tap shortcuts into the other modules.
///
/// It owns its own <see cref="PerformanceService"/> — the counters are cheap
/// but stateful, so the gaming tab keeps a read-out independent of the
/// Dashboard's. The pinned list is persisted through <see cref="SettingsService"/>
/// as soon as it changes, so the grid survives a restart.
/// </summary>
public class GamingViewModel : BaseViewModel
{
    private readonly PerformanceService _perf = new();
    private readonly HardwareMonitorService _monitor = new();

    // A notice is a transient toast, not a status line: it clears itself so it
    // cannot linger on screen. Restarted on every set, so a newer message gets
    // its own full dwell time.
    private readonly DispatcherTimer _noticeTimer = new()
    {
        Interval = TimeSpan.FromSeconds(3.5)
    };

    private double _cpuPercent;
    private double _ramPercent;
    private string _cpuText = "--";
    private string _ramText = "--";
    private string _ramDetail = "Reading memory…";
    private bool   _isLive;
    private bool   _isBusy;
    private string _notice = "";
    private bool   _isLaunching;
    private string _launchingName = "";

    // Secondary live readings (GPU, disk, thermals). Every one of these is
    // nullable in spirit: "not available on this machine" is a real answer and
    // is shown as such rather than as a zero.
    private double _gpuPercent;
    private string _gpuText = "--";
    private bool   _gpuSupported;
    private string _gpuNote = "";

    private double _diskPercent;
    private string _diskText = "--";
    private string _diskDetail = "Disk activity";
    private bool   _diskSupported;

    private string _cpuTempText = "--";
    private bool   _cpuTempSupported;
    private string _thermalNote = "Reading thermals…";

    private bool   _isMonitorLive;

    // The view-model is built on the UI thread, so this is the UI dispatcher.
    // The launch watch runs on a pool thread and marshals back through it.
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;

    // Bumped on every launch: a straggling watch from an earlier launch must
    // not drop the curtain on a launch that is still in flight.
    private int _launchToken;

    public ObservableCollection<GameTileViewModel> Games { get; } = new();

    /// <summary>
    /// The Hardware-Adaptive Gaming Boost, hosted by the hub. It owns its own
    /// hardware detection and boost engine; the hub only surfaces it.
    /// </summary>
    public GamingBoostViewModel Boost { get; } = new();

    public ICommand AddGameCommand    { get; }
    public ICommand ScanGamesCommand  { get; }
    public ICommand LaunchGameCommand { get; }
    public ICommand RemoveGameCommand { get; }

    public GamingViewModel()
    {
        AddGameCommand    = new RelayCommand<object>(_ => AddGame(), _ => !IsBusy);
        ScanGamesCommand  = new RelayCommand<object>(_ => _ = ScanAsync(), _ => !IsBusy);
        LaunchGameCommand = new RelayCommand<GameTileViewModel>(LaunchGame);
        RemoveGameCommand = new RelayCommand<GameTileViewModel>(RemoveGame);

        foreach (var entry in SettingsService.Current.Games)
            Games.Add(new GameTileViewModel(entry));

        _perf.SampleUpdated += OnSample;
        _ = _perf.StartAsync();

        _monitor.SampleUpdated += OnMonitorSample;
        _ = _monitor.StartAsync();

        _noticeTimer.Tick += (_, _) =>
        {
            _noticeTimer.Stop();
            Notice = "";
        };
    }

    // ── Live readings ────────────────────────────────────────────────────────

    public double CpuPercent { get => _cpuPercent; private set => SetField(ref _cpuPercent, value); }
    public double RamPercent { get => _ramPercent; private set => SetField(ref _ramPercent, value); }
    public string CpuText    { get => _cpuText;    private set => SetField(ref _cpuText, value); }
    public string RamText    { get => _ramText;    private set => SetField(ref _ramText, value); }
    public string RamDetail  { get => _ramDetail;  private set => SetField(ref _ramDetail, value); }

    // ── Graphics / storage / thermal readings ────────────────────────────────

    public double GpuPercent { get => _gpuPercent; private set => SetField(ref _gpuPercent, value); }
    public string GpuText    { get => _gpuText;    private set => SetField(ref _gpuText, value); }
    public bool   GpuSupported { get => _gpuSupported; private set => SetField(ref _gpuSupported, value); }
    public string GpuNote    { get => _gpuNote;    private set => SetField(ref _gpuNote, value); }

    public double DiskPercent { get => _diskPercent; private set => SetField(ref _diskPercent, value); }
    public string DiskText    { get => _diskText;    private set => SetField(ref _diskText, value); }
    public string DiskDetail  { get => _diskDetail;  private set => SetField(ref _diskDetail, value); }
    public bool   DiskSupported { get => _diskSupported; private set => SetField(ref _diskSupported, value); }

    public string CpuTempText   { get => _cpuTempText; private set => SetField(ref _cpuTempText, value); }
    public bool   CpuTempSupported { get => _cpuTempSupported; private set => SetField(ref _cpuTempSupported, value); }
    public string ThermalNote   { get => _thermalNote; private set => SetField(ref _thermalNote, value); }

    /// <summary>True once the secondary monitor has produced its first sample.</summary>
    public bool IsMonitorLive { get => _isMonitorLive; private set => SetField(ref _isMonitorLive, value); }

    public bool IsLive
    {
        get => _isLive;
        private set
        {
            if (SetField(ref _isLive, value))
                OnPropertyChanged(nameof(StatusText));
        }
    }

    // ── Grid state ───────────────────────────────────────────────────────────

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetField(ref _isBusy, value);
    }

    /// <summary>One-line result of the last add/scan/remove. Empty means "nothing to say".</summary>
    public string Notice
    {
        get => _notice;
        private set
        {
            if (!SetField(ref _notice, value)) return;

            OnPropertyChanged(nameof(HasNotice));

            _noticeTimer.Stop();
            if (value.Length > 0)
                _noticeTimer.Start();
        }
    }

    public bool HasNotice => _notice.Length > 0;

    /// <summary>
    /// True between the moment a game is launched and the moment its own window
    /// exists. The hub shows the loader mark while this is set, so the click has
    /// immediate feedback instead of a tab that looks like nothing happened.
    /// </summary>
    public bool IsLaunching
    {
        get => _isLaunching;
        private set => SetField(ref _isLaunching, value);
    }

    /// <summary>Name of the game the launch curtain is waiting on.</summary>
    public string LaunchingName
    {
        get => _launchingName;
        private set => SetField(ref _launchingName, value);
    }

    public bool HasGames => Games.Count > 0;

    public string GamesSummary => Games.Count switch
    {
        0 => "No games pinned",
        1 => "1 game pinned",
        _ => $"{Games.Count} games pinned",
    };

    /// <summary>Header caption: what is pinned plus the state of the live dials.</summary>
    public string StatusText => IsLive
        ? $"{GamesSummary}  ·  live readings active"
        : $"{GamesSummary}  ·  starting live readings…";

    private void OnSample(PerformanceService.PerformanceSample sample)
    {
        if (!sample.IsValid) return;

        CpuPercent = sample.CpuPercent;
        CpuText    = $"{sample.CpuPercent:F1}%";

        RamPercent = sample.RamUsedPercent;
        RamText    = $"{sample.RamUsedPercent:F0}%";
        RamDetail  = sample.RamTotalGb > 0
            ? $"{sample.RamUsedGb:F1} GB of {sample.RamTotalGb:F1} GB"
            : "Memory in use";

        if (!IsLive) IsLive = true;
    }

    /// <summary>
    /// Secondary readings (GPU, disk, thermals). A category this machine cannot
    /// provide stays at "--" with its note, so the panel never shows a number
    /// that was not actually measured.
    /// </summary>
    private void OnMonitorSample(HardwareMonitorService.HardwareSample sample)
    {
        GpuSupported = sample.GpuSupported && sample.GpuPercent is not null;
        GpuPercent   = sample.GpuPercent ?? 0;
        GpuText      = sample.GpuPercent is { } gpu ? $"{gpu:F0}%" : "--";
        GpuNote      = sample.GpuSupported ? "" : sample.GpuNote;

        DiskSupported = sample.DiskSupported && sample.DiskPercent is not null;
        DiskPercent   = sample.DiskPercent ?? 0;
        DiskText      = sample.DiskPercent is { } disk ? $"{disk:F0}%" : "--";

        DiskDetail = sample.DiskReadMbPerSec is { } read && sample.DiskWriteMbPerSec is { } write
            ? $"{read:F1} MB/s read  ·  {write:F1} MB/s write"
            : "Disk activity unavailable";

        CpuTempSupported = sample.CpuTempSupported && sample.CpuTempC is not null;
        CpuTempText      = sample.CpuTempC is { } temp ? $"{temp:F0} °C" : "--";
        ThermalNote      = sample.ThermalNote;

        IsMonitorLive = true;
    }

    // ── Adding games ─────────────────────────────────────────────────────────

    /// <summary>Browse for a single executable or shortcut and pin it.</summary>
    private void AddGame()
    {
        var dialog = new OpenFileDialog
        {
            Title           = "Add a game",
            Filter          = "Programs and shortcuts (*.exe;*.lnk)|*.exe;*.lnk"
                            + "|Programs (*.exe)|*.exe"
                            + "|Shortcuts (*.lnk)|*.lnk",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() != true) return;

        string path = dialog.FileName;

        // Resolve .lnk shortcuts to their real target so the boost and the
        // "missing file" check target the actual executable, not the link.
        if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            string? target = ResolveShortcut(path);
            if (!string.IsNullOrEmpty(target))
                path = target;
        }

        if (Games.Any(g => string.Equals(g.Path, path, StringComparison.OrdinalIgnoreCase)))
        {
            Notice = $"{Path.GetFileNameWithoutExtension(path)} is already pinned.";
            return;
        }

        var entry = new GameEntry(Path.GetFileNameWithoutExtension(path), path);
        Games.Add(new GameTileViewModel(entry));
        Persist();
        RefreshGridState();

        Notice = $"Pinned {entry.Name}.";
    }

    /// <summary>
    /// Walk the launcher library folders and pin everything found that is not
    /// already on the grid. The walk runs off the UI thread; the tiles are built
    /// back on it.
    /// </summary>
    private async Task ScanAsync()
    {
        if (IsBusy) return;

        IsBusy  = true;
        Notice  = "Scanning the launcher folders…";

        try
        {
            var found = await Task.Run(GameLibraryService.ScanInstalled);

            int added = 0;
            foreach (var entry in found)
            {
                if (Games.Any(g => string.Equals(g.Path, entry.Path, StringComparison.OrdinalIgnoreCase)))
                    continue;

                Games.Add(new GameTileViewModel(entry));
                added++;
            }

            if (added > 0)
            {
                Persist();
                RefreshGridState();
                Notice = $"Added {added} game{(added == 1 ? "" : "s")} from your launchers.";
            }
            else
            {
                Notice = found.Count == 0
                    ? "No game libraries found in the usual launcher folders."
                    : "Everything found is already pinned.";
            }
        }
        catch (Exception ex)
        {
            Notice = "Scan failed: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RemoveGame(GameTileViewModel? tile)
    {
        if (tile is null) return;

        Games.Remove(tile);
        Persist();
        RefreshGridState();

        Notice = $"Removed {tile.Name}.";
    }

    private void LaunchGame(GameTileViewModel? tile)
    {
        if (tile is null) return;

        if (!File.Exists(tile.Path))
        {
            MessageBox.Show(
                $"{tile.Name} could not be found at:\n\n{tile.Path}\n\n" +
                "The game may have been moved or uninstalled. Remove the tile, " +
                "then pin it again from its new location.",
                "Game Space",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        try
        {
            var startInfo = new ProcessStartInfo(tile.Path) { UseShellExecute = true };
            var proc = Process.Start(startInfo);

            // Boost performance: give the game all CPU cores and a higher priority
            // class so Windows schedules it ahead of background apps. Runs off the
            // UI thread so the launch itself is never delayed.
            if (proc is not null)
            {
                _ = Task.Run(() => OptimizeProcess(proc));

                // Hold the loader over the hub until the game paints its own
                // window, so waiting on a slow unpack is not a dead click.
                int token = ++_launchToken;
                LaunchingName = tile.Name;
                IsLaunching = true;
                _ = Task.Run(() => HoldCurtainUntilLaunched(proc, token));

                // Bring up the desktop status HUD (FPS / CPU / RAM / GPU) over
                // the game, and take it down again once the game has closed.
                GameOverlayWindow.NotifyGameLaunched(tile.Name, proc.Id);
                _ = Task.Run(() => WatchGameExit(proc.Id));
            }

            Notice = $"Launching {tile.Name} with performance boost…";
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Could not launch {tile.Name}.\n\n{ex.Message}",
                "Game Space",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// Keeps the launch curtain up until the game's own window exists. Titles
    /// spend anywhere from a moment to half a minute unpacking before a window
    /// appears, and a launcher-style tile hands off to a child process instead,
    /// so the wait is bounded on every end: it ends on the first window, on
    /// process exit, or at the cap. Best-effort — a process that cannot be
    /// polled simply gets the curtain dropped.
    /// </summary>
    private void HoldCurtainUntilLaunched(Process proc, int token)
    {
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);

            while (DateTime.UtcNow < deadline &&
                   !proc.HasExited &&
                   proc.MainWindowHandle == IntPtr.Zero)
            {
                Thread.Sleep(200);
            }
        }
        catch
        {
            // Unpollable process: fall through and drop the curtain.
        }

        _ui.BeginInvoke(new Action(() =>
        {
            if (token == _launchToken)
                IsLaunching = false;
        }));
    }

    /// <summary>
    /// Waits for the launched game's process to exit so the status HUD can be
    /// put away with it. Only a positively observed exit dismisses the HUD: a
    /// process that cannot be watched (or that handed off to a launcher and
    /// gone already) simply leaves the HUD up, so the panel is never pulled
    /// away from a game that is still running.
    /// </summary>
    private static async Task WatchGameExit(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited) return;

            proc.EnableRaisingEvents = true;

            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            proc.Exited += (_, _) => exited.TrySetResult();

            if (proc.HasExited) return;

            await exited.Task;
            GameOverlayWindow.NotifyGameExited(pid);
        }
        catch
        {
            // Not watchable — leave the HUD for the user to dismiss.
        }
    }

    /// <summary>
    /// Pushes a freshly launched game to the front of the scheduler. Because many
    /// games ship through a launcher that spawns the real process as a child, this
    /// boosts the launched process <em>and every descendant</em>, so the actual game
    /// gets the priority/affinity bump even when the shortcut only points at a launcher.
    /// Best-effort — any failure is swallowed so a stubborn process cannot break the launch.
    /// </summary>
    private static void OptimizeProcess(Process proc)
    {
        try
        {
            // Give the process a moment to spawn its main window / child process.
            for (int i = 0; i < 20; i++)
            {
                if (proc.HasExited) return;
                if (proc.MainWindowHandle != IntPtr.Zero) break;
                Thread.Sleep(150);
            }

            if (proc.HasExited) return;

            BoostProcess(proc);
            if (proc.MainWindowHandle != IntPtr.Zero)
                ForegroundInterop.BringToForeground(proc.MainWindowHandle);

            // Wait for launchers to spawn the real game, then boost the whole tree.
            Thread.Sleep(1200);

            foreach (int childPid in GetDescendantPids(proc.Id))
            {
                try
                {
                    using var child = Process.GetProcessById(childPid);
                    BoostProcess(child);
                    if (child.MainWindowHandle != IntPtr.Zero)
                        ForegroundInterop.BringToForeground(child.MainWindowHandle);
                }
                catch
                {
                    // Process may have exited between lookup and open.
                }
            }
        }
        catch
        {
            // Best-effort: never let a tweak kill the launch.
        }
    }

    /// <summary>High priority class + every logical core available.</summary>
    private static void BoostProcess(Process p)
    {
        try { p.PriorityClass = ProcessPriorityClass.High; } catch { }
        try
        {
            int cores = Environment.ProcessorCount;
            long allCores = cores >= 64 ? -1L : (1L << cores) - 1;
            p.ProcessorAffinity = (IntPtr)allCores;
        }
        catch { }
    }

    /// <summary>Recursively collect every process id descended from the given parent.</summary>
    private static IEnumerable<int> GetDescendantPids(int parentPid)
    {
        var result = new List<int>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT ProcessId FROM Win32_Process WHERE ParentProcessId = {parentPid}");
            foreach (ManagementObject obj in searcher.Get())
            {
                int pid = Convert.ToInt32(obj["ProcessId"]);
                result.Add(pid);
                result.AddRange(GetDescendantPids(pid));
            }
        }
        catch
        {
            // WMI unavailable — fall back to boosting only the launched process.
        }
        return result;
    }

    /// <summary>Resolve a .lnk shortcut to its target path. Null if unreadable.</summary>
    private static string? ResolveShortcut(string shortcutPath)
    {
        dynamic? shell = null;
        dynamic? link = null;
        try
        {
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return null;
            shell = Activator.CreateInstance(shellType);
            if (shell is null) return null;
            link = shell.CreateShortcut(shortcutPath);
            string? target = link.TargetPath;
            return string.IsNullOrEmpty(target) ? null : target;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (link is not null) Marshal.ReleaseComObject(link);
            if (shell is not null) Marshal.ReleaseComObject(shell);
        }
    }

    // ── Persistence ──────────────────────────────────────────────────────────

    private void Persist()
    {
        var settings = SettingsService.Current;
        settings.Games = Games.Select(g => new GameEntry(g.Name, g.Path)).ToList();
        SettingsService.Instance.Save(settings, out _);
    }

    private void RefreshGridState()
    {
        OnPropertyChanged(nameof(HasGames));
        OnPropertyChanged(nameof(GamesSummary));
        OnPropertyChanged(nameof(StatusText));
    }

    public void Dispose()
    {
        _perf.SampleUpdated -= OnSample;
        _perf.Dispose();

        _monitor.SampleUpdated -= OnMonitorSample;
        _monitor.Dispose();
    }
}

/// <summary>One pinned game, already resolved for display.</summary>
public sealed class GameTileViewModel
{
    public string       Name   { get; }
    public string       Path   { get; }
    public ImageSource? Icon   { get; }

    public bool   HasIcon   => Icon is not null;

    /// <summary>True when the file the tile points at is no longer on disk.</summary>
    public bool   IsMissing { get; }

    /// <summary>Letter shown when the executable has no icon to read.</summary>
    public string Initial   { get; }

    public GameTileViewModel(GameEntry entry)
    {
        Name      = entry.Name;
        Path      = entry.Path;
        Icon      = AppIconService.Load(entry.Path);
        IsMissing = !File.Exists(entry.Path);

        string trimmed = Name.Trim();
        Initial = trimmed.Length > 0 ? char.ToUpperInvariant(trimmed[0]).ToString() : "?";
    }
}
