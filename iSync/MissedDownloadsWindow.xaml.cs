using System.Windows;
using System.Windows.Input;

namespace PhoneTransfer;

public partial class MissedDownloadsWindow : Window
{
    internal MissedDownloadsWindow(AppPreferences preferences, string text, bool rememberPlacement)
    {
        InitializeComponent();
        WindowChromeService.Attach(this, WindowFrame);
        MissedText.Text = text;
        Loaded += (_, _) => Keyboard.Focus(MissedScroll);
        if (rememberPlacement)
        {
            preferences.RestoreMissedDownloadsWindow(this);
            Closing += (_, _) =>
            {
                preferences.CaptureMissedDownloadsWindow(this);
                preferences.Save();
            };
        }
    }

    private void MaximizeClick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

    private void CloseClick(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);
    private void RetryClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
