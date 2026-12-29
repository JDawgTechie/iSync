using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Reflection;

namespace PhoneTransfer;

internal static unsafe class AppleNative
{
    private const string Device = "libimobiledevice-1.0.dll";
    private const string Plist = "libplist-2.0.dll";
    internal const string Heif = "libheif.dll";
    private static readonly Dictionary<string, nint> Libraries = new(StringComparer.Ordinal);
    private static readonly Lazy<string> DeviceLibraryFolder =
        new(() => ExtractLibraries("Device Libraries", "iSync.Native.", "ISYNC_DEVICE_LIBRARY_FOLDER"));
    private static readonly Lazy<string> PhotoLibraryFolder =
        new(() => ExtractLibraries("Photo Libraries", "iSync.Heif.", "ISYNC_HEIF_LIBRARY_FOLDER"));

    static AppleNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(AppleNative).Assembly, (name, _, _) =>
        {
            if (name is not (Device or Plist or Heif))
                return 0;
            lock (Libraries)
            {
                if (Libraries.TryGetValue(name, out var handle))
                    return handle;
                string folder = name == Heif ? PhotoLibraryFolder.Value : DeviceLibraryFolder.Value;
                string path = Path.Combine(folder, name);
                handle = LoadLibraryExW(path, 0, 0x900);
                if (handle == 0)
                    throw new DllNotFoundException($"Could not load {name}. {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                Libraries.Add(name, handle);
                return handle;
            }
        });
    }

    internal static void EnsureResolver() { }

    private static string ExtractLibraries(string section, string prefix, string overrideVariable)
    {
        if (Environment.GetEnvironmentVariable(overrideVariable) is { } replacement &&
            Path.IsPathFullyQualified(replacement))
            return replacement;

        Assembly assembly = typeof(AppleNative).Assembly;
        string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(localData))
            throw new IOException("iSync needs a local app data folder to load its bundled libraries.");
        string folder = Path.Combine(localData, "iSync", section, assembly.ManifestModule.ModuleVersionId.ToString("N"));
        Directory.CreateDirectory(folder);
        foreach (string resource in assembly.GetManifestResourceNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal)))
        {
            using Stream bytes = assembly.GetManifestResourceStream(resource)!;
            string target = Path.Combine(folder, resource[prefix.Length..]);
            if (File.Exists(target) && new FileInfo(target).Length == bytes.Length)
                continue;
            string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = File.Open(temporary, FileMode.CreateNew))
                    bytes.CopyTo(file);
                try { File.Move(temporary, target, overwrite: true); }
                catch (IOException) when (File.Exists(target) && new FileInfo(target).Length == bytes.Length) { }
            }
            finally { File.Delete(temporary); }
        }
        return folder;
    }

    internal static string? String(nint node)
    {
        if (node == 0)
            return null;
        return Marshal.PtrToStringUTF8(plist_get_string_ptr(node, out _));
    }

    internal static IEnumerable<string> Strings(nint pointer)
    {
        if (pointer == 0)
            yield break;
        for (int index = 0; ; index += IntPtr.Size)
        {
            var item = Marshal.ReadIntPtr(pointer, index);
            if (item == 0)
                yield break;
            yield return Marshal.PtrToStringUTF8(item)!;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern nint LoadLibraryExW(string file, nint reserved, uint flags);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int idevice_get_device_list_extended(out nint devices, out int count);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int idevice_device_list_extended_free(nint devices);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int idevice_new_with_options(out nint device, [MarshalAs(UnmanagedType.LPUTF8Str)] string udid, int options);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int lockdownd_client_new(nint device, out nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string label);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int idevice_free(nint device);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int lockdownd_client_new_with_handshake(nint device, out nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string label);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int lockdownd_client_free(nint client);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int lockdownd_get_value(nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string? domain, [MarshalAs(UnmanagedType.LPUTF8Str)] string key, out nint value);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int instproxy_client_start_service(nint device, out nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string label);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int instproxy_client_free(nint client);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int instproxy_browse(nint client, nint options, out nint result);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int house_arrest_client_start_service(nint device, out nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string label);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int house_arrest_client_free(nint client);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int house_arrest_send_command(nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string command, [MarshalAs(UnmanagedType.LPUTF8Str)] string app);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int house_arrest_get_result(nint client, out nint result);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int afc_client_new_from_house_arrest_client(nint client, out nint afc);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int afc_client_start_service(nint device, out nint afc, [MarshalAs(UnmanagedType.LPUTF8Str)] string label);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int afc_client_free(nint client);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int afc_read_directory(nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref nint directory);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int afc_get_file_info(nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint details);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int afc_dictionary_free(nint dictionary);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int afc_file_open(nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode, out ulong handle);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int afc_file_close(nint client, ulong handle);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int afc_file_read(nint client, ulong handle, byte* data, uint size, out uint read);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int afc_file_write(nint client, ulong handle, byte* data, uint size, out uint written);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int afc_file_seek(nint client, ulong handle, long offset, int origin);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int afc_rename_path(nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string source, [MarshalAs(UnmanagedType.LPUTF8Str)] string destination);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int afc_remove_path(nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int afc_remove_path_and_contents(nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Plist, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern nint plist_new_dict();

    [DllImport(Plist, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern nint plist_new_array();

    [DllImport(Plist, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern nint plist_new_string([MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(Plist, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void plist_dict_set_item(nint node, [MarshalAs(UnmanagedType.LPUTF8Str)] string key, nint value);

    [DllImport(Plist, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void plist_array_append_item(nint node, nint value);

    [DllImport(Plist, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern nint plist_dict_get_item(nint node, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);

    [DllImport(Plist, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern nint plist_array_get_item(nint node, uint index);

    [DllImport(Plist, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern uint plist_array_get_size(nint node);

    [DllImport(Plist, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void plist_get_bool_val(nint node, out byte value);

    [DllImport(Plist, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern nint plist_get_string_ptr(nint node, out ulong length);

    [DllImport(Plist, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void plist_free(nint node);
    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int sbservices_client_start_service(nint device, out nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string label);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int sbservices_client_free(nint client);

    [DllImport(Device, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int sbservices_get_icon_pngdata(nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string bundleId, out nint png, out ulong size);

    [DllImport(Plist, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void plist_mem_free(nint pointer);
}
