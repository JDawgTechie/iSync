using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;

namespace PhoneTransfer;

internal record TransferUpdate(string Name, long Bytes, long Total, double BytesPerSecond, int Number, int Count, int CompletedFiles, string? Status = null);
internal record DownloadTarget(PhoneEntry Entry, string Destination);
internal record DownloadRequest(PhoneLocation Location, string Destination, bool Overwrite, bool ConvertHeic = false);
internal record MissedCopy(DownloadRequest Request, IReadOnlyList<MissedDownload> Items);
internal record MissedDownload(DownloadTarget Target, string Reason)
{
    public string DevicePath => Target.Entry.Path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
}

internal sealed class DownloadBatchException(string message, IReadOnlyList<MissedDownload> missed, bool canceled = false)
    : IOException(message)
{
    public IReadOnlyList<MissedDownload> Missed { get; } = missed;
    public bool Canceled { get; } = canceled;
}

internal static class TransferEngine
{
    internal const int BlockSize = 1024 * 1024;
    internal const int MaxDownloadWorkers = 16;
    internal const int DefaultUsbDownloadWorkers = 2;
    private static readonly SearchValues<char> InvalidFileNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());

    internal static Task Download(IPhoneFiles files, IReadOnlyList<PhoneEntry> entries, string destination,
        bool saveAs, Action<TransferUpdate>? report, CancellationToken cancellation, int workers = 1,
        Func<IPhoneFiles>? openWorker = null, bool recoverDeviceErrors = false) =>
        DownloadTargets(files, CreateTargets(entries, destination, saveAs), saveAs, report, cancellation, workers, openWorker,
            recoverDeviceErrors);

    internal static IReadOnlyList<DownloadTarget> CreateTargets(IReadOnlyList<PhoneEntry> entries, string destination, bool saveAs)
    {
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return entries.Select(entry => new DownloadTarget(entry,
            saveAs ? destination : AvailablePath(destination, SafeName(entry.Name), entry.IsFolder, reserved))).ToArray();
    }

    internal static async Task DownloadTargets(IPhoneFiles files, IReadOnlyList<DownloadTarget> roots,
        bool overwrite, Action<TransferUpdate>? report, CancellationToken cancellation, int workers,
        Func<IPhoneFiles>? openWorker, bool recoverDeviceErrors = true, bool refreshSources = false,
        Action<string>? heicFallback = null)
    {
        var reserved = new HashSet<string>(roots.Select(item => item.Destination), StringComparer.OrdinalIgnoreCase);
        var plan = new List<DownloadTarget>();
        var sourceFolders = new Dictionary<string, IReadOnlyList<PhoneEntry>>(StringComparer.Ordinal);
        var failures = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var completed = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var root in roots)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!refreshSources)
                {
                    Plan(root);
                    continue;
                }
                try { Plan(root with { Entry = RefreshSource(root.Entry) }); }
                catch (IOException error)
                {
                    plan.Add(root);
                    failures[root.Destination] = error.Message;
                }
            }
        }
        catch (OperationCanceledException) when (recoverDeviceErrors && cancellation.IsCancellationRequested)
        {
            throw new DownloadBatchException("Copy canceled.",
                roots.Select(item => new MissedDownload(item, "Canceled before this item was copied.")).ToArray(), canceled: true);
        }

        var downloads = plan.Where(item => !item.Entry.IsFolder && !failures.ContainsKey(item.Destination)).ToArray();
        var photoOutputs = new Dictionary<string, (string Png, string Heic)>(StringComparer.OrdinalIgnoreCase);
        if (heicFallback is not null)
        {
            foreach (var item in downloads.Where(item => PhotoExport.IsHeic(item.Entry)))
            {
                string folder = Path.GetDirectoryName(item.Destination)!;
                photoOutputs[item.Destination] = overwrite
                    ? (item.Destination, AvailablePath(folder, Path.ChangeExtension(Path.GetFileName(item.Destination), ".heic"), false, reserved))
                    : (AvailablePath(folder, Path.ChangeExtension(Path.GetFileName(item.Destination), ".png"), false, reserved), item.Destination);
            }
        }
        int fileCount = downloads.Length;
        int workerCount = openWorker is null ? 1 : Math.Min(Math.Clamp(workers, 1, MaxDownloadWorkers), fileCount);
        var queue = new ConcurrentQueue<DownloadTarget>(workerCount == 1
            ? downloads : downloads.OrderByDescending(item => item.Entry.Size));
        var progress = new JobProgress(downloads.Sum(item => item.Entry.Size), fileCount, report);
        string? stopped = null;
        bool canceled = false;
        try
        {
            foreach (var folder in plan.Where(item => item.Entry.IsFolder))
            {
                cancellation.ThrowIfCancellationRequested();
                Directory.CreateDirectory(folder.Destination);
                completed.TryAdd(folder.Destination, 0);
            }
            if (workerCount <= 1)
            {
                await CopyQueue(files, cancellation).ConfigureAwait(false);
            }
            else
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                Task[] tasks = Enumerable.Range(0, workerCount).Select(worker => Task.Run(async () =>
                {
                    try
                    {
                        stop.Token.ThrowIfCancellationRequested();
                        IPhoneFiles? extra = null;
                        if (worker != 0)
                        {
                            try { extra = openWorker!(); }
                            catch (DeviceConnectionException) when (recoverDeviceErrors && !stop.IsCancellationRequested)
                            {
                                progress.ShowStatus("The device refused an extra connection. Continuing with fewer workers…");
                                return;
                            }
                        }
                        using var connection = extra;
                        await CopyQueue(connection ?? files, stop.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        stop.Cancel();
                        throw;
                    }
                })).ToArray();
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (recoverDeviceErrors && cancellation.IsCancellationRequested)
        {
            canceled = true;
            stopped = "Canceled before this item was copied.";
        }
        catch (Exception error) when (recoverDeviceErrors && error is IOException or UnauthorizedAccessException)
        {
            stopped = error.Message;
        }

        if (recoverDeviceErrors)
        {
            var pending = new List<MissedDownload>();
            var uncreatedFolders = new List<string>();
            foreach (var item in plan)
            {
                if (uncreatedFolders.Any(folder => item.Destination.StartsWith(folder, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (failures.TryGetValue(item.Destination, out string? failure) ||
                    !completed.ContainsKey(item.Destination))
                {
                    pending.Add(new MissedDownload(item, failure ?? (stopped is null
                        ? "The item was not copied." : "Not finished because the copy stopped.")));
                    if (item.Entry.IsFolder)
                        uncreatedFolders.Add(item.Destination.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar);
                }
            }
            if (pending.Count > 0)
            {
                string summary = canceled ? "Copy canceled" : "Copy incomplete";
                throw new DownloadBatchException(
                    $"{summary} · {progress.CompletedFiles} files copied · {pending.Count} {(pending.Count == 1 ? "item" : "items")} not transferred.",
                    pending, canceled);
            }
            cancellation.ThrowIfCancellationRequested();
        }

        async Task CopyQueue(IPhoneFiles connection, CancellationToken token)
        {
            byte[]? readBuffer = null;
            byte[]? writeBuffer = null;
            while (queue.TryDequeue(out var item))
            {
                token.ThrowIfCancellationRequested();
                readBuffer ??= new byte[connection.PreferredReadBlockSize];
                writeBuffer ??= new byte[readBuffer.Length];
                var file = report is null ? default : progress.TrackFile(item.Entry.Name, item.Entry.Size);
                async Task Copy()
                {
                    if (photoOutputs.TryGetValue(item.Destination, out var photo))
                    {
                        bool converted = await DownloadFile(connection, item.Entry, photo.Heic, overwrite, readBuffer, writeBuffer,
                            file.Report, token, photo.Png).ConfigureAwait(false);
                        if (!converted)
                            heicFallback!(item.Entry.Path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                    }
                    else
                    {
                        await DownloadFile(connection, item.Entry, item.Destination, overwrite, readBuffer, writeBuffer,
                            file.Report, token).ConfigureAwait(false);
                    }
                }
                try
                {
                    if (recoverDeviceErrors)
                        await RetryInterruptedFile(Copy, connection.ReconnectAfterReadFailure, item.Entry.Name, progress.ShowStatus, token)
                            .ConfigureAwait(false);
                    else
                        await Copy().ConfigureAwait(false);
                }
                catch (IncompleteDownloadException error)
                {
                    failures[item.Destination] = error.InnerException?.Message ?? error.Message;
                    if (error.InnerException is DeviceFileReadException and not DeviceReadInterruptedException)
                        continue;
                    throw;
                }
                completed.TryAdd(item.Destination, 0);
                file.Complete?.Invoke();
            }
        }

        void Plan(DownloadTarget item)
        {
            cancellation.ThrowIfCancellationRequested();
            plan.Add(item);
            if (!item.Entry.IsFolder)
                return;
            IReadOnlyList<PhoneEntry> children;
            try { children = files.List(item.Entry.Path, cancellation); }
            catch (IOException error) when (recoverDeviceErrors)
            {
                failures[item.Destination] = error.Message;
                return;
            }
            foreach (var child in children)
                Plan(new DownloadTarget(child, AvailablePath(item.Destination, SafeName(child.Name), child.IsFolder, reserved)));
        }

        PhoneEntry RefreshSource(PhoneEntry entry)
        {
            string parent = entry.Path[..entry.Path.LastIndexOf('/')];
            if (!sourceFolders.TryGetValue(parent, out var listing))
                sourceFolders[parent] = listing = files.List(parent, cancellation);
            return listing.FirstOrDefault(item => item.Path == entry.Path && item.IsFolder == entry.IsFolder)
                ?? throw new IOException("This item is no longer in the same folder on the device.");
        }
    }

    internal static async Task RetryInterruptedFile(Func<Task> copy, Action reconnect, string name,
        Action<string> status, CancellationToken cancellation)
    {
        const int maxRetries = 2;
        for (int attempt = 0; ; attempt++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (attempt > 0)
            {
                status($"Connection interrupted. Retrying “{name}” ({attempt} of {maxRetries})…");
                await Task.Delay(attempt == 1 ? 250 : 750, cancellation).ConfigureAwait(false);
            }
            try
            {
                if (attempt > 0)
                    reconnect();
                await copy().ConfigureAwait(false);
                return;
            }
            catch (IOException error) when (attempt < maxRetries &&
                error is DeviceReadInterruptedException or DeviceConnectionException { ErrorCode: 1 })
            {
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                string afterRetry = attempt > 0 ? " after retrying" : "";
                throw new IncompleteDownloadException($"Couldn’t copy “{name}”{afterRetry}. {error.Message}", error);
            }
        }
    }

    private sealed class IncompleteDownloadException(string message, Exception inner) : IOException(message, inner);

    internal sealed class JobProgress(long total, int count, Action<TransferUpdate>? report)
    {
        private readonly Stopwatch timer = Stopwatch.StartNew();
        private readonly object gate = new();
        private double lastUpdate = -1;
        private long transferred;
        private int completedFiles;
        public int CompletedFiles => Volatile.Read(ref completedFiles);

        public (Action<long> Report, Action Complete) TrackFile(string name, long size)
        {
            long previous = 0;
            return (position => Update(position, complete: false), () => Update(size, complete: true));

            void Update(long position, bool complete)
            {
                lock (gate)
                {
                    if (position > previous)
                    {
                        transferred += position - previous;
                        previous = position;
                    }
                    if (complete)
                        completedFiles++;
                    double elapsed = timer.Elapsed.TotalSeconds;
                    if (elapsed - lastUpdate < 0.15 && completedFiles != count)
                        return;
                    lastUpdate = elapsed;
                    int number = complete ? completedFiles : completedFiles + 1;
                    report?.Invoke(new TransferUpdate(name, transferred, total, elapsed >= 0.5 ? transferred / elapsed : 0,
                        number, count, completedFiles));
                }
            }
        }

        public void ShowStatus(string status)
        {
            if (report is null)
                return;
            lock (gate)
                report(new TransferUpdate("", transferred, total, 0, completedFiles + 1, count, completedFiles, status));
        }
    }

    private static async Task<bool> DownloadFile(IPhoneFiles files, PhoneEntry entry, string target, bool overwrite,
        byte[] readBuffer, byte[] writeBuffer, Action<long>? report, CancellationToken cancellation, string? png = null)
    {
        string partial = Path.Combine(Path.GetDirectoryName(target)!, ".isync-" + Guid.NewGuid().ToString("N") + ".partial");
        string? pngPartial = png is null ? null : partial + ".png";
        try
        {
            using (var input = files.Read(entry))
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                ValueTask write = ValueTask.CompletedTask;
                long bytes = 0;
                try
                {
                    while (true)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        int count = input.Read(readBuffer, 0, readBuffer.Length);
                        ValueTask waiting = write;
                        write = ValueTask.CompletedTask;
                        await waiting.ConfigureAwait(false);
                        if (count == 0)
                            break;
                        (readBuffer, writeBuffer) = (writeBuffer, readBuffer);
                        write = output.WriteAsync(writeBuffer.AsMemory(0, count), cancellation);
                        bytes += count;
                        report?.Invoke(bytes);
                    }
                }
                finally { await write.ConfigureAwait(false); }
                if (bytes != entry.Size)
                    throw new DeviceReadInterruptedException("The device returned fewer bytes than expected.");
                await output.FlushAsync(cancellation).ConfigureAwait(false);
            }
            cancellation.ThrowIfCancellationRequested();
            if (pngPartial is not null && PhotoExport.TryEncodePng(partial, pngPartial, cancellation))
            {
                cancellation.ThrowIfCancellationRequested();
                File.Move(pngPartial, png!, overwrite);
                return true;
            }
            cancellation.ThrowIfCancellationRequested();
            File.Move(partial, target, overwrite && png is null);
            return false;
        }
        finally
        {
            if (File.Exists(partial))
                File.Delete(partial);
            if (pngPartial is not null && File.Exists(pngPartial))
                File.Delete(pngPartial);
        }
    }

    internal static string SafeName(string name)
    {
        int invalid = name.AsSpan().IndexOfAny(InvalidFileNameChars);
        string clean = invalid < 0 ? name : string.Create(name.Length, (name, invalid), (destination, state) =>
        {
            state.name.AsSpan().CopyTo(destination);
            for (int i = state.invalid; i < destination.Length; i++)
                if (InvalidFileNameChars.Contains(destination[i]))
                    destination[i] = '_';
        });
        clean = clean.TrimEnd(' ', '.');
        if (string.IsNullOrWhiteSpace(clean))
            clean = "_";
        int dot = clean.IndexOf('.');
        ReadOnlySpan<char> deviceName = dot < 0 ? clean.AsSpan() : clean.AsSpan(0, dot);
        if (deviceName.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
            (deviceName.Length == 4 && char.IsDigit(deviceName[3]) &&
             (deviceName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || deviceName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))))
            clean = "_" + clean;
        return clean;
    }

    private static string AvailablePath(string directory, string name, bool folder, HashSet<string> reserved)
    {
        string extension = folder ? "" : Path.GetExtension(name);
        string stem = name[..(name.Length - extension.Length)];
        for (int suffix = 1; ; suffix++)
        {
            string candidate = Path.Combine(directory, suffix == 1 ? name : $"{stem} ({suffix}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate) && reserved.Add(candidate))
                return candidate;
        }
    }
}
