using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PhoneTransfer;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly IPhoneSource source;
    private readonly bool demo;
    private readonly Queue<TransferJob> jobs = new();
    private PhoneLocation? location;
    private PhoneDevice? device;
    private CancellationTokenSource? iconLoading;
    private string sortProperty = nameof(PhoneEntry.Name);
    private ListSortDirection sortDirection;
    private bool discovering;
    private bool updatingPicker;
    private bool populatingTree;
    private bool wasMaximized;
    private readonly AppPreferences preferences;
    private static readonly DeviceChoice SelectDevice = new(null, "Select Device");
    private IReadOnlyList<DeviceChoice> downloadConnections = [SelectDevice];
    private DeviceChoice selectedDownloadConnection = SelectDevice;
    private CancellationTokenSource? benchmarkCancellation;
    private string benchmarkStatus = "";
    private bool folderReady;
    private bool processing;
    private (PhoneLocation Location, Task<DeletionResult> Result)? deletion;
    private bool preparingDrag;
    private int browseGeneration;
    private CancellationTokenSource? browsing;
    private Point? dragStart;
    private PhoneEntry[]? dragSelection;
    private CancellationTokenSource? cancellation;
    private CancellationTokenSource? explorerCancellation;
    private ExplorerTransfer.CopyActivity? explorerActivity;
    private List<PhoneEntry> entries = [];
    private string deviceLabel = "";
    private string browserMessage = "Select a connected iPhone or iPad.";
    private string transferStatus = "No transfers";
    private string transferSpeed = "";
    private double transferProgress;
    private bool showExplorerCopy;
    private string explorerStatus = "";
    private string explorerRate = "";
    private double explorerPercent;
    private long lastExplorerUpdate;
    private readonly DispatcherTimer explorerActivityTimer;
    public MainWindow() : this(false) { }

    public MainWindow(bool demo)
    {
        this.demo = demo;
        source = demo ? new DemoSource() : new ApplePhoneSource();
        preferences = demo ? new AppPreferences() : AppPreferences.Load();
        ThemeService.Apply(preferences.DarkMode);
        InitializeComponent();
        if (double.IsFinite(preferences.SidebarWidth) && preferences.SidebarWidth >= SidebarColumn.MinWidth)
            SidebarColumn.Width = new GridLength(preferences.SidebarWidth);
        explorerActivityTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        explorerActivityTimer.Tick += (_, _) =>
        {
            if (Stopwatch.GetElapsedTime(lastExplorerUpdate) >= TimeSpan.FromSeconds(4))
                ExplorerRate = explorerActivity is { } active && Volatile.Read(ref active.DeviceOperation) is { } operation
                    ? operation : "Waiting for File Explorer…";
        };
        WindowChromeService.Attach(this, WindowFrame);
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized)
                wasMaximized = WindowState == WindowState.Maximized;
        };
        if (!demo)
            preferences.RestoreWindow(this);
        wasMaximized = WindowState == WindowState.Maximized;
        DataContext = this;
        SetPickerChoices(demo ? source.Discover() : [], null);
        PopulateTree(null);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public bool DarkMode
    {
        get => preferences.DarkMode;
        set
        {
            if (value == preferences.DarkMode)
                return;
            preferences.DarkMode = value;
            ThemeService.Apply(value);
            ThemeService.ApplyTitleBar(this, value);
            Notify();
            Notify(nameof(ThemeName));
            if (!demo)
                preferences.Save();
        }
    }

    public string ThemeName => DarkMode ? "Dark" : "Light";
    public bool ConvertHeic
    {
        get => preferences.ConvertHeic;
        set
        {
            if (value == preferences.ConvertHeic)
                return;
            preferences.ConvertHeic = value;
            Notify();
            if (!demo)
                preferences.Save();
        }
    }

    public IReadOnlyList<DeviceChoice> DownloadConnections => downloadConnections;
    public DeviceChoice SelectedDownloadConnection
    {
        get => selectedDownloadConnection;
        set
        {
            if (value is null || value == selectedDownloadConnection)
                return;
            selectedDownloadConnection = value;
            Notify();
            Notify(nameof(DownloadWorkers));
            Notify(nameof(CanEditDownloadWorkers));
            Notify(nameof(CanBenchmarkDevice));
        }
    }

    public IReadOnlyList<int> DownloadWorkerChoices { get; } = Enumerable.Range(1, TransferEngine.MaxDownloadWorkers).ToArray();
    public int? DownloadWorkers
    {
        get => selectedDownloadConnection.Route is { } route ? preferences.GetDownloadWorkers(route) : null;
        set
        {
            if (selectedDownloadConnection.Route is not { } route || value is not int workers ||
                workers == DownloadWorkers || workers < 1 || workers > TransferEngine.MaxDownloadWorkers)
                return;
            preferences.SetDownloadWorkers(route, workers);
            Notify();
            if (!demo)
                preferences.Save();
        }
    }

    public bool BenchmarkRunning => benchmarkCancellation is not null;
    private List<MissedCopy> MissedCopies => preferences.MissedDownloads ??= [];
    public bool HasMissedDownloads => MissedCopies.Count > 0;
    public bool CanReviewMissedDownloads => HasMissedDownloads && !processing && !BenchmarkRunning;
    public bool CanSelectDownloadConnection => !BenchmarkRunning;
    public bool CanEditDownloadWorkers => !BenchmarkRunning && selectedDownloadConnection.Route is not null;
    private bool BenchmarkAvailable => !BenchmarkRunning && !processing && deletion is null &&
        explorerCancellation is null && !ExplorerTransfer.InProgress;
    public bool CanBenchmarkDevice => BenchmarkAvailable && selectedDownloadConnection.Route is not null;
    public bool CanBenchmarkAll => BenchmarkAvailable && downloadConnections.Any(choice => choice.Route is not null);
    public string BenchmarkStatus { get => benchmarkStatus; private set => Set(ref benchmarkStatus, value); }

    public object Entries => entries;
    public string DeviceLabel { get => deviceLabel; private set => Set(ref deviceLabel, value); }
    public string BrowserMessage { get => browserMessage; private set => Set(ref browserMessage, value); }
    private string TransferStatus { get => transferStatus; set => SetTransfer(ref transferStatus, value); }
    private string TransferSpeed { get => transferSpeed; set => SetTransfer(ref transferSpeed, value); }
    private double TransferProgress { get => transferProgress; set => SetTransfer(ref transferProgress, value); }
    private bool ShowExplorerCopy { get => showExplorerCopy; set => SetTransfer(ref showExplorerCopy, value); }
    private string ExplorerStatus { get => explorerStatus; set => SetTransfer(ref explorerStatus, value); }
    private string ExplorerRate { get => explorerRate; set => SetTransfer(ref explorerRate, value); }
    private double ExplorerPercent { get => explorerPercent; set => SetTransfer(ref explorerPercent, value); }
    public TransferView DisplayedTransfer => ShowExplorerCopy
        ? new("File Explorer Copy", ExplorerStatus, ExplorerRate, ExplorerPercent, explorerCancellation is { IsCancellationRequested: false })
        : new("Transfers", TransferStatus, TransferSpeed, TransferProgress, cancellation is { IsCancellationRequested: false });

    public sealed record TransferView(string Title, string Status, string Rate, double Percent, bool CanCancel);
    public bool HasSelection => !BenchmarkRunning && deletion is null && location is not null &&
        Files.SelectedItems.Count > 0 && BrowserMessage.Length == 0;
    public bool CanUpload => !demo && !BenchmarkRunning && deletion is null && location?.App is not null && folderReady;
    private bool CanDelete => !demo && location?.App is not null && HasSelection &&
        !processing && explorerCancellation is null && !ExplorerTransfer.InProgress;
    public bool CanGoUp => location is { } current && current.Path != current.Root;
    public string FileStatus => location is null ? "" :
        HasSelection ? $"{Files.SelectedItems.Count} selected" : $"{entries.Count} {(entries.Count == 1 ? "item" : "items")}";
    public IReadOnlyList<FileBreadcrumb> FileBreadcrumbs
    {
        get
        {
            if (location is not { } current)
                return [new("Device files", "", false, false)];

            string path = current.Root;
            var crumbs = new List<FileBreadcrumb>
            {
                new(current.App?.Name ?? "Photos & Videos", path, false, current.Path != path)
            };
            foreach (string folder in current.Path[path.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                path += "/" + folder;
                crumbs.Add(new FileBreadcrumb(folder, path, true, current.Path != path));
            }
            return crumbs;
        }
    }

    public sealed record FileBreadcrumb(string Name, string Path, bool HasSeparator, bool CanNavigate);

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (!demo)
            await RefreshDevices(reloadSelection: false);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshDevices(reloadSelection: true);

    private async void DevicePicker_DropDownOpened(object sender, EventArgs e) => await RefreshDevices(reloadSelection: false);

    private async void DevicePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingPicker && IsLoaded)
            await Select((DevicePicker.SelectedItem as DeviceChoice)?.Route);
    }

    private async Task RefreshDevices(bool reloadSelection)
    {
        if (discovering)
            return;
        discovering = true;
        bool hasSelection = DevicePicker.SelectedItem is DeviceChoice { Route: not null };
        if (!hasSelection)
            DeviceLabel = "Looking for devices…";
        try
        {
            var choices = await Task.Run(source.Discover);
            DeviceRoute? selected = (DevicePicker.SelectedItem as DeviceChoice)?.Route;
            bool found = selected is not null && choices.Any(choice => choice.Route == selected);
            SetPickerChoices(choices, found ? selected : null);
            DeviceLabel = demo ? "Sample devices" : choices.Count == 0 ? "No device connected" : "";
            if (selected is not null && !found)
                await Select(null);
            else if (found && reloadSelection)
                await Select(selected, location);
            else if (selected is null)
                DisplayEntries([], choices.Count == 0
                    ? "Connect and unlock an iPhone or iPad. Tap Trust if asked."
                    : "Select a connected iPhone or iPad.");
        }
        catch (Exception exception)
        {
            DeviceLabel = "Device discovery unavailable";
            if (device is null)
                DisplayEntries([], exception.Message);
        }
        finally { discovering = false; }
    }

    private void SetPickerChoices(IReadOnlyList<DeviceChoice> devices, DeviceRoute? selected)
    {
        DeviceChoice[] choices = [SelectDevice, .. devices];
        if (DevicePicker.ItemsSource is IEnumerable<DeviceChoice> current && current.SequenceEqual(choices))
            return;
        updatingPicker = true;
        try
        {
            DevicePicker.ItemsSource = choices;
            DevicePicker.SelectedItem = choices.FirstOrDefault(choice => choice.Route == selected) ?? SelectDevice;
        }
        finally { updatingPicker = false; }
        RefreshDownloadConnections(choices);
    }

    private void RefreshDownloadConnections(IReadOnlyList<DeviceChoice> choices)
    {
        DeviceRoute? previous = selectedDownloadConnection.Route;
        downloadConnections = choices;
        selectedDownloadConnection = choices.FirstOrDefault(choice => choice.Route == previous) ?? SelectDevice;
        Notify(nameof(DownloadConnections));
        Notify(nameof(SelectedDownloadConnection));
        Notify(nameof(DownloadWorkers));
        Notify(nameof(CanEditDownloadWorkers));
        Notify(nameof(CanBenchmarkDevice));
        Notify(nameof(CanBenchmarkAll));
    }

    private async Task Select(DeviceRoute? route, PhoneLocation? previous = null)
    {
        int generation = ++browseGeneration;
        browsing?.Cancel();
        device = null;
        location = null;
        PopulateTree(null);
        DeviceLabel = DevicePicker.Items.Count <= 1 ? "No device connected" : "";
        if (route is null)
        {
            DisplayEntries([], DevicePicker.Items.Count <= 1
                ? "Connect and unlock an iPhone or iPad. Tap Trust if asked."
                : "Select a connected iPhone or iPad.");
            return;
        }

        DisplayEntries([], "Checking device contents…");
        try
        {
            var loaded = await Task.Run(() => source.Connect(route));
            if (generation != browseGeneration)
                return;
            device = loaded;
            DeviceLabel = loaded.Warning ?? "";
            var app = previous?.Route == route ? loaded.Apps.FirstOrDefault(item => item.Id == previous.App?.Id) : null;
            PopulateTree(app);
            if (app is not null || loaded.HasMedia)
            {
                string root = app is null ? "/DCIM" : "/Documents";
                var path = previous?.Route == route && previous.App?.Id == app?.Id ? previous.Path : root;
                await Browse(new PhoneLocation(route, app, path));
            }
            else
            {
                string message = loaded.Apps.Count == 0
                    ? "No photos, videos, or File Sharing apps are available."
                    : "Expand Apps and select an app to browse its shared files.";
                DisplayEntries([], string.IsNullOrWhiteSpace(loaded.Warning) ? message : loaded.Warning);
            }
        }
        catch (Exception exception)
        {
            if (generation == browseGeneration)
                DisplayEntries([], exception.Message);
        }
    }

    private async Task Browse(PhoneLocation next)
    {
        int generation = ++browseGeneration;
        browsing?.Cancel();
        using var request = new CancellationTokenSource();
        browsing = request;
        location = next;
        DisplayEntries([], "Loading device files…");
        try
        {
            if (deletion is { } pending && next == pending.Location)
            {
                await pending.Result;
                if (generation != browseGeneration)
                    return;
            }
            var items = await Task.Run(() =>
            {
                using var files = source.Open(next);
                return files.List(next.Path, request.Token);
            }, request.Token);
            if (generation == browseGeneration)
                DisplayEntries(items, items.Count == 0 ? "This folder is empty." : "", ready: true);
        }
        catch (Exception exception)
        {
            if (generation == browseGeneration)
                DisplayEntries([], exception.Message);
        }
        finally
        {
            if (ReferenceEquals(browsing, request))
                browsing = null;
        }
    }

    private void DisplayEntries(IReadOnlyList<PhoneEntry> items, string message, bool ready = false)
    {
        entries = items.ToList();
        ApplyFileSort();
        folderReady = ready;
        BrowserMessage = message;
        NotifyBrowser();
    }

    private void NotifyBrowser()
    {
        Notify(nameof(Entries));
        Notify(nameof(FileBreadcrumbs));
        Notify(nameof(FileStatus));
        Notify(nameof(CanGoUp));
        Notify(nameof(CanUpload));
        Notify(nameof(HasSelection));
    }

    private void PopulateTree(PhoneApp? active)
    {
        iconLoading?.Cancel();
        iconLoading = null;
        populatingTree = true;
        try
        {
            AppsNode.Items.Clear();
            PhotosNode.IsSelected = false;
            AppsNode.IsSelected = false;
            AppsNode.Visibility = device?.Apps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            PhotosNode.Visibility = device?.HasMedia == true ? Visibility.Visible : Visibility.Collapsed;
            if (device is null)
                return;

            foreach (var app in device.Apps)
            {
                var item = new TreeViewItem
                {
                    Header = new AppNavigationLabel(app.Name, null),
                    HeaderTemplate = (DataTemplate)FindResource("AppNavigationHeader"),
                    Tag = app
                };
                AppsNode.Items.Add(item);
                if (app == active)
                {
                    AppsNode.IsExpanded = true;
                    item.IsSelected = true;
                }
            }
            if (active is null && device.HasMedia)
                PhotosNode.IsSelected = true;
        }
        finally { populatingTree = false; }
        if (device?.Apps.Count > 0)
            _ = LoadAppIcons(device);
    }

    private async Task LoadAppIcons(PhoneDevice requested)
    {
        if (source is not ApplePhoneSource apple)
            return;
        using var loading = new CancellationTokenSource();
        iconLoading = loading;
        var rows = AppsNode.Items.OfType<TreeViewItem>().ToDictionary(item => ((PhoneApp)item.Tag).Id);
        try
        {
            await Task.Run(() => apple.ReadIcons(requested, (app, bytes) =>
            {
                if (loading.IsCancellationRequested || DecodeIcon(bytes) is not { } bitmap)
                    return;
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (ReferenceEquals(device, requested) && rows.TryGetValue(app.Id, out var row))
                        row.Header = new AppNavigationLabel(app.Name, bitmap);
                });
            }, loading.Token));
        }
        catch (Exception error) when (error is IOException or ExternalException or EntryPointNotFoundException)
        {
        }
        finally
        {
            if (ReferenceEquals(iconLoading, loading))
                iconLoading = null;
        }
    }

    private static ImageSource? DecodeIcon(byte[] bytes)
    {
        try
        {
            using var data = new MemoryStream(bytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.StreamSource = data;
            bitmap.DecodePixelWidth = 48;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or FileFormatException)
        {
            return null;
        }
    }

    private sealed record AppNavigationLabel(string Name, ImageSource? Icon);

    private void AppsHeader_Click(object sender, MouseButtonEventArgs e)
    {
        if (AppsNode.HasItems)
        {
            AppsNode.IsExpanded = !AppsNode.IsExpanded;
            e.Handled = true;
        }
    }

    private async void DeviceTree_SelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (populatingTree || device is null)
            return;
        if (ReferenceEquals(e.NewValue, PhotosNode))
            await Browse(new PhoneLocation(device.Route, null, "/DCIM"));
        else if (e.NewValue is TreeViewItem { Tag: PhoneApp app })
            await Browse(new PhoneLocation(device.Route, app, "/Documents"));
    }

    private async void Up_Click(object sender, RoutedEventArgs e)
    {
        if (!CanGoUp || location is not { } current)
            return;
        await Browse(current with { Path = current.Path[..current.Path.LastIndexOf('/')] });
    }

    private async void Breadcrumb_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: FileBreadcrumb { CanNavigate: true } crumb } &&
            location is { } current && current.Path.StartsWith(crumb.Path + "/", StringComparison.Ordinal))
            await Browse(current with { Path = crumb.Path });
    }

    private async void Files_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Files.SelectedItem is PhoneEntry { IsFolder: true } entry && location is { } current &&
            ItemsControl.ContainerFromElement(Files, e.OriginalSource as DependencyObject) is ListViewItem)
            await Browse(current with { Path = entry.Path });
    }

    private void Files_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        Notify(nameof(HasSelection));
        Notify(nameof(FileStatus));
    }

    private void Files_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        NameColumn.Width = Math.Max(110, e.NewSize.Width - 32 - SizeHeader.Column.Width - ModifiedHeader.Column.Width);
    }

    private void Files_HeaderClick(object sender, RoutedEventArgs e)
    {
        string? property = e.OriginalSource switch
        {
            GridViewColumnHeader header when header == NameHeader => nameof(PhoneEntry.Name),
            GridViewColumnHeader header when header == SizeHeader => nameof(PhoneEntry.Size),
            GridViewColumnHeader header when header == ModifiedHeader => nameof(PhoneEntry.Modified),
            _ => null
        };
        if (property is null)
            return;
        sortDirection = property == sortProperty && sortDirection == ListSortDirection.Ascending
            ? ListSortDirection.Descending : ListSortDirection.Ascending;
        sortProperty = property;
        NameHeader.Tag = SizeHeader.Tag = ModifiedHeader.Tag = null;
        ((GridViewColumnHeader)e.OriginalSource).Tag = sortDirection == ListSortDirection.Ascending ? "▲" : "▼";
        ApplyFileSort();
    }

    private void ApplyFileSort()
    {
        var view = CollectionViewSource.GetDefaultView(entries);
        if (!view.CanSort)
            return;
        using (view.DeferRefresh())
        {
            view.SortDescriptions.Clear();
            view.SortDescriptions.Add(new SortDescription(nameof(PhoneEntry.IsFolder), ListSortDirection.Descending));
            view.SortDescriptions.Add(new SortDescription(sortProperty, sortDirection));
            if (sortProperty != nameof(PhoneEntry.Name))
                view.SortDescriptions.Add(new SortDescription(nameof(PhoneEntry.Name), ListSortDirection.Ascending));
        }
    }

    private void DevicePanes_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double dividerWidth = ((Grid)sender).ColumnDefinitions[1].Width.Value;
        SidebarColumn.MaxWidth = Math.Max(SidebarColumn.MinWidth, e.NewSize.Width - dividerWidth - FilesColumn.MinWidth);
    }

    private void FileMenu_Opened(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        menu.Resources = new ResourceDictionary
        {
            ["PanelBrush"] = FindResource("PanelBrush"),
            ["LineBrush"] = FindResource("LineBrush"),
            ["InkBrush"] = FindResource("InkBrush"),
            ["MutedBrush"] = FindResource("MutedBrush"),
            ["RowSelectedBrush"] = FindResource("RowSelectedBrush")
        };
        CopyItem.IsEnabled = HasSelection;
        SaveAsItem.IsEnabled = HasSelection && Files.SelectedItems.Count == 1 && Files.SelectedItem is PhoneEntry { IsFolder: false };
        DeleteItem.Visibility = location?.App is null ? Visibility.Collapsed : Visibility.Visible;
        DeleteItem.IsEnabled = CanDelete;
    }

    private async void Delete_Click(object sender, RoutedEventArgs e) => await DeleteSelection();

    private async void Files_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || Keyboard.Modifiers != ModifierKeys.None || !CanDelete)
            return;
        e.Handled = true;
        if (!e.IsRepeat)
            await DeleteSelection();
    }

    private async Task DeleteSelection()
    {
        if (!CanDelete || location is not { App: { } app } current)
            return;

        var selection = Files.SelectedItems.Cast<PhoneEntry>().ToArray();
        var confirmation = new DeleteWindow(app, selection) { Owner = this };
        ThemeService.PrepareForShow(confirmation, DarkMode);
        if (confirmation.ShowDialog() != true || location != current || !CanDelete)
            return;

        var operation = Task.Run(() => DeleteEntries(current, selection));
        deletion = (current, operation);
        NotifyBenchmarkControls();
        ShowExplorerCopy = false;
        TransferStatus = $"Deleting {selection.Length} selected {(selection.Length == 1 ? "item" : "items")}…";
        TransferSpeed = "";
        TransferProgress = 0;
        try
        {
            var result = await operation;
            if (location == current && folderReady)
                RemoveDeletedRows(result.Gone);
            TransferStatus = result.Status;
        }
        catch (IOException error)
        {
            TransferStatus = error.Message;
        }
        finally
        {
            deletion = null;
            NotifyBenchmarkControls();
            Notify(nameof(FileStatus));
        }
    }

    private void RemoveDeletedRows(IReadOnlyList<PhoneEntry> gone)
    {
        var view = (ListCollectionView)CollectionViewSource.GetDefaultView(entries);
        foreach (var entry in gone)
            if (view.Contains(entry))
                view.Remove(entry);
        if (entries.Count == 0)
            BrowserMessage = "This folder is empty.";
    }

    private DeletionResult DeleteEntries(PhoneLocation current, IReadOnlyList<PhoneEntry> selection)
    {
        var gone = new List<PhoneEntry>();
        int removed = 0;
        int missing = 0;
        var failures = new List<string>();
        try
        {
            using var files = source.Open(current);
            foreach (var entry in selection)
            {
                try
                {
                    if (files.Delete(entry))
                        removed++;
                    else
                        missing++;
                    gone.Add(entry);
                }
                catch (IOException error) { failures.Add(error.Message); }
            }
        }
        catch (IOException error) { return new DeletionResult(gone, error.Message); }
        string summary = $"Deleted {removed} {(removed == 1 ? "item" : "items")}.";
        if (missing > 0)
            summary += $" {missing} already gone.";
        if (failures.Count > 0)
            summary += $" Couldn’t delete {failures.Count}. {string.Join(" ", failures)}";
        return new DeletionResult(gone, summary);
    }

    private void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (!HasSelection || location is not { } current || Files.SelectedItems.Count != 1 || Files.SelectedItem is not PhoneEntry { IsFolder: false } entry)
            return;
        bool convert = ConvertHeic && PhotoExport.IsHeic(entry);
        string filename = TransferEngine.SafeName(entry.Name);
        var dialog = new SaveFileDialog
        {
            FileName = convert ? Path.ChangeExtension(filename, ".png") : filename,
            InitialDirectory = Directory.Exists(preferences.LastFolder) ? preferences.LastFolder : "",
            AddExtension = convert,
            DefaultExt = convert ? ".png" : "",
            Filter = convert ? "PNG image (*.png)|*.png" : ""
        };
        if (convert)
        {
            dialog.FileOk += (_, args) =>
            {
                if (Path.GetExtension(dialog.FileName).Equals(".png", StringComparison.OrdinalIgnoreCase))
                    return;
                dialog.FileName = Path.ChangeExtension(dialog.FileName, ".png");
                args.Cancel = true;
            };
        }
        if (dialog.ShowDialog(this) != true)
            return;
        RememberFolder(Path.GetDirectoryName(dialog.FileName)!);
        QueueDownload(new DownloadRequest(current, dialog.FileName, true, convert), [entry]);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (!HasSelection || location is not { } current)
            return;
        var selected = Files.SelectedItems.Cast<PhoneEntry>().ToArray();
        var dialog = new OpenFolderDialog { Title = "Choose a folder for the copied files", InitialDirectory = Directory.Exists(preferences.LastFolder) ? preferences.LastFolder : "" };
        if (dialog.ShowDialog(this) != true)
            return;
        RememberFolder(dialog.FolderName);
        QueueDownload(new DownloadRequest(current, dialog.FolderName, false, ConvertHeic), selected);
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (!CanUpload || location is not { } current)
            return;
        var dialog = new OpenFileDialog { Multiselect = true };
        if (dialog.ShowDialog(this) == true)
            QueueUpload(current, dialog.FileNames);
    }

    private void Files_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = CanUpload && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Files_Drop(object sender, DragEventArgs e)
    {
        if (CanUpload && location is { } current && e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            QueueUpload(current, paths);
        e.Handled = true;
    }

    private void Files_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        dragStart = Files.IsCopyDragSource(source) ? e.GetPosition(Files) : null;
        dragSelection = dragStart is not null && Keyboard.Modifiers == ModifierKeys.None &&
            ItemsControl.ContainerFromElement(Files, source) is ListViewItem { IsSelected: true } &&
            Files.SelectedItems.Count > 1 ? Files.SelectedItems.Cast<PhoneEntry>().ToArray() : null;
    }

    private void Files_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.Handled || preparingDrag || explorerCancellation is not null || dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed ||
            !HasSelection || location is not { } current)
            return;
        Point point = e.GetPosition(Files);
        if (Math.Abs(point.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(point.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        dragStart = null;
        var selected = dragSelection ?? Files.SelectedItems.Cast<PhoneEntry>().ToArray();
        if (dragSelection is not null)
            Files.RestoreDragSelection(dragSelection);
        dragSelection = null;
        var request = new CancellationTokenSource();
        var activity = new ExplorerTransfer.CopyActivity();
        explorerCancellation = request;
        explorerActivity = activity;
        NotifyBenchmarkControls();
        preparingDrag = true;
        try
        {
            ExplorerTransfer.Drag(source, current, selected,
                update => Dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(explorerCancellation, request) && !request.IsCancellationRequested)
                        ShowExplorerProgress(update);
                }),
                state => Dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(explorerCancellation, request))
                        SetExplorerState(state);
                }),
                activity, request.Token, ConvertHeic);
        }
        catch (Exception exception)
        {
            SetExplorerState(ExplorerTransfer.CopyState.Incomplete);
            ExplorerStatus = exception.Message;
        }
        finally { preparingDrag = false; }
    }

    private void QueueDownload(DownloadRequest request, PhoneEntry[]? selection, MissedCopy? retry = null)
    {
        int workers = request.Overwrite ? 1 : preferences.GetDownloadWorkers(request.Location.Route);
        var heicFallbacks = request.ConvertHeic ? new System.Collections.Concurrent.ConcurrentQueue<string>() : null;
        string label = retry is null ? $"Preparing copy to {request.Destination}…" : "Preparing to retry missed items…";
        Enqueue(new TransferJob(label, async (report, token) =>
        {
            var targets = retry is null
                ? TransferEngine.CreateTargets(selection!, request.Destination, request.Overwrite)
                : retry.Items.Select(item => item.Target).ToArray();
            IPhoneFiles files;
            try { files = await OpenDownloadConnection(request.Location, token).ConfigureAwait(false); }
            catch (IOException error)
            {
                throw new DownloadBatchException("The copy couldn’t start.",
                    targets.Select(item => new MissedDownload(item, error.Message)).ToArray());
            }
            using (files)
            {
                await TransferEngine.DownloadTargets(files, targets, request.Overwrite, report, token, workers,
                    workers > 1 ? () => source.Open(request.Location) : null, refreshSources: retry is not null,
                    heicFallback: heicFallbacks is null ? null : heicFallbacks.Enqueue)
                    .ConfigureAwait(false);
            }
        }, null, request, retry, heicFallbacks));
    }

    private async Task<IPhoneFiles> OpenDownloadConnection(PhoneLocation location, CancellationToken token)
    {
        try { return source.Open(location); }
        catch (DeviceConnectionException error) when (error.ErrorCode == 1)
        {
            await Task.Delay(250, token).ConfigureAwait(false);
            return source.Open(location);
        }
    }

    private void QueueUpload(PhoneLocation current, string[] paths)
    {
        string[] localFiles = paths.Where(File.Exists).ToArray();
        if (localFiles.Length == 0)
        {
            TransferStatus = "Choose individual files to upload to the shared folder.";
            return;
        }

        Enqueue(new TransferJob($"Copying {localFiles.Length} to {current.App!.Name}", (report, token) =>
        {
            using var files = source.Open(current);
            var uploads = localFiles.Select(path => new FileInfo(path)).ToArray();
            var progress = new TransferEngine.JobProgress(uploads.Sum(file => file.Length), uploads.Length, report);
            foreach (var file in uploads)
            {
                token.ThrowIfCancellationRequested();
                var transfer = progress.TrackFile(file.Name, file.Length);
                files.Upload(file.FullName, current.Path, transfer.Report, token, progress.ShowStatus);
                transfer.Complete();
            }
            return Task.CompletedTask;
        }, current));
    }

    private async void Enqueue(TransferJob job)
    {
        jobs.Enqueue(job);
        if (explorerCancellation is null)
            ShowExplorerCopy = false;
        if (processing)
        {
            TransferStatus = $"{jobs.Count} waiting · {TransferStatus}";
            return;
        }

        processing = true;
        NotifyBenchmarkControls();
        try
        {
            while (jobs.TryDequeue(out var pending))
            {
                using var tokenSource = new CancellationTokenSource();
                cancellation = tokenSource;
                Notify(nameof(DisplayedTransfer));
                TransferStatus = pending.Label;
                TransferProgress = 0;
                TransferSpeed = "";
                var progress = new Progress<TransferUpdate>(status =>
                {
                    if (cancellation == tokenSource)
                        ShowProgress(status);
                });

                try
                {
                    long started = Stopwatch.GetTimestamp();
                    await Task.Run(() => pending.Copy(((IProgress<TransferUpdate>)progress).Report, tokenSource.Token));
                    if (pending.Retry is { } finished && MissedCopies.Remove(finished) && !demo)
                        preferences.Save();
                    TransferProgress = 100;
                    TransferStatus = FormatCompletion(Stopwatch.GetElapsedTime(started)) +
                        PhotoExport.SummarizeFallbacks(pending.HeicFallbacks ?? []);
                    if (pending.Refresh is PhoneLocation changed && changed == location)
                        await Browse(changed);
                }
                catch (DownloadBatchException error) when (pending.Download is { } request)
                {
                    cancellation = null;
                    if (pending.Retry is { } attempted)
                        MissedCopies.Remove(attempted);
                    var missed = new MissedCopy(request, error.Missed);
                    MissedCopies.Add(missed);
                    if (!demo)
                        preferences.Save();
                    TransferStatus = error.Message + PhotoExport.SummarizeFallbacks(pending.HeicFallbacks ?? []);
                    Notify(nameof(DisplayedTransfer));
                    Notify(nameof(HasMissedDownloads));
                    if (!error.Canceled)
                        ShowMissedDownloads([missed]);
                }
                catch (OperationCanceledException) { TransferStatus = "Copy canceled"; }
                catch (Exception exception) { TransferStatus = exception.Message; }
                finally
                {
                    cancellation = null;
                    Notify(nameof(HasMissedDownloads));
                    Notify(nameof(DisplayedTransfer));
                    TransferSpeed = "";
                }
            }
        }
        finally
        {
            processing = false;
            NotifyBenchmarkControls();
        }
    }

    private void ReviewMissedFiles_Click(object sender, RoutedEventArgs e)
    {
        if (CanReviewMissedDownloads)
            ShowMissedDownloads(MissedCopies.ToArray());
    }

    private void ShowMissedDownloads(IReadOnlyList<MissedCopy> copies)
    {
        var groups = copies.Select(copy =>
            $"Destination · {copy.Request.Destination}{Environment.NewLine}{Environment.NewLine}" +
            string.Join(Environment.NewLine + Environment.NewLine, copy.Items.Select(item =>
                $"{item.DevicePath}{(item.Target.Entry.IsFolder ? Path.DirectorySeparatorChar.ToString() : "")}{Environment.NewLine}{item.Reason}")));
        var dialog = new MissedDownloadsWindow(preferences,
            string.Join(Environment.NewLine + Environment.NewLine, groups), rememberPlacement: !demo) { Owner = this };
        ThemeService.PrepareForShow(dialog, DarkMode);
        if (dialog.ShowDialog() == true)
            foreach (var copy in copies)
                QueueDownload(copy.Request, null, copy);
    }

    private void ShowProgress(TransferUpdate update)
    {
        if (update.Status is { } status)
        {
            TransferStatus = status + (jobs.Count == 0 ? "" : $" · {jobs.Count} waiting");
            TransferSpeed = "";
            return;
        }
        transferStatus = $"{update.Number} of {update.Count} · {update.Name} · {FileSize.Format(update.Bytes)} of {FileSize.Format(update.Total)}" +
            (jobs.Count == 0 ? "" : $" · {jobs.Count} waiting");
        transferSpeed = FormatRate(update.Bytes, update.Total, update.BytesPerSecond);
        double percent = update.Total > 0 ? 100.0 * update.Bytes / update.Total : 100.0 * update.CompletedFiles / update.Count;
        transferProgress = Math.Clamp(percent, 0, 99);
        Notify(nameof(DisplayedTransfer));
    }

    private void SetExplorerState(ExplorerTransfer.CopyState state)
    {
        if (state != ExplorerTransfer.CopyState.Abandoned)
            ShowExplorerCopy = true;
        switch (state)
        {
            case ExplorerTransfer.CopyState.Preparing:
                if (explorerCancellation?.IsCancellationRequested == true)
                    return;
                ExplorerStatus = "Preparing files for File Explorer…";
                ExplorerRate = "";
                ExplorerPercent = 0;
                lastExplorerUpdate = Stopwatch.GetTimestamp();
                explorerActivityTimer.Start();
                break;
            case ExplorerTransfer.CopyState.Starting:
                if (explorerCancellation?.IsCancellationRequested == true)
                    return;
                ExplorerStatus = "Starting copy to File Explorer…";
                ExplorerRate = "Estimating time remaining…";
                ExplorerPercent = 0;
                lastExplorerUpdate = Stopwatch.GetTimestamp();
                explorerActivityTimer.Start();
                break;
            case ExplorerTransfer.CopyState.Complete:
                explorerActivityTimer.Stop();
                ExplorerStatus = FormatCompletion(explorerActivity?.Elapsed ?? TimeSpan.Zero) +
                    PhotoExport.SummarizeFallbacks(explorerActivity?.HeicFallbacks ?? []);
                ExplorerPercent = 100;
                ExplorerRate = "";
                break;
            case ExplorerTransfer.CopyState.Incomplete:
                explorerActivityTimer.Stop();
                ExplorerStatus = explorerActivity is { } active && Volatile.Read(ref active.Failure) is { } failure
                    ? failure : "File Explorer ended the copy before all files arrived.";
                ExplorerRate = "";
                break;
            case ExplorerTransfer.CopyState.Canceled:
                explorerActivityTimer.Stop();
                ExplorerStatus = "Explorer copy canceled";
                ExplorerRate = "";
                break;
        }
        if (state is not (ExplorerTransfer.CopyState.Preparing or ExplorerTransfer.CopyState.Starting))
        {
            explorerCancellation?.Dispose();
            explorerCancellation = null;
            explorerActivity = null;
            if (processing)
                ShowExplorerCopy = false;
            NotifyBenchmarkControls();
        }
        Notify(nameof(DisplayedTransfer));
    }

    private void ShowExplorerProgress(ExplorerTransfer.CopyProgress update)
    {
        lastExplorerUpdate = Stopwatch.GetTimestamp();
        explorerPercent = update.Total == 0 ? 0 : Math.Min(99, Math.Floor(100.0 * update.Bytes / update.Total));
        explorerStatus = $"{explorerPercent:0}% · {FileSize.Format(update.Bytes)} of {FileSize.Format(update.Total)} · {update.Name}";
        explorerRate = update.Bytes >= update.Total
            ? "Finishing in File Explorer…"
            : FormatRate(update.Bytes, update.Total, update.BytesPerSecond);
        Notify(nameof(DisplayedTransfer));
    }

    private static string FormatRate(long bytes, long total, double rate)
    {
        if (total == 0 || bytes >= total)
            return "";
        if (rate <= 0)
            return "Estimating time remaining…";
        double seconds = Math.Ceiling((total - bytes) / rate);
        string time = seconds switch
        {
            >= 86400 => "over 1 day",
            >= 3600 => $"{(int)seconds / 3600}h {(int)seconds / 60 % 60}m",
            >= 60 => $"{(int)seconds / 60}m {(int)seconds % 60}s",
            _ => $"{(int)seconds}s"
        };
        return $"{rate / 1_000_000:0.0} MB/s · About {time} left";
    }

    private static string FormatCompletion(TimeSpan elapsed)
    {
        string duration = elapsed.TotalSeconds switch
        {
            < 1 => "under 1s",
            >= 86400 => $"{elapsed.Days}d {elapsed.Hours}h {elapsed.Minutes}m {elapsed.Seconds}s",
            >= 3600 => $"{elapsed.Hours}h {elapsed.Minutes}m {elapsed.Seconds}s",
            >= 60 => $"{elapsed.Minutes}m {elapsed.Seconds}s",
            _ => $"{elapsed.Seconds}s"
        };
        return $"Copy complete · {duration}";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (ShowExplorerCopy && explorerCancellation is { IsCancellationRequested: false } request)
        {
            request.Cancel();
            explorerActivityTimer.Stop();
            ExplorerStatus = "Canceling Explorer copy…";
            ExplorerRate = "";
        }
        else if (!ShowExplorerCopy)
            cancellation?.Cancel();
        Notify(nameof(DisplayedTransfer));
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (benchmarkCancellation is { } benchmark)
        {
            e.Cancel = true;
            benchmark.Cancel();
            BenchmarkStatus = "Canceling benchmark…";
            return;
        }
        if (deletion is not null || processing || explorerCancellation is not null || ExplorerTransfer.InProgress)
        {
            e.Cancel = true;
            TransferStatus = deletion is not null ? "Wait for deletion to finish before closing iSync."
                : "Wait for the current copy to finish before closing iSync.";
            return;
        }
        browsing?.Cancel();
        iconLoading?.Cancel();
        if (!demo)
        {
            preferences.SidebarWidth = SidebarColumn.Width.Value;
            preferences.CaptureWindow(this, wasMaximized);
            preferences.Save();
        }
    }

    private void RememberFolder(string folder)
    {
        preferences.LastFolder = folder;
        if (!demo)
            preferences.Save();
    }

    private void ToggleSettings(object sender, RoutedEventArgs e)
    {
        bool open = SettingsScroll.Visibility != Visibility.Visible;
        MainView.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        SettingsScroll.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SettingsGlyph.Text = open ? "\uE72B" : "\uE713";
        string label = open ? "Back" : "Settings";
        SettingsButton.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(SettingsButton, label);
        if (open && !BenchmarkRunning && !demo)
            _ = RefreshDevices(reloadSelection: false);
    }

    private async void BenchmarkDevice_Click(object sender, RoutedEventArgs e)
    {
        if (CanBenchmarkDevice)
            await BenchmarkConnections([selectedDownloadConnection]);
    }

    private async void BenchmarkAll_Click(object sender, RoutedEventArgs e)
    {
        if (CanBenchmarkAll)
            await BenchmarkConnections(downloadConnections.Where(choice => choice.Route is not null).ToArray());
    }

    private void CancelBenchmark_Click(object sender, RoutedEventArgs e)
    {
        benchmarkCancellation?.Cancel();
        BenchmarkStatus = "Canceling benchmark…";
    }

    private async Task BenchmarkConnections(IReadOnlyList<DeviceChoice> connections)
    {
        using var request = new CancellationTokenSource();
        benchmarkCancellation = request;
        var outcomes = new List<string>();
        int active = -1;
        NotifyBenchmarkControls();
        try
        {
            for (int index = 0; index < connections.Count; index++)
            {
                request.Token.ThrowIfCancellationRequested();
                active = index;
                int current = index;
                var connection = connections[index];
                string label = connections.Count == 1 ? connection.AccessibleName : $"{index + 1} of {connections.Count} · {connection.AccessibleName}";
                BenchmarkStatus = $"{label} · Finding files to benchmark…";
                var progress = new Progress<(int Workers, int Pass)>(update =>
                {
                    if (active == current && !request.IsCancellationRequested)
                        BenchmarkStatus = update.Workers == 0
                            ? $"{label} · Calibrating sample size…"
                            : $"{label} · {FormatWorkerCount(update.Workers)} · Pass {update.Pass} of {DownloadBenchmark.PassesPerWorker}";
                });
                try
                {
                    var result = await Task.Run(() => DownloadBenchmark.Run(source, connection.Route!,
                        (workers, pass) => ((IProgress<(int, int)>)progress).Report((workers, pass)), request.Token));
                    preferences.SetDownloadWorkers(connection.Route!, result.Best.Workers);
                    if (!demo)
                        preferences.Save();
                    Notify(nameof(DownloadWorkers));
                    string summary = $"{connection.AccessibleName} · Selected {FormatWorkerCount(result.Best.Workers)} at {result.Best.BytesPerSecond / 1_000_000:0.0} MB/s";
                    string measurements = string.Join(" · ", result.Measurements.Select(item =>
                        $"{FormatWorkerCount(item.Workers)} {item.BytesPerSecond / 1_000_000:0.0} MB/s"));
                    if (result.FailedWorkerCount is int failed)
                        summary += $" · Test stopped at {FormatWorkerCount(failed)} after a copy failed.";
                    outcomes.Add(summary + Environment.NewLine + measurements);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    outcomes.Add($"{connection.AccessibleName} · {error.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            outcomes.Add("Benchmark canceled.");
        }
        finally
        {
            active = -1;
            benchmarkCancellation = null;
            BenchmarkStatus = string.Join(Environment.NewLine + Environment.NewLine, outcomes);
            NotifyBenchmarkControls();
        }
    }

    private static string FormatWorkerCount(int count) => $"{count} {(count == 1 ? "worker" : "workers")}";

    private void NotifyBenchmarkControls()
    {
        Notify(nameof(BenchmarkRunning));
        Notify(nameof(CanSelectDownloadConnection));
        Notify(nameof(CanEditDownloadWorkers));
        Notify(nameof(CanBenchmarkDevice));
        Notify(nameof(CanBenchmarkAll));
        Notify(nameof(CanReviewMissedDownloads));
        Notify(nameof(HasSelection));
        Notify(nameof(CanUpload));
    }

    private void MinimizeClick(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void MaximizeClick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

    private void CloseClick(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void LicensesClick(object sender, RoutedEventArgs e)
    {
        var dialog = new LicenseWindow(preferences, rememberPlacement: !demo) { Owner = this };
        ThemeService.PrepareForShow(dialog, DarkMode);
        dialog.ShowDialog();
    }

    private void SetTransfer<T>(ref T field, T value) => Set(ref field, value, nameof(DisplayedTransfer));

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (!EqualityComparer<T>.Default.Equals(field, value))
        {
            field = value;
            Notify(name);
        }
    }

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private sealed record TransferJob(string Label, Func<Action<TransferUpdate>, CancellationToken, Task> Copy, PhoneLocation? Refresh,
        DownloadRequest? Download = null, MissedCopy? Retry = null, IEnumerable<string>? HeicFallbacks = null);
    private sealed record DeletionResult(IReadOnlyList<PhoneEntry> Gone, string Status);
}
