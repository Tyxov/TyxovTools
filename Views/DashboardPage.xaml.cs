using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using TyxovTools.Services;

namespace TyxovTools.Views;

public partial class DashboardPage : Page
{
    public DashboardPage()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Opens the system information window over the shell. It is owned by the
    /// main window rather than just shown, so it stays centred on the app.
    /// </summary>
    private void OnSystemInfoClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is { } owner)
            SystemInfoWindow.Open(owner);
    }

    /// <summary>
    /// Restarts Windows, which is the only thing that puts the uptime figure back
    /// to zero — it counts time since the last boot, so nothing short of a boot
    /// resets it.
    ///
    /// Confirmed first, because this closes every open program and unsaved work
    /// goes with it. The confirmation defaults to No.
    /// </summary>
    private void OnRestartClick(object sender, RoutedEventArgs e)
    {
        var confirmed = MessageBox.Show(
            Window.GetWindow(this),
            "Restart this PC?\n\n" +
            "Every open program will close, including this one, and Windows will " +
            "shut down and start again. Anything unsaved will be lost.\n\n" +
            "Uptime returns to zero once the machine is back up.",
            "Restart this PC?",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

        if (confirmed != MessageBoxResult.Yes) return;

        if (SystemPowerService.TryRestart(out string error)) return;

        // Windows will not restart on request. Say why rather than appearing to
        // do nothing — the caller still has a session, so it can be told.
        MessageBox.Show(
            Window.GetWindow(this),
            $"{error}\n\nYou can restart from the Start menu instead.",
            "Could not restart",
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}

/// <summary>
/// Builds a rounded-rect clip sized to the bound element (ActualWidth +
/// ActualHeight), so an oversized child — the KPI watermark glyph that bleeds
/// past the card edges — is cropped to the card's rounded corners. A plain
/// ClipToBounds only crops to the rectangular bounds, which lets the glyph poke
/// through the rounded corner. Pass the corner radius as ConverterParameter
/// (default 20).
/// </summary>
public class RoundedClipConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2) return Binding.DoNothing;
        if (values[0] is not double w || values[1] is not double h) return Binding.DoNothing;
        if (double.IsNaN(w) || double.IsNaN(h) || w <= 0 || h <= 0) return Binding.DoNothing;

        double radius = 20;
        if (parameter is string s &&
            double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
            radius = parsed;

        return new RectangleGeometry(new Rect(0, 0, w, h), radius, radius);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// Builds a single stroked arc for the storage donut ring: an open path that
/// starts at 12 o'clock and sweeps clockwise for <c>fraction × 360°</c>, sized
/// to the bound element (ActualWidth + ActualHeight). Feed it the used fraction
/// (0–1) plus the element size; pass the stroke thickness as ConverterParameter
/// (default 12) so the arc is inset by half the stroke and never clipped.
/// A full circle is emitted as two 180° arcs, because a single arc whose start
/// and end coincide renders nothing.
/// </summary>
public class ArcRingConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 3) return Binding.DoNothing;
        if (values[0] is not double fraction) return Binding.DoNothing;
        if (values[1] is not double w || values[2] is not double h) return Binding.DoNothing;
        if (double.IsNaN(w) || double.IsNaN(h) || w <= 0 || h <= 0) return Binding.DoNothing;

        double stroke = 12;
        if (parameter is string s &&
            double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
            stroke = parsed;

        fraction = Math.Clamp(fraction, 0, 1);
        if (fraction <= 0) return Geometry.Empty;

        double cx = w / 2, cy = h / 2;
        double r  = Math.Min(w, h) / 2 - stroke / 2;
        if (r <= 0) return Geometry.Empty;

        double start = -90;
        double sweep = 360 * fraction;
        bool full = fraction >= 0.999;

        Point At(double deg)
        {
            double rad = deg * Math.PI / 180.0;
            return new Point(cx + r * Math.Cos(rad), cy + r * Math.Sin(rad));
        }

        var geo = new PathGeometry();
        var fig = new PathFigure { StartPoint = At(start), IsClosed = false, IsFilled = false };

        if (full)
        {
            fig.Segments.Add(new ArcSegment(At(start + 180), new Size(r, r), 0, false, SweepDirection.Clockwise, true));
            fig.Segments.Add(new ArcSegment(At(start + 360), new Size(r, r), 0, false, SweepDirection.Clockwise, true));
        }
        else
        {
            fig.Segments.Add(new ArcSegment(At(start + sweep), new Size(r, r), 0, sweep > 180, SweepDirection.Clockwise, true));
        }

        geo.Figures.Add(fig);
        geo.Freeze();
        return geo;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// Builds a slanted parallelogram geometry, sized to the bound element
/// (ActualWidth + ActualHeight) and with ROUNDED corners, so it never looks
/// sharp. Used both as a Path.Data (the KPI tile's glass shape) and as a
/// Grid.Clip (so the tile's content is cropped to the same outline).
///
/// ConverterParameter is optional and takes "skew" or "skew|radius" (both
/// fractions except radius, which is in pixels). Defaults: skew 0.10, radius 10.
/// The TOP edge shifts RIGHT and the bottom edge shifts LEFT, so the tile leans
/// right like "/". The radius is clamped to half the shortest edge so a tiny
/// tile can never self-intersect.
/// </summary>
public class ParallelogramClipConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2) return Binding.DoNothing;
        if (values[0] is not double w || values[1] is not double h) return Binding.DoNothing;
        if (double.IsNaN(w) || double.IsNaN(h) || w <= 0 || h <= 0) return Binding.DoNothing;

        double skew = 0.10;
        double radius = 10;
        if (parameter is string p && p.Length > 0)
        {
            var parts = p.Split('|');
            if (parts.Length > 0 &&
                double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var sk))
                skew = sk;
            if (parts.Length > 1 &&
                double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var r))
                radius = r;
        }

        double off = w * skew;

        // Clockwise: top-left, top-right, bottom-right, bottom-left.
        var pts = new[]
        {
            new Point(off, 0),
            new Point(w, 0),
            new Point(w - off, h),
            new Point(0, h),
        };

        // Clamp the corner radius to half the shortest side.
        double minEdge = double.MaxValue;
        for (int i = 0; i < pts.Length; i++)
            minEdge = Math.Min(minEdge, (pts[(i + 1) % pts.Length] - pts[i]).Length);
        radius = Math.Max(0, Math.Min(radius, minEdge / 2));

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            for (int i = 0; i < pts.Length; i++)
            {
                var cur  = pts[i];
                var prev = pts[(i - 1 + pts.Length) % pts.Length];
                var next = pts[(i + 1) % pts.Length];

                // Step in from the corner along each adjacent edge, then round
                // the corner with a quadratic curve that uses the vertex as its
                // control point.
                var enter = cur + Normalize(prev - cur) * radius;
                var exit  = cur + Normalize(next - cur) * radius;

                if (i == 0) ctx.BeginFigure(enter, true, true);
                else        ctx.LineTo(enter, true, false);

                ctx.QuadraticBezierTo(cur, exit, true, false);
            }
        }
        geo.Freeze();
        return geo;
    }

    private static Vector Normalize(Vector v)
    {
        var len = v.Length;
        return len < 1e-9 ? new Vector(0, 0) : new Vector(v.X / len, v.Y / len);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

