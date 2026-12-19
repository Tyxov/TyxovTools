using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace TyxovTools.Controls;

/// <summary>
/// Slim gaming gauge: a borderless ring — graduated ticks, a muted empty track,
/// a glowing value arc and a needle — with its label and a large read-out stacked
/// to the right of the ring. Draws itself straight into the DrawingContext, so
/// there are no image assets and no plate behind the meters.
///
/// Authored against its own height: the ring takes the full height, everything
/// else hangs off that, so the call site only has to give it a size.
/// </summary>
public class HudGauge : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(HudGauge),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(HudGauge),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(HudGauge),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SuffixProperty = DependencyProperty.Register(
        nameof(Suffix), typeof(string), typeof(HudGauge),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>When on, the arc and the reading glow red once the value
    /// passes <see cref="AlertFraction"/> — the "red alert" the deck offers.</summary>
    public static readonly DependencyProperty RedAlertProperty = DependencyProperty.Register(
        nameof(RedAlert), typeof(bool), typeof(HudGauge),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Fraction of <see cref="Maximum"/> at which the red alert trips.</summary>
    public static readonly DependencyProperty AlertFractionProperty = DependencyProperty.Register(
        nameof(AlertFraction), typeof(double), typeof(HudGauge),
        new FrameworkPropertyMetadata(0.85, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public string Suffix { get => (string)GetValue(SuffixProperty); set => SetValue(SuffixProperty, value); }
    public bool RedAlert { get => (bool)GetValue(RedAlertProperty); set => SetValue(RedAlertProperty, value); }
    public double AlertFraction { get => (double)GetValue(AlertFractionProperty); set => SetValue(AlertFractionProperty, value); }

    // ── Palette hierarchy ───────────────────────────────────────────────────
    // Primary   #FF6A00  the live arc and its glow
    // Highlight #FFB020  label, major ticks, hub
    // Muted     #7A3A00  empty track and inner ring, #A64B00 for minor ticks
    // Text      #F2F2F2  the big read-out and the needle

    static Brush B(byte r, byte g, byte b, byte a = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    static readonly Brush Primary       = B(0xFF, 0x6A, 0x00);
    static readonly Brush PrimaryGlow   = B(0xFF, 0x6A, 0x00, 0x66);
    static readonly Brush Highlight     = B(0xFF, 0xB0, 0x20);
    static readonly Brush HighlightTick = B(0xFF, 0xB0, 0x20, 0xF2);
    static readonly Brush MutedTrack    = B(0x7A, 0x3A, 0x00, 0x8C);
    static readonly Brush MutedRing     = B(0x7A, 0x3A, 0x00, 0x99);
    static readonly Brush MinorTick     = B(0xA6, 0x4B, 0x00, 0xE6);
    static readonly Brush TextBrush     = B(0xF2, 0xF2, 0xF2);

    // Red alert: the one place a second colour is allowed, and only past the
    // threshold the deck sets — matches the app's danger red.
    static readonly Brush AlertArc     = B(0xF0, 0x47, 0x5F);
    static readonly Brush AlertGlow    = B(0xF0, 0x47, 0x5F, 0x66);
    static readonly Brush AlertText    = B(0xFF, 0x5E, 0x74);

    static readonly Typeface Face = new(new FontFamily("Segoe UI"),
        FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    const double StartAngle = 135;   // bottom-left, in screen coordinates
    const double SweepAngle = 270;   // clockwise, up over the top to bottom-right

    static Point Pt(Point c, double r, double deg)
    {
        double a = deg * Math.PI / 180.0;
        return new Point(c.X + r * Math.Cos(a), c.Y + r * Math.Sin(a));
    }

    static Geometry Arc(Point c, double r, double a0, double a1)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(Pt(c, r, a0), false, false);
            ctx.ArcTo(Pt(c, r, a1), new Size(r, r), 0, a1 - a0 > 180, SweepDirection.Clockwise, true, false);
        }
        g.Freeze();
        return g;
    }

    FormattedText Make(string text, double size, Brush brush) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, size, brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

    /// <summary>Left-aligned text, vertically centred on <paramref name="cy"/>.</summary>
    void DrawLeft(DrawingContext dc, string text, double size, Brush brush, double x, double cy)
    {
        var ft = Make(text, size, brush);
        dc.DrawText(ft, new Point(x, cy - ft.Height / 2));
    }

    /// <summary>
    /// Left-aligned text with extra letter spacing. FormattedText carries no
    /// tracking of its own, so the glyphs are laid out one at a time.
    /// </summary>
    void DrawSpaced(DrawingContext dc, string text, double size, Brush brush, double x, double cy, double spacing)
    {
        foreach (char ch in text)
        {
            var ft = Make(ch.ToString(), size, brush);
            dc.DrawText(ft, new Point(x, cy - ft.Height / 2));
            x += ft.WidthIncludingTrailingWhitespace + spacing;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double h = ActualHeight;
        double r = h / 2 - 10;
        if (r <= 0) return;

        var c = new Point(r + 6, h / 2);
        double frac = Math.Clamp(Value / (Maximum <= 0 ? 1 : Maximum), 0, 1);
        double endA = StartAngle + SweepAngle * frac;

        // Past the threshold the whole dial changes voice: arc, glow and the big
        // reading all go red together, so the alert reads at a glance.
        bool alert = RedAlert && frac >= AlertFraction;
        Brush arcBrush   = alert ? AlertArc  : Primary;
        Brush glowBrush  = alert ? AlertGlow : PrimaryGlow;
        Brush valueBrush = alert ? AlertText : TextBrush;

        // Printed inner ring inside the dial face.
        dc.DrawEllipse(null, new Pen(MutedRing, 1), c, r * 0.53, r * 0.53);

        // Graduated band: every fifth tick is longer and brighter.
        var minorPen = new Pen(MinorTick, 1.2);
        var majorPen = new Pen(HighlightTick, 2.0);
        const int ticks = 40;
        for (int i = 0; i <= ticks; i++)
        {
            double a = StartAngle + SweepAngle * i / ticks;
            bool major = i % 5 == 0;
            dc.DrawLine(major ? majorPen : minorPen,
                Pt(c, r * (major ? 0.86 : 0.90), a), Pt(c, r * 0.98, a));
        }

        // Empty track, then the live arc over it with a wider dim copy as glow.
        double arcR = r * 0.70;
        var trackPen = new Pen(MutedTrack, r * 0.14)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        dc.DrawGeometry(null, trackPen, Arc(c, arcR, StartAngle, StartAngle + SweepAngle));

        if (frac > 0.005)
        {
            var geo = Arc(c, arcR, StartAngle, endA);
            dc.DrawGeometry(null, new Pen(glowBrush, r * 0.27)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
            }, geo);
            dc.DrawGeometry(null, new Pen(arcBrush, r * 0.11)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
            }, geo);
        }

        // Needle, tail through the hub to the reading.
        var needlePen = new Pen(TextBrush, 1.6)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        dc.DrawLine(needlePen, Pt(c, r * 0.08, endA + 180), Pt(c, r * 0.58, endA));
        dc.DrawEllipse(Highlight, null, c, 2.5, 2.5);

        // Label over big reading, both to the right of the ring.
        double tx = c.X + r + 14;
        DrawSpaced(dc, Label, 11, Highlight, tx, h * 0.38, 2);
        DrawLeft(dc, Value.ToString("0", CultureInfo.InvariantCulture) + Suffix, 24, valueBrush, tx, h * 0.62);
    }
}
