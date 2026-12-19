using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace TyxovTools.Views;

/// <summary>Returns true when both bound string values are equal (case-insensitive).</summary>
public class StringEqualityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        // Both operands must be real, non-empty strings. Without this guard a
        // pair of unresolved bindings (DependencyProperty.UnsetValue) or a pair
        // of nulls would compare equal and light up every row as "selected".
        if (values.Length < 2) return false;
        if (values[0] is not string a || values[1] is not string b) return false;
        if (a.Length == 0 || b.Length == 0) return false;
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Converts a hex colour string like "#FF4FC3F7" to a SolidColorBrush.</summary>
public class HexColorToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        try
        {
            if (value is string hex)
                return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        }
        catch { }
        return Brushes.Gray;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Maps ColorIndex (0-4) to concentric ring diameter: 142, 116, 90, 64, 38.</summary>
public class IndexToRingDiameterConverter : IValueConverter
{
    private static readonly double[] Diameters = [142, 116, 90, 64, 38];

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int idx)
            return Diameters[Math.Min(idx, Diameters.Length - 1)];
        return 90.0;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
