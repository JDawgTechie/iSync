using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace PhoneTransfer;

internal record PhoneApp(string Id, string Name);
internal enum DeviceTransport { Usb = 1, WiFi = 2 }
internal record DeviceRoute(string Id, DeviceTransport Transport)
{
    internal int Open(out nint handle) =>
        AppleNative.idevice_new_with_options(out handle, Id, Transport == DeviceTransport.Usb ? 2 : 4);
}
public sealed record DeviceChoice
{
    internal DeviceChoice(DeviceRoute? route, string name)
    {
        Route = route;
        Name = name;
    }

    internal DeviceRoute? Route { get; }
    public string Name { get; }
    public bool IsUsb => Route?.Transport == DeviceTransport.Usb;
    public bool IsWiFi => Route?.Transport == DeviceTransport.WiFi;
    public string AccessibleName => IsUsb ? $"{Name} (USB)" : IsWiFi ? $"{Name} (Wi-Fi)" : Name;
}
internal record PhoneDevice(DeviceRoute Route, IReadOnlyList<PhoneApp> Apps, bool HasMedia, string? Warning = null);
internal record PhoneLocation(DeviceRoute Route, PhoneApp? App, string Path)
{
    internal string Root => App is null ? "/DCIM" : "/Documents";
}

internal record PhoneEntry(string Path, string Name, bool IsFolder, long Size, DateTimeOffset? Modified)
{
    public string SizeLabel => IsFolder ? "" : FileSize.Format(Size);
    public string DateLabel => Modified?.LocalDateTime.ToString("g") ?? "";
}

internal static class FileSize
{
    internal static string Format(long bytes)
    {
        ReadOnlySpan<string> units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} {units[unit]}" : $"{size:0.00} {units[unit]}";
    }
}

internal interface IPhoneSource
{
    IReadOnlyList<DeviceChoice> Discover();
    PhoneDevice Connect(DeviceRoute route);
    IPhoneFiles Open(PhoneLocation location);
}

internal interface IPhoneFiles : IDisposable
{
    int PreferredReadBlockSize => TransferEngine.BlockSize;
    IReadOnlyList<PhoneEntry> List(string path, CancellationToken cancellation = default);
    Stream Read(PhoneEntry entry);
    void ReconnectAfterReadFailure() { }
    void Upload(string localPath, string parentPath, Action<long> progress, CancellationToken cancellation,
        Action<string>? status = null);
    bool Delete(PhoneEntry entry);
}

internal sealed class DeviceConnectionException(string message, int errorCode) : IOException(message)
{
    public int ErrorCode { get; } = errorCode;
}

internal class DeviceFileReadException(string message) : IOException(message);
internal sealed class DeviceReadInterruptedException(string message) : DeviceFileReadException(message);

