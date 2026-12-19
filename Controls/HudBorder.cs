using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TyxovTools.Controls
{
    /// <summary>
    /// A Border that paints a gaming/HUD frame over its own chrome: beveled
    /// corner brackets in molten amber plus small violet chevrons on the top
    /// and bottom edges. It is a drop-in replacement for a Border using the
    /// "Card" style (same TargetType, so the style still applies), it inherits
    /// the whole glass look and only adds the frame on top.
    ///
    /// The frame is rendered by the Border itself (not the child), so it sits
    /// underneath the content and lives inside the card padding, which keeps it
    /// clear of the panel's own controls.
    /// </summary>
    public class HudBorder : Border
    {
        private static readonly Brush Amber = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x9E, 0x2C)));
        private static readonly Brush Violet = Freeze(new SolidColorBrush(Color.FromRgb(0x8B, 0x5C, 0xF6)));
        private static readonly Brush VioletDim = Freeze(new SolidColorBrush(Color.FromArgb(0xB0, 0x8B, 0x5C, 0xF6)));
        private static readonly Brush AmberFaint = Freeze(new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0x9E, 0x2C)));

        private const double Thickness = 1.7;
        private const double Arm = 16;      // length of each bracket leg
        private const double Chamfer = 5;   // 45° corner cut
        private const double Inset = 2;     // distance from the card edge

        private static Brush Freeze(Brush b)
        {
            b.Freeze();
            return b;
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);

            double w = ActualWidth;
            double h = ActualHeight;
            if (w < 40 || h < 40) return;

            var framePen = new Pen(Amber, Thickness)
            {
                StartLineCap = PenLineCap.Square,
                EndLineCap = PenLineCap.Square,
                LineJoin = PenLineJoin.Miter
            };
            var innerPen = new Pen(AmberFaint, 1.2) { StartLineCap = PenLineCap.Flat, EndLineCap = PenLineCap.Flat };
            var chevPen = new Pen(Violet, 1.6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            var tickPen = new Pen(VioletDim, 1.6) { StartLineCap = PenLineCap.Flat, EndLineCap = PenLineCap.Flat };

            DrawCorner(dc, framePen, innerPen, Inset, Inset, 1, 1);
            DrawCorner(dc, framePen, innerPen, w - Inset, Inset, -1, 1);
            DrawCorner(dc, framePen, innerPen, w - Inset, h - Inset, -1, -1);
            DrawCorner(dc, framePen, innerPen, Inset, h - Inset, 1, -1);

            // Top- and bottom-centre chevrons (">>>" / "<<<" HUD cues).
            double cx = w / 2;
            DrawChevrons(dc, chevPen, cx, Inset + 5, 1);
            DrawChevrons(dc, chevPen, cx, h - Inset - 5, 1);

            // Short accent bars flanking the top and bottom edges.
            double bar = Math.Min(38, w * 0.14);
            double off = Arm + Chamfer + 14;
            dc.DrawLine(tickPen, new Point(off, Inset + 0.5), new Point(off + bar, Inset + 0.5));
            dc.DrawLine(tickPen, new Point(w - off, Inset + 0.5), new Point(w - off - bar, Inset + 0.5));
            dc.DrawLine(tickPen, new Point(off, h - Inset - 0.5), new Point(off + bar, h - Inset - 0.5));
            dc.DrawLine(tickPen, new Point(w - off, h - Inset - 0.5), new Point(w - off - bar, h - Inset - 0.5));
        }

        // sx / sy carry the corner direction (-1 or 1) so one routine draws all four.
        private static void DrawCorner(DrawingContext dc, Pen framePen, Pen innerPen,
                                       double x, double y, int sx, int sy)
        {
            // Beveled L-bracket drawn straight into a StreamGeometry.
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(x + sx * Chamfer, y), false, false);
                ctx.LineTo(new Point(x + sx * (Chamfer + Arm), y), true, false);   // along the horizontal edge

                ctx.BeginFigure(new Point(x + sx * Chamfer, y), false, false);
                ctx.LineTo(new Point(x, y + sy * Chamfer), true, false);           // 45° corner cut
                ctx.LineTo(new Point(x, y + sy * (Chamfer + Arm)), true, false);   // down the vertical edge
            }
            g.Freeze();
            dc.DrawGeometry(null, framePen, g);

            // Inner echo line: a shorter, dimmer copy set 4px inside.
            const double o = 4;
            var g2 = new StreamGeometry();
            using (var ctx = g2.Open())
            {
                ctx.BeginFigure(new Point(x + sx * (Chamfer + o), y + sy * o), false, false);
                ctx.LineTo(new Point(x + sx * (Chamfer + o + Arm * 0.55), y + sy * o), true, false);
                ctx.BeginFigure(new Point(x + sx * o, y + sy * (Chamfer + o)), false, false);
                ctx.LineTo(new Point(x + sx * o, y + sy * (Chamfer + o + Arm * 0.55)), true, false);
            }
            g2.Freeze();
            dc.DrawGeometry(null, innerPen, g2);
        }

        private static void DrawChevrons(DrawingContext dc, Pen pen, double cx, double cy, int dir)
        {
            const double s = 4;     // chevron size
            const double gap = 6;   // spacing between chevrons
            for (int i = -1; i <= 1; i++)
            {
                double x = cx + i * gap * dir;
                dc.DrawLine(pen, new Point(x - s * dir, cy - s), new Point(x, cy));
                dc.DrawLine(pen, new Point(x - s * dir, cy + s), new Point(x, cy));
            }
        }
    }
}
