using System.IO;
using System.Text.Json;
using System.Windows;

namespace PhoneTransfer;

internal sealed class AppPreferences
{
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iSync");
    private static readonly string SettingsPath = Path.Combine(DirectoryPath, "settings.json");

    public bool DarkMode { get; set; } = true;
    public bool ConvertHeic { get; set; }
    public string? LastFolder { get; set; }
    public WindowPlacement? Placement { get; set; }
    public WindowPlacement? LicenseWindowPlacement { get; set; }
    public WindowPlacement? MissedDownloadsWindowPlacement { get; set; }
    public double SidebarWidth { get; set; } = 215;
    public Dictionary<string, int> DeviceDownloadWorkers { get; set; } = new(StringComparer.Ordinal);
    public List<MissedCopy> MissedDownloads { get; set; } = [];

    internal int GetDownloadWorkers(DeviceRoute route)
    {
        int workers = route.Transport == DeviceTransport.Usb ? TransferEngine.DefaultUsbDownloadWorkers : 1;
        if (DeviceDownloadWorkers?.TryGetValue(RouteKey(route), out int saved) == true)
            workers = saved;
        return Math.Clamp(workers, 1, TransferEngine.MaxDownloadWorkers);
    }

    internal void SetDownloadWorkers(DeviceRoute route, int workers)
    {
        workers = Math.Clamp(workers, 1, TransferEngine.MaxDownloadWorkers);
        DeviceDownloadWorkers ??= new(StringComparer.Ordinal);
        DeviceDownloadWorkers[RouteKey(route)] = workers;
    }

    private static string RouteKey(DeviceRoute route) => $"{(int)route.Transport}:{route.Id}";

    internal static AppPreferences Load()
    {
        var preferences = new AppPreferences();
        try
        {
            if (File.Exists(SettingsPath))
                preferences = JsonSerializer.Deserialize<AppPreferences>(File.ReadAllText(SettingsPath)) ?? preferences;
            else
            {
                string legacy = Path.Combine(DirectoryPath, "last-folder.txt");
                if (File.Exists(legacy))
                    preferences.LastFolder = File.ReadAllText(legacy);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return preferences;
    }

    internal void Save()
    {
        string temporary = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, SettingsPath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal void CaptureWindow(Window window, bool maximized) =>
        Placement = CapturePlacement(window, maximized) ?? Placement;

    internal void CaptureLicenseWindow(Window window) =>
        LicenseWindowPlacement = CapturePlacement(window, window.WindowState == WindowState.Maximized) ?? LicenseWindowPlacement;

    internal void CaptureMissedDownloadsWindow(Window window) =>
        MissedDownloadsWindowPlacement = CapturePlacement(window, window.WindowState == WindowState.Maximized) ?? MissedDownloadsWindowPlacement;

    private static WindowPlacement? CapturePlacement(Window window, bool maximized)
    {
        Rect original = window.RestoreBounds;
        return !original.IsEmpty && original.Width > 0 && original.Height > 0
            ? new WindowPlacement(original.Left, original.Top, original.Width, original.Height, maximized)
            : null;
    }

    internal void RestoreWindow(Window window) => RestorePlacement(window, Placement);

    internal void RestoreLicenseWindow(Window window) => RestorePlacement(window, LicenseWindowPlacement);

    internal void RestoreMissedDownloadsWindow(Window window) => RestorePlacement(window, MissedDownloadsWindowPlacement);

    private static void RestorePlacement(Window window, WindowPlacement? placement)
    {
        if (placement is not { } state || !double.IsFinite(state.Width) || !double.IsFinite(state.Height) ||
            state.Width <= 0 || state.Height <= 0)
            return;

        Rect desktop = new(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        window.Width = Math.Clamp(state.Width, window.MinWidth, Math.Max(window.MinWidth, desktop.Width));
        window.Height = Math.Clamp(state.Height, window.MinHeight, Math.Max(window.MinHeight, desktop.Height));
        if (double.IsFinite(state.Left) && double.IsFinite(state.Top))
        {
            Rect bounds = new(state.Left, state.Top, window.Width, window.Height);
            Rect visible = Rect.Intersect(desktop, bounds);
            if (!visible.IsEmpty && visible.Width >= 80 && visible.Height >= 80)
            {
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = state.Left;
                window.Top = state.Top;
                Rect primary = new(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
                Rect caption = new(state.Left, state.Top, window.Width, 38);
                if (primary.Contains(caption) && !SystemParameters.WorkArea.Contains(caption))
                {
                    Rect work = SystemParameters.WorkArea;
                    window.Left = Math.Clamp(state.Left, work.Left - window.Width + 80, work.Right - 80);
                    window.Top = Math.Clamp(state.Top, work.Top, work.Bottom - 80);
                }
            }
        }
        if (state.Maximized)
            window.WindowState = WindowState.Maximized;
    }

    public sealed record WindowPlacement(double Left, double Top, double Width, double Height, bool Maximized);
}