internal sealed class ApplePhoneSource : IPhoneSource
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeDeviceInfo
    {
        public nint Id;
        public DeviceTransport Transport;
        public nint ConnectionData;
    }

    public IReadOnlyList<DeviceChoice> Discover()
    {
        int status = AppleNative.idevice_get_device_list_extended(out var devices, out int count);
        var routes = new HashSet<DeviceRoute>();
        try
        {
            if (status == -3)
                return [];
            Require(status, "Find connected iPhones and iPads");
            for (int index = 0; index < count; index++)
            {
                nint value = Marshal.ReadIntPtr(devices, index * IntPtr.Size);
                if (value == 0)
                    continue;
                var info = Marshal.PtrToStructure<NativeDeviceInfo>(value);
                if (info.Transport is (DeviceTransport.Usb or DeviceTransport.WiFi) &&
                    Marshal.PtrToStringUTF8(info.Id) is { Length: > 0 } id)
                    routes.Add(new DeviceRoute(id, info.Transport));
            }
        }
        finally
        {
            if (devices != 0)
                AppleNative.idevice_device_list_extended_free(devices);
        }
        return routes.GroupBy(route => route.Id, StringComparer.Ordinal)
            .SelectMany(group =>
            {
                var ordered = group.OrderBy(route => route.Transport).ToArray();
                string name = ordered.Select(ReadDeviceName).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
                    ?? $"Apple device ({group.Key[^Math.Min(4, group.Key.Length)..]})";
                return ordered.Select(route => new DeviceChoice(route, name));
            })
            .OrderBy(choice => choice.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(choice => choice.Route!.Transport).ToArray();
    }

    private static string? ReadDeviceName(DeviceRoute route)
    {
        if (route.Open(out var device) != 0)
            return null;
        try
        {
            if (AppleNative.lockdownd_client_new(device, out var lockdown, "iSync") != 0)
                return null;
            try
            {
                if (AppleNative.lockdownd_get_value(lockdown, null, "DeviceName", out var nameNode) != 0)
                    return null;
                try { return AppleNative.String(nameNode); }
                finally { AppleNative.plist_free(nameNode); }
            }
            finally { AppleNative.lockdownd_client_free(lockdown); }
        }
        finally { AppleNative.idevice_free(device); }
    }

    public PhoneDevice Connect(DeviceRoute route)
    {
        Require(route.Open(out var device), "Connect to the device");
        try
        {
            Require(AppleNative.lockdownd_client_new_with_handshake(device, out var lockdown, "iSync"),
                "Unlock the selected device and tap Trust if asked, then refresh");
            AppleNative.lockdownd_client_free(lockdown);

            PhoneApp[] apps = [];
            bool hasMedia = false;
            var warnings = new List<string>();
            try { apps = BrowseApps(device); }
            catch (IOException error) { warnings.Add(error.Message); }
            try
            {
                using var photos = new ApplePhoneFiles(new PhoneLocation(route, null, "/DCIM"));
                hasMedia = photos.ContainsMedia();
            }
            catch (IOException error) { warnings.Add(error.Message); }
            return new PhoneDevice(route, apps, hasMedia, string.Join(" ", warnings));
        }
        finally { AppleNative.idevice_free(device); }
    }

    private static PhoneApp[] BrowseApps(nint device)
    {
        Require(AppleNative.instproxy_client_start_service(device, out var proxy, "iSync"), "Open File Sharing Apps");
        try
        {
            nint options = AppleNative.plist_new_dict();
            AppleNative.plist_dict_set_item(options, "ApplicationType", AppleNative.plist_new_string("User"));
            var attributes = AppleNative.plist_new_array();
            foreach (string attribute in new[] { "CFBundleIdentifier", "CFBundleDisplayName", "CFBundleName", "UIFileSharingEnabled" })
                AppleNative.plist_array_append_item(attributes, AppleNative.plist_new_string(attribute));
            AppleNative.plist_dict_set_item(options, "ReturnAttributes", attributes);
            try
            {
                Require(AppleNative.instproxy_browse(proxy, options, out var result), "Find File Sharing Apps");
                try
                {
                    var apps = new List<PhoneApp>();
                    uint count = AppleNative.plist_array_get_size(result);
                    for (uint i = 0; i < count; i++)
                    {
                        nint record = AppleNative.plist_array_get_item(result, i);
                        nint sharing = AppleNative.plist_dict_get_item(record, "UIFileSharingEnabled");
                        if (sharing == 0)
                            continue;
                        AppleNative.plist_get_bool_val(sharing, out byte enabled);
                        if (enabled == 0)
                            continue;
                        string? id = Get(record, "CFBundleIdentifier");
                        if (id is not null)
                            apps.Add(new PhoneApp(id, Get(record, "CFBundleDisplayName") ?? Get(record, "CFBundleName") ?? id));
                    }
                    return apps.OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
                }
                finally { AppleNative.plist_free(result); }
            }
            finally { AppleNative.plist_free(options); }
        }
        finally { AppleNative.instproxy_client_free(proxy); }

        static string? Get(nint node, string key) => AppleNative.String(AppleNative.plist_dict_get_item(node, key));
    }

    internal void ReadIcons(PhoneDevice phone, Action<PhoneApp, byte[]> onIcon, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested || phone.Route.Open(out var device) != 0)
            return;
        try
        {
            if (AppleNative.sbservices_client_start_service(device, out var service, "iSync") != 0)
                return;
            try
            {
                foreach (var app in phone.Apps)
                {
                    if (cancellation.IsCancellationRequested)
                        return;
                    int result = AppleNative.sbservices_get_icon_pngdata(service, app.Id, out var png, out ulong size);
                    try
                    {
                        if (result != 0 || png == 0 || size is 0 or > 4_194_304)
                            continue;
                        var bytes = new byte[(int)size];
                        Marshal.Copy(png, bytes, 0, bytes.Length);
                        onIcon(app, bytes);
                    }
                    finally
                    {
                        if (png != 0)
                            AppleNative.plist_mem_free(png);
                    }
                }
            }
            finally { AppleNative.sbservices_client_free(service); }
        }
        finally { AppleNative.idevice_free(device); }
    }

    public IPhoneFiles Open(PhoneLocation location) => new ApplePhoneFiles(location);

    internal static void Require(int result, string operation)
    {
        if (result != 0)
            throw new IOException($"{operation} (device error {result}).");
    }
}

