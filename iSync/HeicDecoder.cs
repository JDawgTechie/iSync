using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PhoneTransfer;

internal static unsafe class HeicDecoder
{
    private const string Library = AppleNative.Heif;
    private const CallingConvention Convention = CallingConvention.Cdecl;
    private const int RgbColorSpace = 1;
    private const int InterleavedChannel = 10;
    private const int InterleavedRgb8 = 10;
    private const int InterleavedRgba8 = 11;
    private const int InterleavedRgb16LittleEndian = 14;
    private const int InterleavedRgba16LittleEndian = 15;

    private static readonly Lazy<bool> Initialized = new(() =>
    {
        AppleNative.EnsureResolver();
        return heif_init(0).Code == 0;
    });

    internal static BitmapSource? Decode(FileStream input, CancellationToken cancellation, out byte[]? colorProfile)
    {
        colorProfile = null;
        if (input.Length == 0 || !Initialized.Value)
            return null;

        using var map = MemoryMappedFile.CreateFromFile(input, null, 0, MemoryMappedFileAccess.Read,
            HandleInheritability.None, leaveOpen: true);
        using var view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        byte* data = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref data);
        nint context = 0;
        nint handle = 0;
        nint image = 0;
        try
        {
            context = heif_context_alloc();
            if (context == 0 ||
                heif_context_read_from_memory_without_copy(context, data + view.PointerOffset, (nuint)input.Length, 0).Code != 0 ||
                heif_context_get_primary_image_handle(context, out handle).Code != 0)
                return null;

            bool alpha = heif_image_handle_has_alpha_channel(handle) != 0;
            bool highDepth = heif_image_handle_get_luma_bits_per_pixel(handle) > 8;
            int chroma = (highDepth, alpha) switch
            {
                (true, true) => InterleavedRgba16LittleEndian,
                (true, false) => InterleavedRgb16LittleEndian,
                (false, true) => InterleavedRgba8,
                _ => InterleavedRgb8
            };
            cancellation.ThrowIfCancellationRequested();
            if (heif_decode_image(handle, out image, RgbColorSpace, chroma, 0).Code != 0)
                return null;
            cancellation.ThrowIfCancellationRequested();

            int width = heif_image_get_width(image, InterleavedChannel);
            int height = heif_image_get_height(image, InterleavedChannel);
            int depth = heif_image_get_bits_per_pixel_range(image, InterleavedChannel);
            byte* plane = heif_image_get_plane_readonly2(image, InterleavedChannel, out nuint nativeStride);
            int channels = alpha ? 4 : 3;
            int stride = checked(width * channels * (highDepth ? 2 : 1));
            if (plane == null || width <= 0 || height <= 0 || depth is < 8 or > 16 ||
                nativeStride < (nuint)stride || (long)stride * height > Array.MaxLength)
                return null;

            byte[] pixels = GC.AllocateUninitializedArray<byte>(stride * height);
            bool premultiplied = alpha && heif_image_is_premultiplied_alpha(image) != 0;
            for (int row = 0; row < height; row++)
            {
                cancellation.ThrowIfCancellationRequested();
                var source = new ReadOnlySpan<byte>(plane + (nuint)row * nativeStride, stride);
                Span<byte> target = pixels.AsSpan(row * stride, stride);
                source.CopyTo(target);
                if (highDepth && depth < 16)
                {
                    uint maximum = (1u << depth) - 1;
                    var samples = MemoryMarshal.Cast<byte, ushort>(target);
                    for (int index = 0; index < samples.Length; index++)
                        samples[index] = (ushort)((Math.Min(samples[index], maximum) * 65535 + maximum / 2) / maximum);
                }
                else if (!highDepth && alpha)
                {
                    for (int index = 0; index < stride; index += 4)
                        (target[index], target[index + 2]) = (target[index + 2], target[index]);
                }
            }

            nuint profileSize = heif_image_get_raw_color_profile_size(image);
            if (profileSize > 0 && profileSize <= 4 * 1024 * 1024)
            {
                byte[] profile = new byte[(int)profileSize];
                fixed (byte* profileData = profile)
                    if (heif_image_get_raw_color_profile(image, profileData).Code == 0)
                        colorProfile = profile;
            }
            PixelFormat format = (highDepth, alpha, premultiplied) switch
            {
                (true, true, true) => PixelFormats.Prgba64,
                (true, true, false) => PixelFormats.Rgba64,
                (true, false, _) => PixelFormats.Rgb48,
                (false, true, true) => PixelFormats.Pbgra32,
                (false, true, false) => PixelFormats.Bgra32,
                _ => PixelFormats.Rgb24
            };
            return BitmapSource.Create(width, height, 96, 96, format, null, pixels, stride);
        }
        finally
        {
            if (image != 0)
                heif_image_release(image);
            if (handle != 0)
                heif_image_handle_release(handle);
            if (context != 0)
                heif_context_free(context);
            view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HeifError
    {
        public int Code;
        public int Subcode;
        public nint Message;
    }

    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern HeifError heif_init(nint parameters);
    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern nint heif_context_alloc();
    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern void heif_context_free(nint context);
    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern HeifError heif_context_read_from_memory_without_copy(nint context, byte* data, nuint size, nint options);
    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern HeifError heif_context_get_primary_image_handle(nint context, out nint handle);
    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int heif_image_handle_has_alpha_channel(nint handle);
    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int heif_image_handle_get_luma_bits_per_pixel(nint handle);
    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern void heif_image_handle_release(nint handle);
    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern HeifError heif_decode_image(nint handle, out nint image, int colorspace, int chroma, nint options);
    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern void heif_image_release(nint image);
    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int heif_image_get_width(nint image, int channel);
    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int heif_image_get_height(nint image, int channel);
    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int heif_image_get_bits_per_pixel_range(nint image, int channel);
    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern byte* heif_image_get_plane_readonly2(nint image, int channel, out nuint stride);
    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int heif_image_is_premultiplied_alpha(nint image);
    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern nuint heif_image_get_raw_color_profile_size(nint image);
    [DllImport(Library, CallingConvention = Convention, ExactSpelling = true)]
    private static extern HeifError heif_image_get_raw_color_profile(nint image, byte* profile);
}
