using System;
using System.Windows;
using System.Windows.Media.Animation;

namespace TyxovTools.Views;

/// <summary>
/// Startup splash: plays the loader-logo clip (black background keyed out)
/// while the shell is built, then fades away.
/// </summary>
public partial class SplashWindow : Window
{
    private bool _closing;

    public SplashWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => Loader.Play();
    }

    /// <summary>Fades the splash out and closes it. Safe to call more than once.</summary>
    public void FadeOutAndClose()
    {
        if (_closing)
        {
            return;
        }

        _closing = true;

        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(300))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        fade.Completed += (_, _) => Close();

        BeginAnimation(OpacityProperty, fade);
    }
}
