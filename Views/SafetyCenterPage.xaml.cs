using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace TyxovTools.Views;

public partial class SafetyCenterPage : Page
{
    public SafetyCenterPage() => InitializeComponent();
}

/// <summary>
/// Collapses the section that is not the active one. Compares the bound string
/// (the view model's ActiveSection) against ConverterParameter, so each section
/// panel can claim exactly one tab.
/// </summary>
public class SectionVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is string section && parameter is string wanted
           && string.Equals(section, wanted, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
