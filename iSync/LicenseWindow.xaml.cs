using System.IO;
using System.Windows;
using System.Windows.Input;

namespace PhoneTransfer;

public partial class LicenseWindow : Window
{
    internal LicenseWindow(AppPreferences preferences, bool rememberPlacement)
    {
        InitializeComponent();
        WindowChromeService.Attach(this, WindowFrame);
        LicenseText.Text = LoadNotices();
        Loaded += (_, _) => Keyboard.Focus(LicenseScroll);

        if (rememberPlacement)
        {
            preferences.RestoreLicenseWindow(this);
            Closing += (_, _) =>
            {
                preferences.CaptureLicenseWindow(this);
                preferences.Save();
            };
        }
    }

    private static string LoadNotices()
    {
        const string prefix = "iSync.License.";
        var assembly = typeof(LicenseWindow).Assembly;
        return string.Join(Environment.NewLine + Environment.NewLine,
            assembly.GetManifestResourceNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
                .OrderBy(name => name, StringComparer.Ordinal).Select(name =>
                {
                    using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
                    return Path.GetFileNameWithoutExtension(name[prefix.Length..]) + Environment.NewLine + reader.ReadToEnd();
                }));
    }

    private void MaximizeClick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

    private void CloseClick(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);
}
