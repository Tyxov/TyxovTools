using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using TyxovTools.Models;
using TyxovTools.Services;

namespace TyxovTools.Views;

/// <summary>
/// The Game Space status HUD: an ownerless, always-on-top panel docked to the
/// bottom-left of the work area, mirroring the music island on the opposite
/// corner.
///
/// It surfaces itself on its own — there is no button to press. It rises when a
/// game is launched from Game Space (so its performance is visible over the
/// game) and when the main window is minimised, and it steps out of the way
/// when the main window comes back and no game is running. Clicking the bar
/// lifts the settings deck out of it, and the deck tunes both how the bar looks
/// (its HUD tab) and how the microphone sounds (its VOICE tab).
///
/// Every reading comes from the same services the Game Space uses, so the HUD
/// can never disagree with the hub: CPU/RAM from <see cref="PerformanceService"/>
/// and frames-per-second from <see cref="FpsMonitorService"/>. A reading this
/// machine cannot provide stays "--" rather than becoming a plausible zero.
/// </summary>
public partial class GameOverlayWindow : Window
{
    // ── Singleton state (static: the overlay is one panel for the whole app) ──

    private static GameOverlayWindow? _current;

    private static bool _gameActive;
    private static string _gameName = "";
    private static int _gamePid;
    private static bool _mainMinimized;

    private const double CollapsedHeight = 76;
    private const double BarWidth        = 532;

    /// <summary>
    /// How far the bar settles past the work-area bottom at rest, so it reads as
    /// resting on the very edge rather than just above it. Only the face's empty
    /// lower margin slips off-screen.
    /// </summary>
    private const double SinkDepth = 6;

    /// <summary>
    /// How far the bar's bottom already sits past the work-area edge at rest:
    /// <see cref="SinkDepth"/> plus the frame's 1px overlap. The tuck has to
    /// clear that before anything of the face actually goes off-screen.
    /// </summary>
    private const double RestSink = SinkDepth + 1;

    /// <summary>
    /// Share of the bar left peeking above the edge when tucked. The tuck is a
    /// fraction of the bar's own height rather than a fixed depth, so the lip
    /// scales with the bar — a flat 62px buried the whole thing once the bar was
    /// scaled down. Leaves a thin lit edge, matching the music island's fold.
    /// </summary>
    private const double TuckLipFraction = 0.25;

    /// <summary>Floor on the peeking lip, so a shrunk bar keeps a grabbable edge.</summary>
    private const double TuckMinLip = 12;

    // ── Click-through (WS_EX_TRANSPARENT on the whole window) ───────────────

    private const int GWL_EXSTYLE       = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    // ── Escape hatch for click-through ──────────────────────────────────────
    // A click-through panel swallows the very click that would turn it off
    // again, so it needs a way back that does not go through the window: a
    // system-wide hotkey. Ctrl+Alt+H flips the flag from anywhere, even while
    // a full-screen game owns the pointer.

    private const int    WM_HOTKEY    = 0x0312;
    private const int    HotKeyId     = 0x7A51;
    private const uint   ModAlt       = 0x0001;
    private const uint   ModControl   = 0x0002;
    private const uint   VkH          = 0x48;

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private IntPtr _hwnd;

    // ── Live readings ───────────────────────────────────────────────────────

    private readonly PerformanceService _perf = new();
    private readonly FpsMonitorService _fps = new();
    private readonly GamingBoostService _boost = new();
    private readonly VoiceChangerService _voice = new();

    private readonly DispatcherTimer _statusTimer;
    private bool _boostBusy;
    private bool _deckOpen;
    private bool _dismissing;
    private bool _dormant;
    private bool _ready;
    private bool _clickThrough;
    private bool _clickThroughWanted;
    private double _scale = 1.0;

    private GameOverlayWindow()
    {
        InitializeComponent();

        // Returns the deck's one-line status to empty after a result has had
        // time to be read.
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer.Stop();
            Deck.SetStatus("");
        };

        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Keepers called from the rest of the app
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>Shows the HUD over a game that was just launched.</summary>
    public static void NotifyGameLaunched(string name, int pid) => OnUi(() =>
    {
        _gameActive = true;
        _gameName   = string.IsNullOrWhiteSpace(name) ? "Game" : name;
        _gamePid    = pid;

        EnsureShown();
        _current?.ApplyGame();
        _current?.WakeIfDormant();
    });

