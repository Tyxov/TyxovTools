using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace TyxovTools.Views;

public partial class CompressorPage : Page
{
    public CompressorPage() => InitializeComponent();
}

// ── InverseBoolToVisConverter ────────────────────────────────────────────────
/// <summary>Converts bool to Visibility: false → Visible, true → Collapsed.</summary>
public sealed class InverseBoolToVisConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && b ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
