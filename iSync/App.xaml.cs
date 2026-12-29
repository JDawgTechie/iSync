using System.Windows;

namespace PhoneTransfer;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        SmoothScrollService.Initialize();
        var window = new MainWindow(e.Args.Contains("--demo", StringComparer.OrdinalIgnoreCase));
        MainWindow = window;
        ThemeService.PrepareForShow(window, window.DarkMode);
        window.Show();
    }
}
