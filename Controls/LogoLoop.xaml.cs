using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace TyxovTools.Controls;

/// <summary>
/// Loops the loader-logo animation from a baked sprite-sheet.
/// <para>
/// The source clip was an orange glow on a pure-black background. WPF cannot
/// carry video alpha, and neither a <c>ShaderEffect</c> nor a screen grab can
/// key a <c>MediaElement</c> — the video surface composites outside the
/// retained-mode render. So the key happens offline instead: the clip is
/// exported to a grid of frames, black already keyed to transparent, and this
/// control steps the brush's <see cref="System.Windows.Media.ImageBrush.Viewbox"/>
/// across that grid on a timer.
/// </para>
/// </summary>
public partial class LogoLoop : UserControl
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(Uri), typeof(LogoLoop),
        new PropertyMetadata(null, OnSourceChanged));

    /// <summary>Frames actually present in the sheet (trailing grid cells may
    /// be empty padding and must not be shown).</summary>
    public static readonly DependencyProperty FrameCountProperty = DependencyProperty.Register(
        nameof(FrameCount), typeof(int), typeof(LogoLoop),
        new PropertyMetadata(1, OnLayoutChanged));

    /// <summary>Cells per row in the sheet.</summary>
    public static readonly DependencyProperty ColumnsProperty = DependencyProperty.Register(
        nameof(Columns), typeof(int), typeof(LogoLoop),
        new PropertyMetadata(1, OnLayoutChanged));

    private static readonly DependencyProperty FpsProperty = DependencyProperty.Register(
        nameof(Fps), typeof(double), typeof(LogoLoop),
        new PropertyMetadata(30.0));

    public LogoLoop()
    {
        InitializeComponent();
        Loaded += (_, _) => Start();
        Unloaded += (_, _) => Stop();
    }

    public Uri? Source
    {
        get => (Uri?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public int FrameCount
    {
        get => (int)GetValue(FrameCountProperty);
        set => SetValue(FrameCountProperty, value);
    }

    public int Columns
    {
        get => (int)GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    public double Fps
    {
        get => (double)GetValue(FpsProperty);
        set => SetValue(FpsProperty, value);
    }

    private DispatcherTimer? _timer;
    private int _frame;

    /// <summary>Restarts the loop from the first frame.</summary>
    public void Play()
    {
        _frame = 0;
        ApplyFrame();
        Start();
    }

    public void Stop()
    {
        _timer?.Stop();
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var loop = (LogoLoop)d;
        var uri = (Uri?)e.NewValue;
        loop.Sheet.ImageSource = uri is null ? null : new BitmapImage(ToPackUri(uri));
        loop._frame = 0;
        loop.ApplyFrame();
    }

    // The sheets ship as assembly resources, so a site-relative path from XAML
    // has to be promoted to its pack URI — a bare "Assets/..." would be
    // resolved by BitmapImage against the app root and miss the resource.
    private static Uri ToPackUri(Uri uri) =>
        uri.IsAbsoluteUri
            ? uri
            : new Uri("pack://application:,,,/" + uri.OriginalString.TrimStart('/'), UriKind.Absolute);

    private static void OnLayoutChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((LogoLoop)d).ApplyFrame();
    }

    private void Start()
    {
        if (Source is null || FrameCount < 2)
        {
            return;
        }

        _timer ??= new DispatcherTimer(DispatcherPriority.Render);
        _timer.Interval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1.0, Fps));
        _timer.Tick -= OnTick;
        _timer.Tick += OnTick;
        _timer.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        _frame = (_frame + 1) % Math.Max(1, FrameCount);
        ApplyFrame();
    }

    private void ApplyFrame()
    {
        var cols = Math.Max(1, Columns);
        var rows = Math.Max(1, (int)Math.Ceiling(Math.Max(1, FrameCount) / (double)cols));
        var col = _frame % cols;
        var row = _frame / cols;

        Sheet.Viewbox = new Rect(
            col / (double)cols,
            row / (double)rows,
            1.0 / cols,
            1.0 / rows);
    }
}
