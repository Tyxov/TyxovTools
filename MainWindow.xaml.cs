using System.Windows;
using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Navigation;
using System.Windows.Threading;
using System.Windows.Interop;
using System.Runtime.InteropServices;
using TyxovTools.ViewModels;
using TyxovTools.Views;
using TyxovTools.Services;

namespace TyxovTools;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    // Pages are cached instances, not Frame navigations. Each page creates its
    // view-model inline in XAML, so the page owns its VM: keeping the instance
    // alive keeps any running work alive too (a Cleaner scan, a Compressor run)
    // when the user switches tabs. Frame.Navigate used to rebuild the page —
    // and its VM — on every switch, throwing away in-flight work and paying the
    // build cost on the UI thread during the very animation that should be
    // smooth. One host per key, built lazily, reused forever after.
    //
    // A Page may only be parented by a Window or a Frame, so each cached page
    // lives inside its own chrome-less Frame; that Frame is what we slide.
    private readonly Dictionary<string, Frame> _hosts = new();

    private static readonly TimeSpan TransitionDuration = TimeSpan.FromMilliseconds(220);

    private Frame? _current;
    private string _currentKey = "";

    // ── Update notice ───────────────────────────────────────────────────────
    // A newer release found by the startup check, held until the user acts on
    // it. Null means "nothing to report", which is also how an offline machine
    // reads, so the pill simply never appears.
    private readonly UpdateService _updates = new();
    private UpdateService.Release? _pendingUpdate;
    private bool _updating;

    public MainWindow()
    {
        try
        {
            InitializeComponent();
            _vm = (MainViewModel)DataContext;
            _vm.PropertyChanged += OnCurrentPageChanged;
            StateChanged += OnWindowStateChanged;
            SourceInitialized += OnSourceInitialized;
            SizeChanged += (_, _) => ApplyWindowCorners();
            Navigate(_vm.CurrentPage);

            // The sidebar brand mark is a looping clip; start it once the
            // element is in the visual tree so MediaElement has resolved its
            // source.
            Loaded += (_, _) =>
            {
                TitleMark.Play();
                WarmUpHosts();
                _ = CheckForUpdatesAsync();
            };
        }
        catch (Exception ex)
        {
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "startup-error.log"),
                $"MainWindow constructor exception:\n{ex}");
            MessageBox.Show(
                $"MainWindow init failed:\n\n{ex.Message}",
                "Tyxov Tools — Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            throw;
        }
    }

    private void OnCurrentPageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentPage))
            Navigate(_vm.CurrentPage);
    }

    // ── Native window material (Windows 11) ─────────────────────────────────
    // WindowStyle=None hands us the whole frame, but the OS still owns the
    // outer shape. These attributes round the HWND and match the system
    // surfaces to the app's theme. All are no-ops on older Windows.

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE   = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE  = 33;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;

            int dark = IsDarkTheme() ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            int round = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        }
        catch
        {
            // Pre-Windows-11 (or DWM unavailable): keep the square frame.
        }

        // The DWM corner preference above is a no-op before Windows 11, so cut
        // the silhouette ourselves as well.
        ApplyWindowCorners();
    }

    // ── Rounded window corners ──────────────────────────────────────────────
    // Windows 10 has no rounded-window API (DWMWA_WINDOW_CORNER_PREFERENCE is
    // Windows 11+), so the outer shape is cut with a rounded window region
    // instead. That keeps WindowChrome, GPU acceleration and native resize —
    // only the silhouette changes. Regions are hard-edged, so the curve is a
    // touch soft compared with an antialiased window, and the corners go square
    // when maximised, which is how ordinary apps behave.

    private const int CornerRadiusDip = 14;

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom,
                                                    int ellipseWidth, int ellipseHeight);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr hRegion, bool redraw);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    private struct RECT { public int Left, Top, Right, Bottom; }

    private void ApplyWindowCorners()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;                                 // not realised yet

        // A maximised window fills the screen; rounding there would shave the
        // screen edge, so fall back to the square frame the OS handed us.
        if (WindowState == WindowState.Maximized)
        {
            SetWindowRgn(hwnd, IntPtr.Zero, true);
            return;
        }

        if (!GetWindowRect(hwnd, out var r))
            return;

        // Working in physical pixels: the region is applied at the OS level.
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int radius = (int)Math.Round(CornerRadiusDip * scale);
        int width  = r.Right - r.Left;
        int height = r.Bottom - r.Top;

        // The +1 keeps the far edge inclusive (round-rect regions are exclusive
        // on the right/bottom), and the doubled radius is the region API's
        // ellipse width/height, not the corner radius.
        IntPtr region = CreateRoundRectRgn(0, 0, width + 1, height + 1,
                                           radius * 2, radius * 2);

        // SetWindowRgn takes ownership of the region only when it succeeds.
        if (SetWindowRgn(hwnd, region, true) == 0)
            DeleteObject(region);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ApplyWindowCorners();                       // radius is DPI-scaled
    }

    private bool IsDarkTheme()
    {
        // Derive from the live theme resource rather than a cached flag, so
        // the title bar follows a runtime light/dark switch.
        if (TryFindResource("BackgroundBrush") is SolidColorBrush b)
            return (0.299 * b.Color.R + 0.587 * b.Color.G + 0.114 * b.Color.B) < 128;
        return true;
    }

    // ── Custom window chrome ────────────────────────────────────────────────

    private void OnMinimiseClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    // ── Update notice ───────────────────────────────────────────────────────
    // A quiet background check against the GitHub release feed. Whatever comes
    // back — a new version, no new version, or a network that never answered —
    // the app carries on; only a genuine newer release lights the pill.

    private async Task CheckForUpdatesAsync()
    {
        var release = await _updates.CheckAsync();
        if (release is null) return;

        _pendingUpdate = release;
        UpdateText.Text = $"v{release.Version} is available";
        UpdatePill.Visibility = Visibility.Visible;
    }

    private void OnUpdateDismissClick(object sender, RoutedEventArgs e) =>
        UpdatePill.Visibility = Visibility.Collapsed;

    private async void OnUpdateNowClick(object sender, RoutedEventArgs e)
    {
        if (_updating || _pendingUpdate is null) return;

        _updating = true;
        UpdateNowButton.IsEnabled = false;
        UpdateText.Text = "Downloading update…";

        try
        {
            string setup = await _updates.DownloadAsync(_pendingUpdate);

            UpdateText.Text = "Installing — the app will restart";

            // The wizard closes this copy and relaunches the new one, so there
            // is nothing left to do but hand over and step aside.
            UpdateService.RunInstaller(setup);
            Application.Current.Shutdown();
        }
        catch
        {
            // Download or launch failed. Clear the busy state and point the
            // user at the release page rather than retrying behind their back.
            _updating = false;
            UpdateNowButton.IsEnabled = true;
            UpdateText.Text = "Update failed — open the releases page";
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        ApplyWindowCorners();                       // square when maximised

        // The Game Space status HUD docks to the desktop while the app is out of
        // the way, and steps aside once the window is back (unless a game is
        // still running, in which case it stays with the game).
        GameOverlayWindow.NotifyMainWindowState(WindowState == WindowState.Minimized);

        // A maximised window has no room for a transparent ring, so drop the
        // 12px inset and hide the corner art: the GUI fills the screen and the
        // OS-supplied frame edges the window instead.
        bool max = WindowState == WindowState.Maximized;
        WindowShell.Margin = new Thickness(max ? 0 : 12);
        CornerTopLeft.Visibility = CornerBottomRight.Visibility =
            max ? Visibility.Collapsed : Visibility.Visible;
    }

    // A nav row expands for pointer hover *and* keyboard focus, so a row that
    // was clicked (and therefore focused) would stay open after the pointer
    // moved away. Drop that keyboard focus on mouse-leave so a clicked row
    // collapses the same way a merely hovered one does.
    //
    // Leaving also clears the click's IsExpanded suppression (below), which is
    // a local value and would otherwise pin the row shut for good.
    private void OnNavItemMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not Button button)
            return;

        button.ClearValue(NavMotion.IsExpandedProperty);

        if (button.IsKeyboardFocusWithin)
            Keyboard.ClearFocus();
    }

    // Clicking a row navigates, then the row shuts at once: the pointer is
    // still resting on the row, so hover alone would hold it open and the user
    // is left staring at a pill they have already chosen. Setting the flag as a
    // *local* value outranks the Style's hover/focus triggers (local value
    // beats style triggers in the property system), which is what lets the row
    // collapse while the pointer is still over it. The leave/lost-focus
    // handlers clear that value so the next visit expands normally.
    private void OnNavItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button button)
            NavMotion.SetIsExpanded(button, false);
    }

    // Keyboard users activate with Enter/Space, which raises Click too; drop the
    // suppression once focus moves on so the row is not stuck collapsed.
    private void OnNavItemLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is Button button)
            button.ClearValue(NavMotion.IsExpandedProperty);
    }

    // ── Page host ─────────────────────────────────────────────────────────────

    private Frame GetOrCreateHost(string key)
    {
        if (_hosts.TryGetValue(key, out var existing))
            return existing;

        Page page = key switch
        {
            "Gaming"          => new GamingPage(),
            "Optimizer"       => new OptimizerPage(),
            "Compressor"      => new CompressorPage(),
            "Cleaner"         => new CleanerPage(),
            "SoftwareManager" => new SoftwareManagerPage(),
            "SafetyCenter"    => new SafetyCenterPage(),
            "Settings"        => new SettingsPage(),
            _                 => new DashboardPage()
        };

        var host = new Frame
        {
            NavigationUIVisibility = NavigationUIVisibility.Hidden,
            Background             = Brushes.Transparent,
            BorderThickness        = new Thickness(0),
            Focusable              = false,
            Content                = page
        };

        _hosts[key] = host;
        return host;
    }

    // Build every page's host ahead of the first click. GetOrCreateHost parses
    // BAML and constructs the page + its view-model on the UI thread, so doing
    // it lazily meant the *first* visit to each tab paid that cost mid-click —
    // the stall the user feels as a delayed tab switch. Here it is paid once,
    // at idle after start-up, one page per idle turn so start-up itself is
    // never blocked by the whole set. Each host is also measured/arranged at
    // the host size so its templates and layout are already realised when it
    // is first shown.
    private void WarmUpHosts()
    {
        string[] keys =
        {
            "Dashboard", "Gaming", "Optimizer", "Compressor",
            "Cleaner", "SoftwareManager", "SafetyCenter", "Settings"
        };

        int i = 0;
        Dispatcher.BeginInvoke(new Action(Step), DispatcherPriority.ApplicationIdle);

        void Step()
        {
            if (i < keys.Length)
            {
                try
                {
                    var host = GetOrCreateHost(keys[i++]);

                    if (host.Parent is null && !PageHost.Children.Contains(host))
                    {
                        double w = PageHost.ActualWidth;
                        double h = PageHost.ActualHeight;
                        if (w > 0 && h > 0)
                        {
                            var size = new Size(w, h);
                            host.Measure(size);
                            host.Arrange(new Rect(size));
                        }
                    }
                }
                catch
                {
                    // Warm-up is best-effort; a failure just means the page is
                    // built on first click the way it used to be.
                }

                Dispatcher.BeginInvoke(new Action(Step), DispatcherPriority.ApplicationIdle);
            }
        }
    }

    private void Navigate(string page)
    {
        var next = GetOrCreateHost(page);

        // Re-selecting the current tab is a no-op — no rebuild, no re-animate.
        if (ReferenceEquals(next, _current))
            return;

        Frame? previous = _current;

        _currentKey = page;
        _current = next;

        // Drop any stragglers left by a transition that a faster click
        // interrupted, so at most two hosts are ever in the visual tree.
        for (int i = PageHost.Children.Count - 1; i >= 0; i--)
        {
            if (PageHost.Children[i] is Frame f &&
                !ReferenceEquals(f, previous) &&
                !ReferenceEquals(f, next))
            {
                PageHost.Children.RemoveAt(i);
                Reset(f);
            }
        }

        Panel.SetZIndex(next, 1);
        if (previous is not null)
            Panel.SetZIndex(previous, 0);

        if (!PageHost.Children.Contains(next))
            PageHost.Children.Add(next);

        // Scale from the centre so the page zooms about its middle.
        next.RenderTransformOrigin = new Point(0.5, 0.5);
        if (previous is not null)
            previous.RenderTransformOrigin = new Point(0.5, 0.5);

        // Cache each page as a single bitmap for the transition. Opacity and
        // scale then run on the compositor against one pre-rasterised layer
        // each, instead of WPF re-rendering every page's whole visual tree on
        // every frame — that per-frame re-render is what made the old slide
        // stutter on dense pages (Software Manager).
        next.CacheMode = new BitmapCache();
        if (previous is not null)
            previous.CacheMode = new BitmapCache();

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        // Incoming page: cross-dissolves in while growing from a touch smaller,
        // so it reads as settling into depth rather than sliding on rails.
        var inScale = EnsureScale(next);
        next.BeginAnimation(OpacityProperty, null);
        inScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        inScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        next.Opacity  = 1;
        inScale.ScaleX = 1;
        inScale.ScaleY = 1;

        var inFade = new DoubleAnimation(0, 1, TransitionDuration) { EasingFunction = ease };
        inFade.Completed += (_, _) =>
        {
            // Hand the settled page back to live rendering: a cached layer is
            // frozen (and loses ClearType), so it must not outlive the fade.
            if (ReferenceEquals(_current, next))
                next.CacheMode = null;
        };
        next.BeginAnimation(OpacityProperty, inFade);
        inScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.97, 1, TransitionDuration) { EasingFunction = ease });
        inScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.97, 1, TransitionDuration) { EasingFunction = ease });

        // Outgoing page (kept live underneath, no snapshot needed) fades while
        // expanding away, then leaves the tree.
        if (previous is not null)
        {
            var outScale = EnsureScale(previous);
            previous.BeginAnimation(OpacityProperty, null);
            outScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            outScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            previous.Opacity = 1;
            outScale.ScaleX  = 1;
            outScale.ScaleY  = 1;

            outScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(1, 1.03, TransitionDuration) { EasingFunction = ease });
            outScale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(1, 1.03, TransitionDuration) { EasingFunction = ease });

            var fade = new DoubleAnimation(1, 0, TransitionDuration) { EasingFunction = ease };
            fade.Completed += (_, _) =>
            {
                // Retire it only if it is still the outgoing page — a newer
                // navigation may have already reused or removed it.
                if (!ReferenceEquals(_current, previous) && PageHost.Children.Contains(previous))
                {
                    PageHost.Children.Remove(previous);
                    Reset(previous);
                }
                previous.CacheMode = null;
            };
            previous.BeginAnimation(OpacityProperty, fade);
        }
    }

    private static ScaleTransform EnsureScale(FrameworkElement element)
    {
        if (element.RenderTransform is ScaleTransform existing)
            return existing;

        var transform = new ScaleTransform(1, 1);
        element.RenderTransform = transform;
        return transform;
    }

    private static void Reset(FrameworkElement element)
    {
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = 1;

        if (element.RenderTransform is ScaleTransform t)
        {
            t.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            t.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            t.ScaleX = 1;
            t.ScaleY = 1;
        }
    }
}