internal sealed class ApplePhoneFiles : IPhoneFiles
{
    private const int UsbUploadBlockSize = 256 * 1024;
    private const int UsbDownloadBlockSize = 2 * 1024 * 1024;

    public int PreferredReadBlockSize => location.Route.Transport == DeviceTransport.Usb
        ? UsbDownloadBlockSize : TransferEngine.BlockSize;

    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".heic", ".heif", ".jpg", ".jpeg", ".png", ".gif", ".tif", ".tiff", ".dng", ".raw", ".bmp", ".webp", ".avif",
        ".mov", ".mp4", ".m4v", ".avi", ".3gp", ".mpg", ".mpeg", ".mts"
    };
    private nint device;
    private nint houseArrest;
    private nint afc;
    private readonly PhoneLocation location;

    internal ApplePhoneFiles(PhoneLocation location)
    {
        this.location = location;
        Connect();
    }

    private void Connect()
    {
        try
        {
            RequireConnection(location.Route.Open(out device), "The Apple device connection is unavailable.");
            if (location.App is null)
            {
                RequireConnection(AppleNative.afc_client_start_service(device, out afc, "iSync"),
                    "The device didn’t open its Photos & Videos connection.");
                return;
            }
            RequireConnection(AppleNative.house_arrest_client_start_service(device, out houseArrest, "iSync"),
                "The device didn’t open its File Sharing connection.");
            ApplePhoneSource.Require(AppleNative.house_arrest_send_command(houseArrest, "VendDocuments", location.App.Id), "Request shared documents");
            ApplePhoneSource.Require(AppleNative.house_arrest_get_result(houseArrest, out var response), "Check shared document access");
            try
            {
                string? error = AppleNative.String(AppleNative.plist_dict_get_item(response, "Error"));
                if (error is not null)
                    throw new IOException($"{location.App.Name} did not open its shared folder ({error}).");
            }
            finally { AppleNative.plist_free(response); }
            RequireConnection(AppleNative.afc_client_new_from_house_arrest_client(houseArrest, out afc),
                $"The device didn’t open the shared documents for {location.App.Name}.");
        }
        catch { Dispose(); throw; }
    }

    private void RequireConnection(int result, string message)
    {
        if (result == 0)
            return;
        string advice = location.Route.Transport == DeviceTransport.Usb
            ? "Keep the device unlocked and check the USB connection."
            : "Keep the device unlocked and check that it’s still on the same Wi-Fi network.";
        throw new DeviceConnectionException($"{message} {advice} (device error {result})", result);
    }

    public IReadOnlyList<PhoneEntry> List(string path, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        nint names = 0;
        ApplePhoneSource.Require(AppleNative.afc_read_directory(afc, path, ref names), "Read the device folder");
        try
        {
            var entries = new List<PhoneEntry>();
            string prefix = path.TrimEnd('/') + "/";
            foreach (var name in AppleNative.Strings(names))
            {
                cancellation.ThrowIfCancellationRequested();
                if (!IsDeviceEntryName(name))
                    continue;
                string fullPath = prefix + name;
                if (Stat(fullPath) is not { } metadata || metadata.Kind is not ("S_IFREG" or "S_IFDIR"))
                    continue;
                DateTimeOffset? date = metadata.ModifiedNanoseconds is long ticks
                    ? DateTimeOffset.FromUnixTimeMilliseconds(ticks / 1_000_000) : null;
                entries.Add(new PhoneEntry(fullPath, name, metadata.Kind == "S_IFDIR", metadata.Size ?? 0, date));
            }
            return entries.OrderByDescending(entry => entry.IsFolder)
                .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        finally { AppleNative.afc_dictionary_free(names); }
    }

    internal bool ContainsMedia()
    {
        const string mediaRoot = "/DCIM";
        var folders = new Queue<string>();
        folders.Enqueue(mediaRoot);
        bool folderUnavailable = false;
        while (folders.TryDequeue(out string? folder))
        {
            nint names = 0;
            int status = AppleNative.afc_read_directory(afc, folder, ref names);
            if (status == 8)
                continue;
            if (folder != mediaRoot && status is (7 or 10))
            {
                folderUnavailable = true;
                continue;
            }
            ApplePhoneSource.Require(status, "Check for photos and videos");
            try
            {
                string prefix = folder.TrimEnd('/') + "/";
                foreach (string name in AppleNative.Strings(names))
                {
                    if (!IsDeviceEntryName(name))
                        continue;
                    string path = prefix + name;
                    string? kind = Stat(path)?.Kind;
                    if (kind == "S_IFREG" && MediaExtensions.Contains(Path.GetExtension(name)))
                        return true;
                    if (kind == "S_IFDIR")
                        folders.Enqueue(path);
                }
            }
            finally { AppleNative.afc_dictionary_free(names); }
        }
        if (folderUnavailable)
            throw new IOException("Some photo folders could not be checked on this connection.");
        return false;
    }

    private static bool IsDeviceEntryName(string name) =>
        name is not ("" or "." or "..")
        && !name.Contains('/')
        && !name.StartsWith(".phone-transfer-", StringComparison.Ordinal);

    private readonly record struct FileDetails(string? Kind, long? Size, long? ModifiedNanoseconds);

    private FileDetails? Stat(string path)
    {
        int status = AppleNative.afc_get_file_info(afc, path, out var fields);
        if (status == 8)
            return null;
        ApplePhoneSource.Require(status, "Read device file details");
        try
        {
            string? kind = null;
            long? size = null;
            long? modified = null;
            for (int offset = 0; fields != 0; offset += 2 * IntPtr.Size)
            {
                nint keyPointer = Marshal.ReadIntPtr(fields, offset);
                if (keyPointer == 0)
                    break;
                nint valuePointer = Marshal.ReadIntPtr(fields, offset + IntPtr.Size);
                if (valuePointer == 0)
                    break;
                switch (Marshal.PtrToStringUTF8(keyPointer))
                {
                    case "st_ifmt":
                        kind = Marshal.PtrToStringUTF8(valuePointer);
                        break;
                    case "st_size":
                        size = ReadNumber(valuePointer);
                        break;
                    case "st_mtime":
                        modified = ReadNumber(valuePointer);
                        break;
                }
            }
            return new FileDetails(kind, size, modified);
        }
        finally { AppleNative.afc_dictionary_free(fields); }

        static long? ReadNumber(nint pointer) =>
            long.TryParse(Marshal.PtrToStringUTF8(pointer), NumberStyles.None, CultureInfo.InvariantCulture, out long value)
                ? value : null;
    }

    public Stream Read(PhoneEntry entry) => new AfcReadStream(afc, entry);

    public void ReconnectAfterReadFailure()
    {
        Dispose();
        Connect();
    }

    public bool Delete(PhoneEntry entry)
    {
        if (location.App is null || (location.Path != location.Root &&
            !location.Path.StartsWith(location.Root + "/", StringComparison.Ordinal)) ||
            !IsDeviceEntryName(entry.Name) || entry.Name.Contains('\0') ||
            !string.Equals(entry.Path, location.Path.TrimEnd('/') + "/" + entry.Name, StringComparison.Ordinal))
            throw new IOException("Only selected items in the current shared app folder can be deleted.");

        if (Stat(entry.Path) is not { } metadata)
            return false;
        string expectedKind = entry.IsFolder ? "S_IFDIR" : "S_IFREG";
        if (metadata.Kind != expectedKind ||
            (!entry.IsFolder && metadata.Size is long size && size != entry.Size) ||
            (entry.Modified is { } modified && metadata.ModifiedNanoseconds is long ticks &&
             ticks / 1_000_000 != modified.ToUnixTimeMilliseconds()))
            throw new IOException($"{entry.Name} changed on the device. Refresh and select it again.");

        int result = entry.IsFolder
            ? AppleNative.afc_remove_path_and_contents(afc, entry.Path)
            : AppleNative.afc_remove_path(afc, entry.Path);
        if (result == 8 && Stat(entry.Path) is null)
            return false;
        ApplePhoneSource.Require(result, $"Delete {entry.Name}");
        return true;
    }

    public void Upload(string localPath, string parentPath, Action<long> progress, CancellationToken cancellation,
        Action<string>? status = null)
    {
        string name = Path.GetFileName(localPath);
        string target = parentPath.TrimEnd('/') + "/" + name;
        if (Stat(target) is not null)
            throw new IOException($"The device already has a file named {name} in this folder.");
        string temporary = parentPath.TrimEnd('/') + "/.phone-transfer-" + Guid.NewGuid().ToString("N");
        using var source = File.OpenRead(localPath);
        long expected = source.Length;
        ApplePhoneSource.Require(AppleNative.afc_file_open(afc, temporary, 3, out ulong handle), "Create the device file");
        bool committed = false;
        try
        {
            long total = 0;
            int closeStatus;
            try
            {
                int blockSize = location.Route.Transport == DeviceTransport.Usb ? UsbUploadBlockSize : TransferEngine.BlockSize;
                byte[] buffer = new byte[blockSize];
                int count;
                while ((count = source.Read(buffer, 0, buffer.Length)) != 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                    unsafe
                    {
                        fixed (byte* data = buffer)
                        {
                            int result = AppleNative.afc_file_write(afc, handle, data, (uint)count, out uint written);
                            if (result != 0)
                                throw new IOException($"Couldn't upload {name} after sending {FileSize.Format(total)} of {FileSize.Format(expected)} (device error {result}).");
                            if (written != count)
                                throw new IOException("The device accepted only part of a write.");
                        }
                    }
                    total += count;
                    progress(total);
                }
            }
            finally
            {
                closeStatus = AppleNative.afc_file_close(afc, handle);
            }

            cancellation.ThrowIfCancellationRequested();
            if (total != expected)
                throw new IOException($"The size of {name} changed during the upload.");
            if (closeStatus != 0)
            {
                status?.Invoke($"Verifying {name} after the phone did not confirm the upload…");
                try { VerifyUpload(source, temporary, expected, cancellation); }
                catch (IOException error)
                {
                    throw new IOException($"The phone couldn't finish {name} (device error {closeStatus}). {error.Message}", error);
                }
            }
            cancellation.ThrowIfCancellationRequested();
            if (Stat(target) is not null)
                throw new IOException($"A file named {name} appeared in the destination during the transfer.");
            ApplePhoneSource.Require(AppleNative.afc_rename_path(afc, temporary, target), "Finish the device copy");
            committed = true;
        }
        finally
        {
            if (!committed && afc != 0)
                AppleNative.afc_remove_path(afc, temporary);
        }
    }

    private void VerifyUpload(Stream source, string temporary, long expected, CancellationToken cancellation)
    {
        ReconnectAfterReadFailure();
        var metadata = Stat(temporary);
        if (metadata?.Kind != "S_IFREG" || metadata.Value.Size != expected)
            throw new IOException("The temporary file on the phone is missing or incomplete.");

        source.Position = 0;
        using var uploaded = new AfcReadStream(afc, new PhoneEntry(temporary, "", false, expected, null));
        VerifyUploadBytes(source, uploaded, expected, cancellation);
    }

    internal static void VerifyUploadBytes(Stream source, Stream uploaded, long remaining, CancellationToken cancellation)
    {
        byte[] expected = new byte[TransferEngine.BlockSize];
        byte[] actual = new byte[expected.Length];
        while (remaining > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            int count = (int)Math.Min(remaining, expected.Length);
            source.ReadExactly(expected.AsSpan(0, count));
            uploaded.ReadExactly(actual.AsSpan(0, count));
            if (!expected.AsSpan(0, count).SequenceEqual(actual.AsSpan(0, count)))
                throw new IOException("The uploaded file differs from the original.");
            remaining -= count;
        }
    }

    public void Dispose()
    {
        if (afc != 0) { AppleNative.afc_client_free(afc); afc = 0; }
        if (houseArrest != 0) { AppleNative.house_arrest_client_free(houseArrest); houseArrest = 0; }
        if (device != 0) { AppleNative.idevice_free(device); device = 0; }
    }

    private sealed class AfcReadStream : Stream
    {
        private readonly nint afc;
        private ulong handle;
        private long position;

        internal AfcReadStream(nint afc, PhoneEntry entry)
        {
            this.afc = afc;
            Length = entry.Size;
            RequireRead(AppleNative.afc_file_open(afc, entry.Path, 1, out handle), "Open device file");
        }

        public override bool CanRead => handle != 0;
        public override bool CanSeek => handle != 0;
        public override bool CanWrite => false;
        public override long Length { get; }
        public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override unsafe int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            if (buffer.IsEmpty || position >= Length)
                return 0;
            fixed (byte* bytes = buffer)
            {
                uint count = (uint)Math.Min(buffer.Length, Length - position);
                int status = AppleNative.afc_file_read(afc, handle, bytes, count, out uint read);
                if (status != 14)
                    RequireRead(status, "Read from the device");
                position += read;
                return (int)read;
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            long next = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(position + offset),
                SeekOrigin.End => checked(Length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (next < 0 || next > Length)
                throw new IOException("The requested position is outside the device file.");
            ApplePhoneSource.Require(AppleNative.afc_file_seek(afc, handle, next, 0), "Seek in device file");
            return position = next;
        }

        protected override void Dispose(bool disposing)
        {
            if (handle != 0) { AppleNative.afc_file_close(afc, handle); handle = 0; }
            base.Dispose(disposing);
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private static void RequireRead(int result, string operation)
        {
            if (result is 1 or 4 or 11 or 12 or 20 or 21 or 30 or 32)
                throw new DeviceReadInterruptedException($"{operation} was interrupted (device error {result}).");
            if (result != 0)
                throw new DeviceFileReadException($"{operation} (device error {result}).");
        }
    }
}
