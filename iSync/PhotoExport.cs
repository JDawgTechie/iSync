using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;

namespace PhoneTransfer;

internal static class PhotoExport
{
    private static readonly SemaphoreSlim ConversionSlots = new(2);

    internal static bool IsHeic(PhoneEntry entry) =>
        !entry.IsFolder && Path.GetExtension(entry.Name).Equals(".heic", StringComparison.OrdinalIgnoreCase);

    internal static bool TryEncodePng(string source, string destination, CancellationToken cancellation)
    {
        ConversionSlots.Wait(cancellation);
        try { return EncodePng(source, destination, cancellation); }
        finally { ConversionSlots.Release(); }
    }

    private static bool EncodePng(string source, string destination, CancellationToken cancellation)
    {
        using var input = File.OpenRead(source);
        try
        {
            var image = HeicDecoder.Decode(input, cancellation, out byte[]? profile);
            if (image is null)
                return false;
            cancellation.ThrowIfCancellationRequested();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            encoder.Save(output);
            if (profile is not null)
                WriteColorProfile(output, profile, cancellation);
            return true;
        }
        catch (Exception error) when (error is FormatException or NotSupportedException or COMException or
            ArgumentException or InvalidOperationException or OverflowException)
        {
            return false;
        }
    }

    private static void WriteColorProfile(FileStream png, byte[] profile, CancellationToken cancellation)
    {
        const int insertionPoint = 33;
        using var chunk = new MemoryStream();
        chunk.Write(new byte[4]);
        chunk.Write("iCCPHEIC profile\0\0"u8);
        using (var compressed = new ZLibStream(chunk, CompressionLevel.Optimal, leaveOpen: true))
            compressed.Write(profile);
        chunk.Write(new byte[4]);
        Span<byte> bytes = chunk.GetBuffer().AsSpan(0, (int)chunk.Length);
        BinaryPrimitives.WriteInt32BigEndian(bytes, bytes.Length - 12);
        uint crc = uint.MaxValue;
        foreach (byte value in bytes[4..^4])
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0u);
        }
        BinaryPrimitives.WriteUInt32BigEndian(bytes[^4..], ~crc);

        byte[] buffer = new byte[128 * 1024];
        long position = png.Length;
        while (position > insertionPoint)
        {
            cancellation.ThrowIfCancellationRequested();
            int count = (int)Math.Min(buffer.Length, position - insertionPoint);
            position -= count;
            png.Position = position;
            png.ReadExactly(buffer.AsSpan(0, count));
            png.Position = position + bytes.Length;
            png.Write(buffer, 0, count);
        }
        png.Position = insertionPoint;
        png.Write(bytes);
    }

    internal static string SummarizeFallbacks(IEnumerable<string> paths)
    {
        var files = paths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        return files.Length == 0 ? "" : $" · Couldn’t convert; saved as HEIC: {string.Join(", ", files)}";
    }
}