/// <summary>
/// Attached flag the sidebar rows use to animate their selection pill. The
/// "which row is selected" comparison lives in a Style trigger (it needs the
/// button's DataContext and Tag), but a ControlTemplate trigger cannot see
/// either — so the Style pushes the result onto this flag, which the template
/// can trigger on to fade and spring the pill in and out.
/// </summary>
public static class NavMotion
{
    public static readonly DependencyProperty IsActiveProperty =
        DependencyProperty.RegisterAttached(
            "IsActive", typeof(bool), typeof(NavMotion),
            new PropertyMetadata(false));

    public static bool GetIsActive(DependencyObject d) => (bool)d.GetValue(IsActiveProperty);

    public static void SetIsActive(DependencyObject d, bool value) => d.SetValue(IsActiveProperty, value);

    /// <summary>
    /// True while a sidebar row should be grown open (pointer over it, or it
    /// holds keyboard focus). The Style ORs those two inputs onto this flag
    /// because a ControlTemplate trigger can see neither, and the template
    /// then widens the row and fades its name in.
    /// </summary>
    public static readonly DependencyProperty IsExpandedProperty =
        DependencyProperty.RegisterAttached(
            "IsExpanded", typeof(bool), typeof(NavMotion),
            new PropertyMetadata(false));

    public static bool GetIsExpanded(DependencyObject d) => (bool)d.GetValue(IsExpandedProperty);

