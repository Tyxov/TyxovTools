using System.Windows;
using System.Windows.Input;
using TyxovTools.ViewModels;

namespace TyxovTools.Views;

/// <summary>
/// Everything the machine reports about itself, beside a ladder that places it
/// on a scale from very low-end to beast.
///
/// The read-out is a snapshot, so the window is built on demand and never
/// cached — every open re-reads the machine.
/// </summary>
public partial class SystemInfoWindow : Window
{
    public SystemInfoWindow()
    {
        InitializeComponent();
        DataContext = new SystemInfoViewModel();
    }

    /// <summary>
    /// Opens the window owned by <paramref name="owner"/>, so it centres over it
    /// and cannot be lost behind the main window.
    /// </summary>
    public static void Open(Window owner)
        => new SystemInfoWindow { Owner = owner }.ShowDialog();

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Chrome is off, so this is the only way the window moves.
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;

        Close();
        e.Handled = true;
    }
}
