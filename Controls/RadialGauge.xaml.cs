using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace TyxovTools.Controls;

/// <summary>
/// 270° instrument dial — graduated tick band, amber track, amber value arc
/// and a needle. A read-out, not a control: feed it <see cref="Value"/>, and
/// the needle coasts to the new reading with a little momentum rather than
/// flicking straight to it, so live samples read as a moving instrument.
/// </summary>
public partial class RadialGauge : UserControl
{
    // The dial is authored in a fixed 100×100 design space; the call site
    // scales it. Every radius below is therefore a design constant.
    const double Cx = 50;
    const double Cy = 50;
    const double StartAngle = -135;   // bottom-left
    const double Sweep = 270;
    const double TrackRadius = 34;
    const double TickOuterRadius = 46.5;
    const double TickInnerRadius = 43;
    const double MajorTickInnerRadius = 40;
    const double NeedleRadius = 26;
    const int TickCount = 31;

    /// <summary>Dial reading, 0–100. Values outside the range are clamped.</summary>
    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(double), typeof(RadialGauge),
            new FrameworkPropertyMetadata(0.0, OnValueChanged));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <summary>
    /// The interpolated reading the needle is actually drawn at. <see cref="Value"/>
    /// is only the target; this coasts toward it, which is what gives the dial its
    /// momentum. Animated in code, never bound.
    /// </summary>
    static readonly DependencyProperty DisplayValueProperty =
        DependencyProperty.Register(nameof(DisplayValue), typeof(double), typeof(RadialGauge),
            new FrameworkPropertyMetadata(0.0, OnDisplayValueChanged));

    double DisplayValue
    {
        get => (double)GetValue(DisplayValueProperty);
        set => SetValue(DisplayValueProperty, value);
    }

    public RadialGauge()
    {
        InitializeComponent();

        Ticks.Data = BuildTicks();
        TrackArc.Data = Arc(StartAngle, Sweep);

        Loaded += (_, _) => Redraw();
    }

    static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((RadialGauge)d).Coast((double)e.NewValue);

    static void OnDisplayValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((RadialGauge)d).Redraw();

    /// <summary>
    /// Send the needle coasting to a new reading. The BackEase overshoots a
    /// touch before it settles, so a jump reads as the thing swinging in rather
    /// than flicking to the number.
    /// </summary>
    void Coast(double target)
    {
        BeginAnimation(DisplayValueProperty, new DoubleAnimation
        {
            // Starting from where the needle currently sits keeps a new sample
            // that lands mid-swing smooth instead of restarting it.
            From = DisplayValue,
            To = Math.Clamp(target, 0, 100),
            Duration = new Duration(TimeSpan.FromMilliseconds(900)),
            EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 },
            FillBehavior = FillBehavior.HoldEnd,
        });
    }

    void Redraw()
    {
        double value = Math.Clamp(DisplayValue, 0, 100);

        // Zero draws nothing rather than a round-capped dot at the start.
        ValueArc.Data = value <= 0 ? null : Arc(StartAngle, Sweep * value / 100);
        Needle.RenderTransform = new RotateTransform(StartAngle + Sweep * value / 100, Cx, Cy);
    }

    static Geometry BuildTicks()
    {
        var group = new GeometryGroup();

        for (int i = 0; i < TickCount; i++)
        {
            double angle = StartAngle + Sweep * i / (TickCount - 1);
            double inner = i % 5 == 0 ? MajorTickInnerRadius : TickInnerRadius;
            group.Children.Add(new LineGeometry(At(angle, inner), At(angle, TickOuterRadius)));
        }

        group.Freeze();
        return group;
    }

    static Geometry Arc(double fromAngle, double sweep)
    {
        var geometry = new PathGeometry();
        var figure = new PathFigure
        {
            StartPoint = At(fromAngle, TrackRadius),
            IsClosed = false,
            IsFilled = false,
        };

        figure.Segments.Add(new ArcSegment(At(fromAngle + sweep, TrackRadius),
                                           new Size(TrackRadius, TrackRadius),
                                           0,
                                           sweep > 180,
                                           SweepDirection.Clockwise,
                                           true));

        geometry.Figures.Add(figure);
        geometry.Freeze();
        return geometry;
    }

    /// <summary>Polar helper: 0° is 12 o'clock, positive angles run clockwise.</summary>
    static Point At(double degrees, double radius)
    {
        double radians = degrees * Math.PI / 180.0;
        return new Point(Cx + radius * Math.Sin(radians), Cy - radius * Math.Cos(radians));
    }
}