    /// <summary>Clears the active game once its process has exited.</summary>
    public static void NotifyGameExited(int pid) => OnUi(() =>
    {
        if (pid != _gamePid) return;

        _gameActive = false;
        _gamePid    = 0;

        if (_mainMinimized)
            _current?.ApplyGame();
        else
            Dismiss();
    });

    /// <summary>Follows the main window: show while minimised, hide once it returns.</summary>
    public static void NotifyMainWindowState(bool minimized) => OnUi(() =>
    {
        _mainMinimized = minimized;

        if (minimized)
        {
            EnsureShown();
            _current?.WakeIfDormant();
        }
        else if (!_gameActive)
            Dismiss();
    });

    /// <summary>Runs a keeper action on the UI thread; these can arrive from a pool thread.</summary>
    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.BeginInvoke(action);
    }

    private static void EnsureShown()
    {
        if (_current is { IsVisible: true }) return;

        _current = new GameOverlayWindow();
        _current.Show();
    }

    private static void Dismiss() => _current?.RunDismiss();

    // ═════════════════════════════════════════════════════════════════════════
    // Lifecycle
    // ═════════════════════════════════════════════════════════════════════════

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Apply the stored HUD look before the panel is first seen, then hang
        // off the bottom-left of the work area the way the music island hangs
        // flush off the top edge.
        ApplyHud(SettingsService.Current.Hud.Normalized());
        Deck.Reload();
        ApplyGame();

        _perf.SampleUpdated += OnPerf;
        _fps.SampleUpdated += OnFps;

        // The deck edits the bar; it never touches it directly. Every knob it
        // turns comes back through one of these events.
        Deck.AttachEngine(_voice);
        Deck.HeightChanged          += OnDeckHeightChanged;
        Deck.CloseRequested         += OnDeckClose;
        Deck.HideRequested          += GoDormant;
        Deck.HudChanged             += ApplyHud;
        Deck.VoiceChanged           += ApplyVoice;
        Deck.ImproveRequested       += RunBoostAsync;
        Deck.OpenGameSpaceRequested += OpenGameSpace;
        Deck.RestoreDefaultsRequested += RunRevertAsync;

        // Anchored after Width is known, so the deck can scale the panel first.
        AnchorHorizontally(SettingsService.Current.Hud.Normalized().Position);
        Top = SystemParameters.WorkArea.Bottom - Height + SinkDepth;

        Root.Opacity = 0;
        SlideTo(0, 0.4);
        FadeTo(1, 0.32);

        // Clicking the plate (but not the deck or a control) toggles the deck.
        Root.PreviewMouseLeftButtonDown += OnPanelClick;

        RegisterClickThroughHotKey();

        _ready = true;

        await _perf.StartAsync();
        await _fps.StartAsync();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_hwnd != IntPtr.Zero)
        {
            UnregisterHotKey(_hwnd, HotKeyId);
            HwndSource.FromHwnd(_hwnd)?.RemoveHook(WndProc);
            _hwnd = IntPtr.Zero;
        }

        _perf.SampleUpdated -= OnPerf;
        _fps.SampleUpdated -= OnFps;

        _perf.Dispose();
        _fps.Dispose();
        _voice.Dispose();
        _current = null;
    }

    /// <summary>Paints the deck hint from the current keeper state.</summary>
    private void ApplyGame()
    {
        // Frames-per-second is only meaningful for the launched game; the
        // service falls back to whichever process presents most when the tile
        // handed off to a launcher child process.
        _fps.TargetPid = _gamePid;

        if (_gameActive && _gameName.Length > 0 && _deckOpen)
            Deck.SetStatus($"Watching {_gameName}.");
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Live readings
    // ═════════════════════════════════════════════════════════════════════════

    private void OnPerf(PerformanceService.PerformanceSample sample)
    {
        if (!sample.IsValid) return;

        Animate(CpuGauge, sample.CpuPercent);
        Animate(RamGauge, sample.RamUsedPercent);
    }

    private void OnFps(FpsMonitorService.FpsSample sample)
    {
        // The dial is scaled by its own Maximum (144 fps), so the raw reading
        // can be fed straight in.
        Animate(FpsGauge, sample.Supported && sample.Fps is { } fps ? fps : 0);

        if (!sample.Supported && sample.Note.Length > 0 && _deckOpen)
            Deck.SetStatus(sample.Note);
    }

    /// <summary>Coasts a needle to a new reading rather than snapping to it.</summary>
    private static void Animate(Controls.HudGauge gauge, double to) =>
        gauge.BeginAnimation(Controls.HudGauge.ValueProperty,
            new DoubleAnimation(to, TimeSpan.FromMilliseconds(500))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });

    // ═════════════════════════════════════════════════════════════════════════
    // The bar reflects the HUD tab, live
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>Lands a HUD preference on the bar the moment it is changed.</summary>
    private void ApplyHud(HudSettings hud)
    {
        // Metrics: a disabled chip hides its gauge and leaves the slot empty.
        FpsGauge.Visibility = hud.ShowFps ? Visibility.Visible : Visibility.Collapsed;
        RamGauge.Visibility = hud.ShowRam ? Visibility.Visible : Visibility.Collapsed;
        CpuGauge.Visibility = hud.ShowCpu ? Visibility.Visible : Visibility.Collapsed;

        // Glass: how solid the bar's own face reads.
        Glass.Opacity = Math.Clamp(hud.GlassOpacity, 30, 100) / 100.0;

        // Scale: the whole panel, pivoting on its bottom-left corner. The frame
        // is never resized to match — a layered window rebuilds its surface on
        // every resize, which is what made the bar flicker mid-drag, and a frame
        // traced tight to the bar is what clipped the deck once scaled up.
        _scale = Math.Clamp(hud.Scale, 50, 150) / 100.0;
        RootScale.ScaleX = RootScale.ScaleY = _scale;
        AnchorHorizontally(hud.Position);

        // Refresh cadence.
        _perf.IntervalSeconds = hud.RefreshSeconds;
        _fps.IntervalSeconds  = hud.RefreshSeconds;

        // Red alert above the threshold.
        FpsGauge.RedAlert = RamGauge.RedAlert = CpuGauge.RedAlert = hud.RedAlert;

        // Start with Windows: only touch the registry when it actually differs.
        if (hud.StartWithWindows != StartupRegistrationService.IsEnabled())
            StartupRegistrationService.Apply(hud.StartWithWindows);

        // Click-through is held off while the deck is open, so the panel that
        // owns the toggle can always be operated.
        _clickThroughWanted = hud.ClickThrough;
        ApplyClickThrough(_clickThroughWanted && !_deckOpen);
    }

    /// <summary>Re-anchors the bar along the work area for Left / Center / Right.</summary>
    private void AnchorHorizontally(string position)
    {
        var work = SystemParameters.WorkArea;
        double barWidth = BarWidth * _scale;

        Left = position switch
        {
            "Center" => work.Left + (work.Width - barWidth) / 2,
            "Right"  => work.Right - barWidth,
            _        => work.Left,
        };
    }

    /// <summary>Lets the mouse fall through the panel (or takes it back) at runtime.</summary>
    private void ApplyClickThrough(bool on)
    {
        // Restyling a window is a frame change, and this runs on every tick of a
        // scale drag — so only touch it when the flag actually flips.
        if (on == _clickThrough) return;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        int style = GetWindowLong(hwnd, GWL_EXSTYLE);
        style = on ? style | WS_EX_TRANSPARENT : style & ~WS_EX_TRANSPARENT;
        SetWindowLong(hwnd, GWL_EXSTYLE, style);
        _clickThrough = on;
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Click-through escape hatch (Ctrl+Alt+H)
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>Hooks the window and claims the global click-through hotkey.</summary>
    private void RegisterClickThroughHotKey()
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        if (_hwnd == IntPtr.Zero) return;

        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        RegisterHotKey(_hwnd, HotKeyId, ModControl | ModAlt, VkH);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotKeyId)
        {
            ToggleClickThrough();
            handled = true;
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// Flips click-through from outside the window. This is the one control
    /// that cannot live inside a click-through panel: once the flag is on, no
    /// click reaches the deck to turn it back off, so it hangs off Ctrl+Alt+H.
    /// </summary>
    private void ToggleClickThrough()
    {
        var settings = SettingsService.Current;
        settings.Hud.ClickThrough = !settings.Hud.ClickThrough;
        SettingsService.Instance.Save(settings, out _);

        // A hotkey press is an explicit "give me the HUD back", so bring it
        // into view and never leave it behind the click-through flag.
        WakeIfDormant();
        _clickThroughWanted = settings.Hud.ClickThrough;
        ApplyClickThrough(_clickThroughWanted && !_deckOpen);

        Deck.Reload();
        Deck.SetStatus(settings.Hud.ClickThrough
            ? "Click-through on — press Ctrl+Alt+H to take clicks back."
            : "Click-through off — the HUD takes clicks again.");
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Voice changer plumbing
    // ═════════════════════════════════════════════════════════════════════════

    /// <summary>Hands a voice preference to the engine: start, stop or retune it.</summary>
    private void ApplyVoice(VoiceSettings voice)
    {
        try
        {
            if (voice.Enabled && !_voice.IsRunning)
                _voice.Start(voice);
            else
                _voice.Apply(voice);
        }
        catch (Exception ex)
        {
            Deck.SetStatus("The voice changer could not start: " + ex.Message);
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Action deck
    // ═════════════════════════════════════════════════════════════════════════

    private void OnPanelClick(object sender, MouseButtonEventArgs e)
    {
        // Anything inside the deck belongs to the deck; a click there must not
        // fold it shut.
        if (IsInsideDeck(e.OriginalSource as DependencyObject)) return;

        // A click on the tucked lip is a "show me" gesture, not a menu toggle.
        if (_dormant)
        {
            Wake();
            e.Handled = true;
            return;
        }

        SetDeck(!_deckOpen);
    }

    private bool IsInsideDeck(DependencyObject? node)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, Deck)) return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LocalLogicalParent(node);
        }
        return false;
    }

    private static DependencyObject? LocalLogicalParent(DependencyObject node) =>
        node is FrameworkElement fe ? fe.Parent : null;

    private void OnDeckClose() => SetDeck(false);

    private void OnDeckHeightChanged(double height)
    {
        if (_deckOpen) AnimateDeck(height);
    }

    private void SetDeck(bool open)
    {
        _deckOpen = open;

        // While the deck is open the panel must swallow clicks so the controls
        // can be used; the stored click-through preference resumes once it folds.
        ApplyClickThrough(!open && _clickThroughWanted);

        if (open)
        {
            Deck.Reload();
            Deck.Open();
        }

        double seconds = open ? 0.32 : 0.28;
        double deckHeight = open ? Deck.RequiredHeight : 0;

        Root.BeginAnimation(HeightProperty, Grow(CollapsedHeight + deckHeight, seconds));
        Deck.BeginAnimation(HeightProperty, Grow(deckHeight, seconds));
        Deck.BeginAnimation(OpacityProperty, Grow(open ? 1 : 0, open ? 0.24 : 0.18));
    }

    /// <summary>Keeps the window welded to the bar as the deck's height changes.</summary>
    private void AnimateDeck(double deckHeight)
    {
        Root.BeginAnimation(HeightProperty, Grow(CollapsedHeight + deckHeight, 0.22));
        Deck.BeginAnimation(HeightProperty, Grow(deckHeight, 0.22));
    }

    private static DoubleAnimation Grow(double to, double seconds) =>
        new(to, TimeSpan.FromSeconds(seconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

    // ── Rest / wake ─────────────────────────────────────────────────────────
    // Hide does not close the HUD the way restoring the main window does. Like
    // the music island folding into the top edge, it slips down into the
    // bottom-left corner, dimmed, leaving a thin lip — a click brings it back.

    private void GoDormant()
    {
        if (_dormant || _dismissing) return;

        _dormant = true;
        SetDeck(false);
        SlideTo(TuckDepth(), 0.5);
        FadeTo(0.35, 0.5);
    }

    /// <summary>
    /// How far to slide the bar down when tucking. Sinks the bar by its own
    /// height less the lip that should stay visible, and less the depth it
    /// already rests past the edge — so the same share always peeks out,
    /// whatever the scale.
    /// </summary>
    private double TuckDepth()
    {
        double barHeight = CollapsedHeight * _scale;
        double lip = Math.Max(barHeight * TuckLipFraction, TuckMinLip);
        return Math.Max(0, barHeight - RestSink - lip);
    }

    private void Wake()
    {
        if (!_dormant) return;

        _dormant = false;
        SlideTo(0, 0.45);
        FadeTo(1, 0.4);
        SetDeck(true);
    }

    /// <summary>Springs a tucked panel back open when a keeper asks for it.</summary>
    private void WakeIfDormant()
    {
        if (_dormant) Wake();
    }

    /// <summary>Slides the panel down out of the corner, fades it, then closes.</summary>
    private void RunDismiss()
    {
        if (_dismissing) return;
        _dismissing = true;

        _dormant = false;
        _statusTimer.Stop();
        SetDeck(false);

        SlideTo(76, 0.3);

        var fade = new DoubleAnimation(0, TimeSpan.FromSeconds(0.26))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        fade.Completed += (_, _) => Close();
        Root.BeginAnimation(OpacityProperty, fade);
    }

    private void SlideTo(double y, double seconds) =>
        Slide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(y, TimeSpan.FromSeconds(seconds))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });

    private void FadeTo(double opacity, double seconds) =>
        Root.BeginAnimation(OpacityProperty,
            new DoubleAnimation(opacity, TimeSpan.FromSeconds(seconds))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });

    // ═════════════════════════════════════════════════════════════════════════
    // Boost actions — the same engine the Game Space uses
    // ═════════════════════════════════════════════════════════════════════════

    private async void RunBoostAsync()
    {
        if (_boostBusy || !_ready) return;

        _boostBusy = true;
        Deck.Busy = true;
        Deck.SetStatus("Reading this machine's hardware…");

        try
        {
            var hardware = await Task.Run(() => new HardwareProfileService().Detect());

            var stored = SettingsService.Current.GamingProfile;
            var profile = stored.Length > 0
                ? PerformanceProfiles.Parse(stored)
                : hardware.Assessment.RecommendedProfile;

            var catalogue = await Task.Run(() => _boost.BuildCatalogue(profile, hardware));
            var wanted    = BoostRecommendations.For(profile);

            var pending = catalogue
                .Where(i => i.CanApply && wanted.Contains(i.Id))
                .Select(i => i.Id)
                .ToList();

            if (pending.Count == 0)
            {
                Deck.SetStatus("Nothing to apply — every change this tier wants is already in " +
                               "place, or needs administrator rights.");
                return;
            }

            Deck.SetStatus($"Applying the {PerformanceProfiles.NameOf(profile)} boost…");

            var outcome = await Task.Run(() => _boost.Apply(pending, profile, hardware));
            Deck.SetStatus(outcome.Message);
        }
        catch (Exception ex)
        {
            Deck.SetStatus("The boost failed: " + ex.Message);
        }
        finally
        {
            _boostBusy = false;
            Deck.Busy = false;
            _statusTimer.Start();
        }
    }

    private async void RunRevertAsync()
    {
        if (_boostBusy || !_ready) return;
        if (!_boost.HasAppliedChanges) return;

        _boostBusy = true;
        Deck.Busy = true;

        try
        {
            var outcome = await Task.Run(() => _boost.Revert());
            Deck.SetStatus(outcome.Message);
        }
        catch (Exception ex)
        {
            Deck.SetStatus("Could not restore: " + ex.Message);
        }
        finally
        {
            _boostBusy = false;
            Deck.Busy = false;
            _statusTimer.Start();
        }
    }

    /// <summary>Brings the main window back and shows the Game Space hub.</summary>
    private void OpenGameSpace()
    {
        foreach (Window window in Application.Current.Windows)
        {
            if (window is not MainWindow main) continue;

            if (main.DataContext is ViewModels.MainViewModel vm)
                vm.CurrentPage = "Gaming";

            if (main.WindowState == WindowState.Minimized)
                main.WindowState = WindowState.Normal;

            main.Activate();
            break;
        }
    }
}
