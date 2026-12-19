using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace TyxovTools.Controls;

/// <summary>
/// A single line of text with real letter spacing. WPF's TextBlock has no
/// tracking of its own, and the settings deck leans on the spaced-out, small
/// capitals of a HUD label ("M E T R I C S"), so this draws the glyphs one at a
/// time with an exact gap between them — the same technique the gauges use for
/// their labels. It is deliberately tiny: one line, one run, one brush.
/// </summary>
public class SpacedText : FrameworkElement
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(SpacedText),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize), typeof(double), typeof(SpacedText),
        new FrameworkPropertyMetadata(11.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing), typeof(double), typeof(SpacedText),
        new FrameworkPropertyMetadata(2.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground), typeof(Brush), typeof(SpacedText),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty UppercaseProperty = DependencyProperty.Register(
        nameof(Uppercase), typeof(bool), typeof(SpacedText),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public double FontSize { get => (double)GetValue(FontSizeProperty); set => SetValue(FontSizeProperty, value); }
    public double Spacing { get => (double)GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public bool Uppercase { get => (bool)GetValue(UppercaseProperty); set => SetValue(UppercaseProperty, value); }

    private static readonly Typeface Face = new(new FontFamily("Segoe UI"),
        FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private string Rendered =>
        Uppercase ? (Text ?? string.Empty).ToUpperInvariant() : (Text ?? string.Empty);

    private FormattedText Make(char glyph) =>
        new(glyph.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            Face, FontSize, Foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = 0, height = 0;
        string text = Rendered;
        for (int i = 0; i < text.Length; i++)
        {
            var ft = Make(text[i]);
            width += ft.WidthIncludingTrailingWhitespace;
            if (i < text.Length - 1) width += Spacing;
            height = Math.Max(height, ft.Height);
        }
        return new Size(width, height);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (Foreground is null) return;

        double x = 0;
        string text = Rendered;
        for (int i = 0; i < text.Length; i++)
        {
            var ft = Make(text[i]);
            // Every glyph shares the same font metrics, so drawing each at the
            // same top keeps a common baseline across the run.
            dc.DrawText(ft, new Point(x, 0));
            x += ft.WidthIncludingTrailingWhitespace + Spacing;
        }
    }
}
