using System.Diagnostics;
using System.IO;

namespace PhoneTransfer;

internal static class DownloadBenchmark
{
    internal const int PassesPerWorker = 3;

    internal record Measurement(int Workers, double BytesPerSecond);
    internal record Result(Measurement Best, IReadOnlyList<Measurement> Measurements, int? FailedWorkerCount);

    internal sealed class PeakTracker
    {
        private const double MeaningfulChange = 0.025;
        private double peak;
        private int countsWithoutGain;
        private int dropsBelowPeak;

        internal bool Observe(double speed)
        {
            if (peak == 0 || speed >= peak * (1 + MeaningfulChange))
            {
                peak = speed;
                countsWithoutGain = 0;
                dropsBelowPeak = 0;
                return false;
            }

            countsWithoutGain++;
            if (speed <= peak * (1 - MeaningfulChange))
                dropsBelowPeak++;
            return dropsBelowPeak >= 2 || countsWithoutGain >= 3;
        }
    }

    internal static async Task<Result> Run(IPhoneSource source, DeviceRoute route, Action<int, int> progress,
        CancellationToken cancellation)
    {
        const int sampleFiles = TransferEngine.MaxDownloadWorkers * 2;
        int bytesPerFile = route.Transport == DeviceTransport.Usb ? 12 * TransferEngine.BlockSize : TransferEngine.BlockSize;
        var device = source.Connect(route);
        var locations = device.Apps.Select(app => new PhoneLocation(route, app, "/Documents")).ToList();
        if (device.HasMedia)
            locations.Insert(0, new PhoneLocation(route, null, "/DCIM"));

        foreach (var location in locations)
        {
            cancellation.ThrowIfCancellationRequested();
            PhoneEntry[] sample;
            try
            {
                using var files = source.Open(location);
                sample = FindSample(files, location.Path, sampleFiles, bytesPerFile, cancellation);
            }
            catch (IOException)
            {
                continue;
            }
            if (sample.Length < 2)
                continue;
            return await RunSample(source, location, sample, progress, cancellation).ConfigureAwait(false);
        }
        throw new IOException("At least two readable files in Photos & Videos or a shared app folder are needed to benchmark.");
    }

    private static PhoneEntry[] FindSample(IPhoneFiles files, string root, int count, int bytesPerFile,
        CancellationToken cancellation)
    {
        var candidates = new List<PhoneEntry>();
        int fullSizeCandidates = 0;
        var folders = new Queue<string>();
        folders.Enqueue(root);
        for (int scanned = 0; scanned < 16 && folders.TryDequeue(out var folder); scanned++)
        {
            cancellation.ThrowIfCancellationRequested();
            IReadOnlyList<PhoneEntry> items;
            try { items = files.List(folder, cancellation); }
            catch (IOException) { continue; }
            foreach (var entry in items)
            {
                if (entry.IsFolder)
                    folders.Enqueue(entry.Path);
                else if (entry.Size > 0)
                {
                    candidates.Add(entry);
                    if (entry.Size >= bytesPerFile)
                        fullSizeCandidates++;
                }
            }
            if (fullSizeCandidates >= count)
                break;
        }
        return candidates.OrderByDescending(entry => entry.Size).Take(count)
            .Select(entry => entry with { Size = Math.Min(entry.Size, bytesPerFile) }).ToArray();
    }

    private static async Task<Result> RunSample(IPhoneSource source, PhoneLocation location, PhoneEntry[] sample,
        Action<int, int> progress, CancellationToken cancellation)
    {
        int maxWorkers = Math.Min(TransferEngine.MaxDownloadWorkers, sample.Length);
        bool usb = location.Route.Transport == DeviceTransport.Usb;
        var measurements = new List<Measurement>();
        var peak = new PeakTracker();
        int? failedWorkerCount = null;
        var temporary = Directory.CreateTempSubdirectory("iSync-benchmark-");
        try
        {
            progress(0, 0);
            var calibration = ScaleSample(sample, (usb ? 48 : 2) * TransferEngine.BlockSize);
            double calibrationSeconds = await RunPass(calibration, 1, "calibration").ConfigureAwait(false);
            double calibrationSpeed = calibration.Sum(entry => entry.Size) / Math.Max(calibrationSeconds, 0.01);
            long targetBytes = (long)Math.Clamp(calibrationSpeed * 1.5,
                (usb ? 48 : 1) * TransferEngine.BlockSize,
                (usb ? 384 : 32) * TransferEngine.BlockSize);
            sample = ScaleSample(sample, targetBytes);
            long bytes = sample.Sum(entry => entry.Size);

            for (int workers = 1; workers <= maxWorkers; workers++)
            {
                var times = new double[PassesPerWorker];
                try
                {
                    for (int pass = 1; pass <= PassesPerWorker; pass++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        progress(workers, pass);
                        times[pass - 1] = await RunPass(sample, workers, $"{workers}-{pass}").ConfigureAwait(false);
                    }
                }
                catch (IOException) when (measurements.Count > 0)
                {
                    failedWorkerCount = workers;
                    break;
                }
                Array.Sort(times);
                double speed = bytes / times[times.Length / 2];
                measurements.Add(new Measurement(workers, speed));
                if (peak.Observe(speed))
                    break;
            }
        }
        finally { temporary.Delete(); }

        cancellation.ThrowIfCancellationRequested();
        return new Result(measurements.MaxBy(item => item.BytesPerSecond)!, measurements, failedWorkerCount);

        async Task<double> RunPass(PhoneEntry[] entries, int workers, string directory)
        {
            cancellation.ThrowIfCancellationRequested();
            var destination = temporary.CreateSubdirectory(directory);
            try
            {
                var timer = Stopwatch.StartNew();
                using (var files = source.Open(location))
                {
                    await TransferEngine.Download(files, entries, destination.FullName, false, null,
                        cancellation, workers, () => source.Open(location)).ConfigureAwait(false);
                }
                return timer.Elapsed.TotalSeconds;
            }
            finally { destination.Delete(recursive: true); }
        }
    }

    private static PhoneEntry[] ScaleSample(PhoneEntry[] sample, long budget)
    {
        PhoneEntry[] sorted = sample.OrderBy(entry => entry.Size).ToArray();
        for (int index = 0; index < sorted.Length; index++)
        {
            long size = Math.Min(sorted[index].Size, budget / (sorted.Length - index));
            sorted[index] = sorted[index] with { Size = size };
            budget -= size;
        }
        return sorted;
    }
}
