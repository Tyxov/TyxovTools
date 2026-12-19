using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace TyxovTools.Behaviors;

/// <summary>
/// Scrolls a trimmed TextBlock in a loop while the pointer hovers it, so text that is
/// clipped by a narrow column can still be read. The TextBlock must sit inside a parent
/// that clips its overflow (a Border with ClipToBounds="True").
/// </summary>
public static class Marquee
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(Marquee),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock text) return;

        if (e.NewValue is true)
        {
            text.MouseEnter += OnMouseEnter;
            text.MouseLeave += OnMouseLeave;
            text.Unloaded += OnUnloaded;
        }
        else
        {
            text.MouseEnter -= OnMouseEnter;
            text.MouseLeave -= OnMouseLeave;
            text.Unloaded -= OnUnloaded;
            Reset(text);
        }
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e) => Reset((TextBlock)sender);

    private static void OnMouseLeave(object sender, System.Windows.Input.MouseEventArgs e) => Reset((TextBlock)sender);

    private static void OnMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var text = (TextBlock)sender;
        if (VisualTreeHelper.GetParent(text) is not FrameworkElement clip) return;

        // Drop the ellipsis so the text lays out at its full natural width; the parent clips it.
        text.TextTrimming = TextTrimming.None;
        text.HorizontalAlignment = HorizontalAlignment.Left;
        text.UpdateLayout();

        double hidden = text.ActualWidth - clip.ActualWidth;
        if (hidden <= 1) return;

        var slide = text.RenderTransform as TranslateTransform ?? new TranslateTransform();
        text.RenderTransform = slide;

        var scroll = new DoubleAnimation(0, -hidden, TimeSpan.FromSeconds(Math.Max(1.5, hidden / 40.0)))
        {
            BeginTime = TimeSpan.FromMilliseconds(600),
            RepeatBehavior = RepeatBehavior.Forever
        };
        slide.BeginAnimation(TranslateTransform.XProperty, scroll);
    }

    private static void Reset(TextBlock text)
    {
        if (text.RenderTransform is TranslateTransform slide)
            slide.BeginAnimation(TranslateTransform.XProperty, null);

        text.HorizontalAlignment = HorizontalAlignment.Stretch;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
    }
}
