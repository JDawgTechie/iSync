using System.Windows;

namespace PhoneTransfer;

public partial class DeleteWindow : Window
{
    internal DeleteWindow(PhoneApp app, IReadOnlyList<PhoneEntry> selection)
    {
        InitializeComponent();
        WindowChromeService.Attach(this, WindowFrame);
        string selected = selection.Count == 1 ? $"“{selection[0].Name}”" : $"{selection.Count} selected items";
        string contents = selection.Any(entry => entry.IsFolder)
            ? " Selected folders and everything inside them will be deleted." : "";
        DeleteDescription.Text = $"Permanently delete {selected} from {app.Name} on the device?{contents}";
        Loaded += (_, _) => CancelDelete.Focus();
    }

    private void DeleteClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
