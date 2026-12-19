using System.Windows;
using System.IO;
using TyxovTools.Services;
using TyxovTools.Views;

namespace TyxovTools;

public partial class App : Application
{
    private static readonly string LogPath =
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "startup-error.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Load the saved colour palette before the first window is built.
        try
        {
            ThemeService.ApplySaved();
        }
        catch (Exception ex)
        {
            File.WriteAllText(LogPath, $"ThemeService.ApplySaved failed:\n{ex}");
        }

        DispatcherUnhandledException += (s, ex) =>
        {
            File.WriteAllText(LogPath, $"DispatcherUnhandledException:\n{ex.Exception}");
            MessageBox.Show(
                $"Unhandled exception:\n\n{ex.Exception.Message}",
                "Tyxov Tools — Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            ex.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (s, ex) =>
        {
            File.WriteAllText(LogPath, $"AppDomain.UnhandledException:\n{ex.ExceptionObject}");
        };

        ShowSplashThenShell();
    }

    /// <summary>
    /// Shows the animated splash, lets it play, then builds the shell.
    /// <para>
    /// The shell build is heavy and synchronous on the UI thread, which starves
    /// the splash's frame timer — so the splash would jump straight from its
    /// first frame to gone. Yielding here keeps the message pump running for a
    /// beat first, so the logo animation is actually seen before the build
    /// blocks. The splash then fades out as soon as the shell has rendered.
    /// </para>
    /// </summary>
    private async void ShowSplashThenShell()
    {
        var splash = new SplashWindow();
        splash.Show();

        await Task.Delay(1500);

        try
        {
            var shell = new MainWindow();
            shell.ContentRendered += (_, _) => splash.FadeOutAndClose();
            MainWindow = shell;
            shell.Show();
        }
        catch
        {
            // Don't strand the splash on screen if the shell failed to build.
            splash.Close();
            throw;
        }
    }
}
