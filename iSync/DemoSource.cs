using System.IO;

namespace PhoneTransfer;

internal sealed class DemoSource : IPhoneSource
{
    private static readonly PhoneApp[] DemoApps = [new("eight", "8mm"), new("spc", "SPC"), new("vr", "VRPlayer")];

    private static readonly DeviceChoice[] Choices =
    [
        new(new DeviceRoute("demo", DeviceTransport.Usb), "Demo iPhone"),
        new(new DeviceRoute("demo", DeviceTransport.WiFi), "Demo iPhone"),
        new(new DeviceRoute("apps-only", DeviceTransport.WiFi), "Demo iPad"),
        new(new DeviceRoute("photos-only", DeviceTransport.Usb), "Demo Photos")
    ];

    public IReadOnlyList<DeviceChoice> Discover() => Choices;

    public PhoneDevice Connect(DeviceRoute route) => new(route,
        route.Id == "photos-only" ? [] : DemoApps, route.Id != "apps-only");
    public IPhoneFiles Open(PhoneLocation location) => new Files(location.App?.Id);

    private sealed class Files(string? app) : IPhoneFiles
    {
        private static readonly DateTimeOffset Date = new(2026, 12, 26, 11, 24, 0, TimeSpan.Zero);
        public IReadOnlyList<PhoneEntry> List(string path, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            PhoneEntry File(string name, long size) => new(path + "/" + name, name, false, size, Date);
            PhoneEntry Folder(string name) => new(path + "/" + name, name, true, 0, Date);

            return (app, path) switch
            {
                (null, "/DCIM") => [Folder("2026-12"), Folder("2026-11")],
                (null, _) => [File("IMG_0184.HEIC", 4_372_410), File("IMG_0185.MOV", 24_000_000)],
                ("spc", "/Documents") => [Folder("Trash"), File("Sample video data.bin", 256 * 1024 * 1024)],
                ("spc", _) => [File("Sample archive.bin", 8 * 1024 * 1024)],
                (_, _) => []
            };
        }

        public Stream Read(PhoneEntry entry) => new DemoStream(entry.Size);
        public bool Delete(PhoneEntry entry) => throw new IOException("Connect a device to delete shared files.");
        public void Upload(string localPath, string parentPath, Action<long> progress, CancellationToken cancellation,
            Action<string>? status = null) =>
            throw new IOException("Connect a real device to upload files.");
        public void Dispose() { }
    }

    private sealed class DemoStream(long length) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get; set; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = (int)Math.Min(count, length - Position);
            buffer.AsSpan(offset, read).Fill(0x35);
            Position += read;
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            long position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => Position + offset,
                SeekOrigin.End => length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (position < 0 || position > length)
                throw new IOException("Invalid sample file position.");
            return Position = position;
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
