using System.Buffers;
using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace PhoneTransfer;

public static class ExplorerTransfer
{
    private const int CancelError = unchecked((int)0x800704C7);
    private static int operations;
    internal static bool InProgress => Volatile.Read(ref operations) != 0;
    internal record Item(PhoneEntry Entry, string RelativeName, string? StagedFile = null);
    internal enum CopyState { Preparing, Starting, Complete, Incomplete, Canceled, Abandoned }
    internal record CopyProgress(string Name, long Bytes, long Total, double BytesPerSecond);

    internal sealed class CopyActivity
    {
        public string? DeviceOperation;
        public string? Failure;
        public List<string> HeicFallbacks { get; } = [];
        public TimeSpan Elapsed;
    }

    internal static IReadOnlyList<Item> Describe(IPhoneSource source, PhoneLocation location, PhoneEntry[] selection,
        CancellationToken cancellation = default,
        Func<IPhoneFiles, PhoneEntry, (string File, bool Converted)>? stagePhoto = null)
    {
        var items = new List<Item>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IPhoneFiles? phone = null;
        try
        {
            foreach (var entry in selection)
                Visit(entry, "");
            return items;
        }
        finally { phone?.Dispose(); }

        void Visit(PhoneEntry entry, string folder)
        {
            cancellation.ThrowIfCancellationRequested();
            if (stagePhoto is not null && PhotoExport.IsHeic(entry))
            {
                var photo = stagePhoto(phone ??= source.Open(location), entry);
                string exportName = photo.Converted ? Path.ChangeExtension(entry.Name, ".png") : entry.Name;
                items.Add(new Item(entry with { Name = exportName, Size = new FileInfo(photo.File).Length },
                    ShellName(folder, exportName), photo.File));
                return;
            }
            string name = ShellName(folder, entry.Name);
            items.Add(new Item(entry, name));
            if (entry.IsFolder)
            {
                foreach (var child in (phone ??= source.Open(location)).List(entry.Path, cancellation))
                    Visit(child, name);
            }
        }

        string ShellName(string folder, string name)
        {
            string safe = TransferEngine.SafeName(name);
            string candidate = Path.Combine(folder, safe);
            for (int index = 2; !names.Add(candidate); index++)
                candidate = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(safe)} ({index}){Path.GetExtension(safe)}");
            if (candidate.Length >= 260)
                throw new IOException("Explorer drag-and-drop has a path length limit. Use Copy to Folder for this selection.");
            return candidate;
        }
    }

    internal static void Drag(IPhoneSource source, PhoneLocation location, PhoneEntry[] selection,
        Action<CopyProgress> progress, Action<CopyState> state, CopyActivity activity, CancellationToken cancellation,
        bool convertHeic = false)
    {
        if (InProgress)
            throw new IOException("Wait for the current Explorer copy to finish.");
        var data = new ShellFileData(source, location, selection, progress, state, activity, cancellation, convertHeic);
        int initialized = OleInitialize(0);
        Marshal.ThrowExceptionForHR(initialized);
        try
        {
            int result = DoDragDrop(data, new DragSource(cancellation), 1, out uint effect);
            Marshal.ThrowExceptionForHR(result);
            if (!data.IsRunning)
                data.Finish(result == 0x00040100 && effect == 1);
        }
        catch (Exception error)
        {
            data.EndOperation(Marshal.GetHRForException(error), 0, 0);
            throw;
        }
        finally { OleUninitialize(); }
    }

    [DllImport("ole32.dll")]
    private static extern int OleInitialize(nint reserved);

    [DllImport("ole32.dll")]
    private static extern void OleUninitialize();

    [DllImport("ole32.dll")]
    private static extern int DoDragDrop([MarshalAs(UnmanagedType.Interface)] IDataObject data,
        [MarshalAs(UnmanagedType.Interface)] IDropSource source, uint allowedEffects, out uint effect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalAlloc(uint flags, nuint bytes);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint memory);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint memory);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint memory);

    [ComVisible(true), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("00000121-0000-0000-C000-000000000046")]
    public interface IDropSource
    {
        [PreserveSig] int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool escapePressed, uint keyState);
        [PreserveSig] int GiveFeedback(uint effect);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class DragSource(CancellationToken cancellation) : IDropSource
    {
        public int QueryContinueDrag(bool escapePressed, uint keyState) =>
            escapePressed || cancellation.IsCancellationRequested ? 0x00040101 : (keyState & 1) == 0 ? 0x00040100 : 0;
        public int GiveFeedback(uint effect) => 0x00040102;
    }

    [ComVisible(true), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4")]
    public interface IAsyncOperation
    {
        void SetAsyncMode([MarshalAs(UnmanagedType.Bool)] bool enabled);
        void GetAsyncMode([MarshalAs(UnmanagedType.Bool)] out bool enabled);
        void StartOperation(nint bindContext);
        void InOperation([MarshalAs(UnmanagedType.Bool)] out bool running);
        void EndOperation(int result, nint bindContext, uint effects);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class ShellFileData(IPhoneSource source, PhoneLocation location, PhoneEntry[] selection,
        Action<CopyProgress> progress, Action<CopyState> state, CopyActivity activity, CancellationToken cancellation,
        bool convertHeic) : IDataObject, IAsyncOperation
    {
        private static readonly short Descriptors = unchecked((short)RegisterClipboardFormat("FileGroupDescriptorW"));
        private static readonly short Contents = unchecked((short)RegisterClipboardFormat("FileContents"));
        private static readonly short DropEffect = unchecked((short)RegisterClipboardFormat("Preferred DropEffect"));
        private const int FormatError = unchecked((int)0x80040064);
        private const int NotImplemented = unchecked((int)0x80004001);
        private const int AdvisoryUnsupported = unchecked((int)0x80040003);
        private readonly List<RemoteStream> streams = [];
        private readonly object sync = new();
        private readonly object progressSync = new();
        private readonly Lazy<Manifest> manifest = new(() => BuildManifest(source, location, selection, activity, cancellation,
            convertHeic ? Path.Combine(Path.GetTempPath(), "iSync-" + Guid.NewGuid().ToString("N")) : null));
        private readonly ReadSession session = new(source, location, activity);
        private string? temporaryFolder;
        private readonly Stopwatch timer = new();
        private long copied;
        private double lastReport;
        private bool asyncMode = true;
        private int running;
        private bool preparingManifest;
        private bool finished;
        public bool IsRunning => Volatile.Read(ref running) != 0;

        public void SetAsyncMode(bool enabled) => asyncMode = enabled;
        public void GetAsyncMode(out bool enabled) => enabled = asyncMode;
        public void InOperation(out bool active) => active = IsRunning;

        public void StartOperation(nint bindContext)
        {
            if (Interlocked.Exchange(ref running, 1) == 0)
                Interlocked.Increment(ref operations);
            BeginCopy();
        }

        public void EndOperation(int result, nint bindContext, uint effects)
        {
            try
            {
                bool canceled = result == CancelError && Volatile.Read(ref activity.Failure) is null;
                if (result < 0 && !canceled)
                    Interlocked.CompareExchange(ref activity.Failure, $"File Explorer reported an error (0x{result:X8}).", null);
                Finish(result == 0 && effects == 1, canceled);
            }
            finally
            {
                if (Interlocked.Exchange(ref running, 0) != 0)
                    Interlocked.Decrement(ref operations);
            }
        }

        internal void Finish(bool success, bool canceled = false)
        {
            RemoteStream[] opened;
            lock (sync)
            {
                if (finished)
                    return;
                finished = true;
                opened = streams.ToArray();
                streams.Clear();
            }
            try
            {
                foreach (var stream in opened)
                    stream.Dispose();
            }
            finally
            {
                session.Dispose();
                RemoveStage(temporaryFolder);
            }
            lock (progressSync)
            {
                if (canceled || cancellation.IsCancellationRequested)
                    state(CopyState.Canceled);
                else if (success && manifest.IsValueCreated && copied == manifest.Value.TotalBytes)
                {
                    timer.Stop();
                    activity.Elapsed = timer.Elapsed;
                    state(CopyState.Complete);
                }
                else
                    state(timer.IsRunning || preparingManifest || Volatile.Read(ref activity.Failure) is not null
                        ? CopyState.Incomplete : CopyState.Abandoned);
            }
        }

        private void BeginCopy()
        {
            lock (progressSync)
            {
                if (timer.IsRunning)
                    return;
                state(CopyState.Starting);
                timer.Start();
            }
        }

        private void ReportCopy(int index, long start, long throughByte)
        {
            var details = manifest.Value;
            long[] delivered = details.Delivered;
            lock (progressSync)
            {
                if (start > delivered[index] || throughByte <= delivered[index])
                    return;
                copied += throughByte - delivered[index];
                delivered[index] = throughByte;
                double elapsed = timer.Elapsed.TotalSeconds;
                if (lastReport != 0 && elapsed - lastReport < 0.15 && copied < details.TotalBytes)
                    return;
                lastReport = elapsed;
                double rate = elapsed >= 0.5 ? copied / elapsed : 0;
                progress(new CopyProgress(details.Items[index].RelativeName, copied, details.TotalBytes, rate));
            }
        }

        public int QueryGetData(ref FORMATETC format)
        {
            if (format.dwAspect != DVASPECT.DVASPECT_CONTENT)
                return FormatError;
            if (format.cfFormat == Descriptors || format.cfFormat == DropEffect)
                return (format.tymed & TYMED.TYMED_HGLOBAL) != 0 ? 0 : FormatError;
            if (format.cfFormat == Contents && (format.tymed & TYMED.TYMED_ISTREAM) != 0 &&
                format.lindex >= -1 && (!manifest.IsValueCreated || format.lindex < manifest.Value.Items.Count))
                return 0;
            return FormatError;
        }

        public void GetData(ref FORMATETC format, out STGMEDIUM medium)
        {
            CheckCancellation(cancellation);
            Marshal.ThrowExceptionForHR(QueryGetData(ref format));
            if (format.cfFormat == Descriptors)
            {
                medium = MakeGlobal(DescribeItems(GetManifest().Items));
                return;
            }
            if (format.cfFormat == DropEffect)
            {
                medium = MakeGlobal(BitConverter.GetBytes(1));
                return;
            }
            var items = GetManifest().Items;
            int index = format.lindex == -1 && items.Count == 1 ? 0 : format.lindex;
            if (index < 0 || index >= items.Count || items[index].Entry.IsFolder)
                throw new COMException("The requested item has no file stream.", FormatError);

            lock (sync)
            {
                if (finished)
                    throw new COMException("The transfer operation has ended.", FormatError);
                BeginCopy();
                var stream = new RemoteStream(session, items[index], (start, end) => ReportCopy(index, start, end), cancellation);
                streams.Add(stream);
                medium = new STGMEDIUM
                {
                    tymed = TYMED.TYMED_ISTREAM,
                    unionmember = Marshal.GetComInterfaceForObject(stream, typeof(IStream))
                };
            }
        }

        private Manifest GetManifest()
        {
            lock (sync)
            {
                if (finished)
                    throw new COMException("The transfer operation has ended.", FormatError);
                if (!manifest.IsValueCreated && !preparingManifest &&
                    selection.Any(entry => entry.IsFolder || convertHeic && PhotoExport.IsHeic(entry)))
                {
                    preparingManifest = true;
                    state(CopyState.Preparing);
                }
                Manifest result = manifest.Value;
                temporaryFolder = result.TemporaryFolder;
                return result;
            }
        }

        private static Manifest BuildManifest(IPhoneSource source, PhoneLocation location, PhoneEntry[] selection,
            CopyActivity activity, CancellationToken cancellation, string? stage)
        {
            bool stageCreated = false;
            if (selection.Any(entry => entry.IsFolder))
                Volatile.Write(ref activity.DeviceOperation, "Reading the folder list on the device…");
            try
            {
                var items = Describe(source, location, selection, cancellation, stage is null ? null : StagePhoto);
                return new Manifest(items, stage);
            }
            catch (Exception error)
            {
                RemoveStage(stage);
                if (error is IOException or UnauthorizedAccessException)
                    Interlocked.CompareExchange(ref activity.Failure, error.Message, null);
                throw;
            }
            finally { Volatile.Write(ref activity.DeviceOperation, null); }

            (string File, bool Converted) StagePhoto(IPhoneFiles files, PhoneEntry entry)
            {
                Volatile.Write(ref activity.DeviceOperation, $"Preparing {entry.Name} for export…");
                if (!stageCreated)
                {
                    Directory.CreateDirectory(stage!);
                    stageCreated = true;
                }
                string original = Path.Combine(stage!, Guid.NewGuid().ToString("N") + ".heic");
                string png = Path.ChangeExtension(original, ".png");
                using (var input = files.Read(entry))
                using (var output = File.Create(original))
                {
                    input.CopyToAsync(output, TransferEngine.BlockSize, cancellation).GetAwaiter().GetResult();
                    if (output.Length != entry.Size)
                        throw new IOException($"The device returned fewer bytes than expected for {entry.Name}.");
                }
                if (!PhotoExport.TryEncodePng(original, png, cancellation))
                {
                    File.Delete(png);
                    activity.HeicFallbacks.Add(entry.Path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                    return (original, false);
                }
                File.Delete(original);
                cancellation.ThrowIfCancellationRequested();
                return (png, true);
            }
        }

        private static void RemoveStage(string? stage)
        {
            if (stage is null || !Directory.Exists(stage))
                return;
            foreach (string file in Directory.EnumerateFiles(stage))
                File.Delete(file);
            Directory.Delete(stage);
        }

        private sealed record Manifest(IReadOnlyList<Item> Items, string? TemporaryFolder)
        {
            public long TotalBytes { get; } = Items.Sum(item => item.Entry.IsFolder ? 0 : item.Entry.Size);
            public long[] Delivered { get; } = new long[Items.Count];
        }

        private static byte[] DescribeItems(IReadOnlyList<Item> items)
        {
            const int stride = 592;
            var descriptors = new byte[checked(4 + stride * items.Count)];
            BitConverter.GetBytes(items.Count).CopyTo(descriptors, 0);
            for (int index = 0; index < items.Count; index++)
            {
                var item = items[index];
                int offset = 4 + index * stride;
                uint flags = 0x80004004;
                if (!item.Entry.IsFolder)
                {
                    flags |= 0x40;
                    BitConverter.GetBytes((uint)(item.Entry.Size >> 32)).CopyTo(descriptors, offset + 64);
                    BitConverter.GetBytes(unchecked((uint)item.Entry.Size)).CopyTo(descriptors, offset + 68);
                }
                if (item.Entry.Modified is DateTimeOffset timestamp)
                {
                    flags |= 0x20;
                    BitConverter.GetBytes(timestamp.ToFileTime()).CopyTo(descriptors, offset + 56);
                }
                BitConverter.GetBytes(flags).CopyTo(descriptors, offset);
                BitConverter.GetBytes(item.Entry.IsFolder ? 0x10 : 0x80).CopyTo(descriptors, offset + 36);
                Encoding.Unicode.GetBytes(item.RelativeName).CopyTo(descriptors, offset + 72);
            }
            return descriptors;
        }

        private static STGMEDIUM MakeGlobal(byte[] bytes)
        {
            nint memory = GlobalAlloc(0x0002, (nuint)bytes.Length);
            if (memory == 0)
                throw new OutOfMemoryException();
            nint data = GlobalLock(memory);
            if (data == 0)
            {
                GlobalFree(memory);
                throw new OutOfMemoryException();
            }
            try { Marshal.Copy(bytes, 0, data, bytes.Length); }
            finally { GlobalUnlock(memory); }
            return new STGMEDIUM { tymed = TYMED.TYMED_HGLOBAL, unionmember = memory };
        }

        public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
        {
            if (direction != DATADIR.DATADIR_GET)
                throw new COMException(null, NotImplemented);
            return new Formats(
            [
                Format(Descriptors, TYMED.TYMED_HGLOBAL),
                Format(Contents, TYMED.TYMED_ISTREAM),
                Format(DropEffect, TYMED.TYMED_HGLOBAL)
            ]);
        }

        private static FORMATETC Format(short format, TYMED medium) =>
            new() { cfFormat = format, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = medium };

        public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => throw new COMException(null, NotImplemented);
        public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
        {
            formatOut = formatIn;
            formatOut.ptd = 0;
            return 0x00040130;
        }
        public void SetData(ref FORMATETC format, ref STGMEDIUM medium, bool release) => throw new COMException(null, NotImplemented);
        public int DAdvise(ref FORMATETC format, ADVF flags, IAdviseSink sink, out int connection)
        {
            connection = 0;
            return AdvisoryUnsupported;
        }
        public void DUnadvise(int connection) => throw new COMException(null, AdvisoryUnsupported);
        public int EnumDAdvise(out IEnumSTATDATA enumAdvise)
        {
            enumAdvise = null!;
            return AdvisoryUnsupported;
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Formats(FORMATETC[] formats) : IEnumFORMATETC
    {
        private int index;

        public int Next(int count, FORMATETC[] entries, int[] fetched)
        {
            int copied = Math.Min(count, formats.Length - index);
            Array.Copy(formats, index, entries, 0, copied);
            index += copied;
            if (fetched is { Length: > 0 })
                fetched[0] = copied;
            return copied == count ? 0 : 1;
        }

        public int Skip(int count)
        {
            int skipped = Math.Min(count, formats.Length - index);
            index += skipped;
            return skipped == count ? 0 : 1;
        }

        public int Reset() { index = 0; return 0; }
        public void Clone(out IEnumFORMATETC copy) => copy = new Formats(formats) { index = index };
    }

    private static void CheckCancellation(CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested)
            throw new COMException("The iSync copy was canceled.", CancelError);
    }

    private sealed class ReadSession(IPhoneSource source, PhoneLocation location, CopyActivity activity) : IDisposable
    {
        private IPhoneFiles? files;
        public object Gate { get; } = new();
        public CopyActivity Activity => activity;
        public Stream Open(PhoneEntry entry) => (files ??= source.Open(location)).Read(entry);

        public void Dispose()
        {
            lock (Gate)
            {
                files?.Dispose();
                files = null;
            }
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class RemoteStream(ReadSession session, Item item,
        Action<long, long> progress, CancellationToken cancellation) : IStream, IDisposable
    {
        private readonly object sync = new();
        private readonly PhoneEntry entry = item.Entry;
        private readonly string openingFile = $"Opening {item.Entry.Name}…";
        private readonly string readingFile = $"Reading {item.Entry.Name}…";
        private readonly string? stagedFile = item.StagedFile;
        private Stream? stream;
        private bool disposed;
        private long position;

        private int ReadChunk(byte[] buffer, int count)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            CheckCancellation(cancellation);
            if (count == 0 || position >= entry.Size)
                return 0;

            lock (session.Gate)
            {
                CheckCancellation(cancellation);
                var activity = session.Activity;
                try
                {
                    if (stream is null)
                    {
                        Volatile.Write(ref activity.DeviceOperation, openingFile);
                        stream = stagedFile is null
                            ? new BufferedStream(session.Open(entry), TransferEngine.BlockSize) : File.OpenRead(stagedFile);
                        if (position != 0)
                            stream.Position = position;
                    }
                    Volatile.Write(ref activity.DeviceOperation, readingFile);
                    int read = stream.Read(buffer, 0, count);
                    CheckCancellation(cancellation);
                    if (read == 0)
                        throw new IOException("The device file ended before the Explorer copy completed.");
                    position += read;
                    if (position == entry.Size)
                        CloseFile();
                    return read;
                }
                catch (IOException error)
                {
                    Interlocked.CompareExchange(ref activity.Failure, error.Message, null);
                    CloseFile();
                    throw;
                }
                finally { Volatile.Write(ref activity.DeviceOperation, null); }
            }
        }

        private void CloseFile()
        {
            var opened = stream;
            stream = null;
            opened?.Dispose();
        }

        public void Read(byte[] buffer, int count, nint bytesRead)
        {
            lock (sync)
            {
                int read = ReadChunk(buffer, count);
                if (bytesRead != 0)
                    Marshal.WriteInt32(bytesRead, read);
                progress(position - read, position);
            }
        }

        public void Seek(long offset, int origin, nint newPosition)
        {
            lock (sync)
            {
                long target = (SeekOrigin)origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => checked(position + offset),
                    SeekOrigin.End => checked(entry.Size + offset),
                    _ => throw new ArgumentOutOfRangeException(nameof(origin))
                };
                ObjectDisposedException.ThrowIf(disposed, this);
                if (target < 0 || target > entry.Size)
                    throw new IOException("Invalid file position.");
                CheckCancellation(cancellation);
                if (stream is not null)
                {
                    lock (session.Gate)
                    {
                        CheckCancellation(cancellation);
                        var activity = session.Activity;
                        Volatile.Write(ref activity.DeviceOperation, readingFile);
                        try { stream.Position = target; }
                        catch (IOException error)
                        {
                            Interlocked.CompareExchange(ref activity.Failure, error.Message, null);
                            throw;
                        }
                        finally { Volatile.Write(ref activity.DeviceOperation, null); }
                    }
                }
                position = target;
                if (newPosition != 0)
                    Marshal.WriteInt64(newPosition, target);
            }
        }

        public void Stat(out STATSTG stats, int flags) =>
            stats = new STATSTG { type = 2, cbSize = entry.Size, pwcsName = (flags & 1) == 0 ? entry.Name : null! };

        public unsafe void CopyTo(IStream target, long count, nint bytesRead, nint bytesWritten)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(TransferEngine.BlockSize);
            long total = 0;
            try
            {
                while (total < count)
                {
                    int read;
                    lock (sync)
                    {
                        read = ReadChunk(buffer, (int)Math.Min(TransferEngine.BlockSize, count - total));
                        if (read == 0)
                            break;
                        int written = 0;
                        target.Write(buffer, read, (nint)(&written));
                        if (written != read)
                            throw new IOException("Explorer accepted only part of the file.");
                        progress(position - read, position);
                    }
                    total += read;
                }
                if (bytesRead != 0)
                    Marshal.WriteInt64(bytesRead, total);
                if (bytesWritten != 0)
                    Marshal.WriteInt64(bytesWritten, total);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        public void Dispose()
        {
            lock (sync)
            {
                disposed = true;
                lock (session.Gate)
                    CloseFile();
            }
        }

        public void Clone(out IStream clone) => throw new COMException(null, unchecked((int)0x80004001));

        public void Write(byte[] buffer, int count, nint bytesWritten) => throw new UnauthorizedAccessException();
        public void SetSize(long size) => throw new UnauthorizedAccessException();
        public void Commit(int flags) { }
        public void Revert() => throw new NotSupportedException();
        public void LockRegion(long offset, long count, int type) => throw new NotSupportedException();
        public void UnlockRegion(long offset, long count, int type) => throw new NotSupportedException();
    }
}
