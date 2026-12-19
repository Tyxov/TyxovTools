using System.Windows;

namespace TyxovTools.Services;

/// <summary>
/// Swaps the active colour palette at runtime.
///
/// The theme lives in its own dictionary (Resources/Theme.Dark.xaml or
/// Theme.Light.xaml) merged into the application resources. Because every
/// colour in Styles.xaml is referenced with DynamicResource, replacing that one
/// dictionary re-colours the entire app instantly — no restart, no page reload.
///
/// This only affects how Tyxov Tools looks. It changes nothing about Windows.
/// </summary>
public static class ThemeService
{
    public const string Dark         = "Dark";
    public const string Light        = "Light";
    public const string DefaultTheme = Dark;

    /// <summary>The palette currently loaded.</summary>
    public static string Current { get; private set; } = DefaultTheme;

    /// <summary>Raised after a palette swap completes.</summary>
    public static event EventHandler? ThemeChanged;

    /// <summary>Maps any input onto a supported theme name.</summary>
    public static string Normalize(string? theme) =>
        string.Equals(theme, Light, StringComparison.OrdinalIgnoreCase) ? Light : Dark;

    /// <summary>Loads the given palette, falling back to dark for anything unknown.</summary>
    public static void Apply(string? theme)
    {
        string target = Normalize(theme);
        var app = Application.Current;

        if (app is null)
        {
            Current = target;
            return;
        }

        var dictionary = new ResourceDictionary
        {
            Source = new Uri($"Resources/Theme.{target}.xaml", UriKind.Relative),
        };

        var merged = app.Resources.MergedDictionaries;

        int existing = -1;
        for (int i = 0; i < merged.Count; i++)
        {
            string source = merged[i].Source?.OriginalString ?? string.Empty;
            if (source.Contains("Theme.", StringComparison.OrdinalIgnoreCase))
            {
                existing = i;
                break;
            }
        }

        if (existing >= 0)
            merged[existing] = dictionary;
        else
            merged.Insert(0, dictionary);

        Current = target;
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Applies the palette saved in the user's preferences.</summary>
    public static void ApplySaved() => Apply(SettingsService.Current.Theme);
}