    public static void SetIsExpanded(DependencyObject d, bool value) => d.SetValue(IsExpandedProperty, value);

    /// <summary>
    /// Flips the row's rhombus to lean the other way. Set on alternating rows
    /// so the rail reads as a zig-zag; the template swaps each tile's skew to
    /// +12 when this is true, mirroring the default -12.
    /// </summary>
    public static readonly DependencyProperty MirrorProperty =
        DependencyProperty.RegisterAttached(
            "Mirror", typeof(bool), typeof(NavMotion),
            new PropertyMetadata(false));

    public static bool GetMirror(DependencyObject d) => (bool)d.GetValue(MirrorProperty);

    public static void SetMirror(DependencyObject d, bool value) => d.SetValue(MirrorProperty, value);

    /// <summary>
    /// The row's identity colour, painted as tinted glass by the template: the
    /// rest slab takes it faintly, the hover and active pills take it at full
    /// strength, and the idle glyph is filled with it. Set per button, so each
    /// tab carries its own colour through every state.
    /// </summary>
    public static readonly DependencyProperty TintProperty =
        DependencyProperty.RegisterAttached(
            "Tint", typeof(Brush), typeof(NavMotion),
            new PropertyMetadata(null));

    public static Brush? GetTint(DependencyObject d) => (Brush?)d.GetValue(TintProperty);

    public static void SetTint(DependencyObject d, Brush? value) => d.SetValue(TintProperty, value);
}
