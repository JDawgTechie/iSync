![GitHub Release Downloads](https://img.shields.io/github/downloads/JDawgTechie/iSync/total?color=a855f7&labelColor=1e293b)

# iSync

iSync is a Windows app for browsing and transferring files on an iPhone or iPad over USB or Wi‑Fi. Copy photos and videos to your PC, manage files in apps that support Apple File Sharing, and tune multi-file downloads for each device and connection.

## Features

- **Browse photos, videos, and shared app folders.** Pick an iPhone or iPad by name and connection. Expand **Apps** to see apps that support File Sharing, sort files by name, size, or date, and use the folder path to jump back to a parent folder.
- **Transfer files and folders.** Use **Save As** for one file, **Copy to Folder** for a selection, or drag files and folders into File Explorer. Use **Add Files** or drop files onto a shared app folder to upload them.
- **See progress across the whole copy.** Follow the amount copied, transfer speed, estimated time remaining, and elapsed time when the job finishes. Cancel a transfer from the same panel.
- **Retry interrupted downloads.** iSync retries recoverable interruptions automatically. **Review Missed Files** shows items still missing with their device paths and lets you retry those items.
- **Tune downloads per device and connection.** Choose the number of parallel download workers yourself or benchmark USB and Wi‑Fi separately. iSync remembers the result for each connection.
- **Export HEIC photos as PNG.** An optional setting saves the primary image as a full-resolution lossless PNG. The HEIC decoder comes with iSync, so PNG export needs no optional Windows HEIF or HEVC extensions.

![iSync in dark mode showing demo photos and videos, an expanded list of shared apps, and files selected for copying](docs/images/isync.png)

*An example iPhone with invented photo names, file sizes, and dates.*

## Download

Choose a Windows x64 ZIP from the [Releases page](https://github.com/JDawgTechie/iSync/releases/latest). Extract it and open `iSync.exe`.

| Build | Runtime |
| --- | --- |
| Self-contained | Includes the .NET 10 Windows Desktop Runtime. |
| Requires .NET 10 | Smaller download. Requires the [.NET 10 Windows Desktop Runtime for x64](https://dotnet.microsoft.com/download/dotnet/10.0). |

Both builds use Apple’s Windows device support to connect to an iPhone or iPad. The release also includes `SHA256SUMS.txt` for verifying downloads and an archive of the bundled libraries’ source code for anyone who wants to inspect or rebuild them.

## Usage

### Connect an iPhone or iPad

1. Connect the device over USB, unlock it, and tap **Trust** if prompted. Open iSync and choose the connection from **Select Device**. Use **Refresh** if it hasn’t appeared yet.
2. To use Wi‑Fi, first pair the device over USB. In Apple Devices, enable **Show this [device] when on Wi‑Fi** and apply the change. Put the Windows PC and device on the same local network, then refresh iSync. A device available over both USB and Wi‑Fi appears twice, with a different icon for each connection. [Apple’s Wi‑Fi setup instructions](https://support.apple.com/guide/devices-windows/mchl388b22c3/windows)
3. Choose **Photos & Videos** or expand **Apps** and select an app. iSync shows Photos & Videos when it finds media and Apps when it finds File Sharing apps. Double-click a folder to open it. Click a folder name in the path above the list to jump directly to it.

### Copy files to your PC

1. Select one or more items. Use Ctrl or Shift to extend the selection, or drag a selection box from an empty part of the file list.
2. For one file, right-click and choose **Save As** to pick the destination and filename. For several files or whole folders, choose **Copy to Folder** and select the destination folder. You can also drag the selection into File Explorer. For large copies, try **Copy to Folder** first. Explorer handles the final writes for drag-and-drop and can transfer more slowly.
3. Use **Cancel** in the transfer panel to stop the active copy. If an in-app download misses files after retrying, open **Review Missed Files** and choose **Retry Missed Files** to copy those items to their original destinations.

### Add or delete shared app files

Open an app under **Apps**, then click **Add Files** or drag files from Explorer into its file list. To delete items there, select them, then press Delete or choose **Delete** from the right-click menu. Review the confirmation before continuing. Deleting a folder also deletes its contents. The delete command is available in shared app folders.

### Convert HEIC photos to PNG

Turn on **Settings → Convert HEIC photos to PNG on export**. It is off by default. The setting applies to **Save As**, **Copy to Folder**, and drag-and-drop exports. Converted files use a lowercase `.png` extension. The original stays on the device. If iSync can’t convert a photo, it saves the HEIC and identifies the file in the transfer status. PNG exports can take more space than the original HEIC.

### Benchmark download workers

A worker copies one file at a time. Several workers can copy several files in parallel, which can keep a fast USB connection busier. On a slower USB port or a weak Wi‑Fi signal, adding workers may make little difference or reduce throughput. Benchmarking measures your actual setup and finds a worker count before you start a large batch. It applies to multi-file downloads through **Copy to Folder**, including folders that contain multiple files.

1. Connect and unlock the device using the port, cable, or Wi‑Fi location you normally use. Let any active transfer finish.
2. Open **Settings → Download Workers**. In the Settings device picker, select the specific USB or Wi‑Fi connection you want to test. This picker is independent of the main file browser.
3. Click **Benchmark Device** for that connection or **Benchmark All** to test the detected connections in sequence. The benchmark needs at least two readable files in Photos & Videos or one shared app. It reads samples into a temporary folder on the PC and cleans them up. It leaves the files on the device intact.
4. iSync calibrates the sample size and compares the median of three runs per worker count. It can stop before 16 workers when throughput levels off or drops. The fastest result measured is saved for that device and connection, and the measured speeds are listed in Settings.
5. You can override the saved count from **1** to **16**. New USB connections start at **2** workers and Wi‑Fi at **1**. A single file uses one worker. Re-run the benchmark if you change USB ports or cables, change your Wi‑Fi setup, or regularly transfer from a location with very different signal strength.

The benchmark uses temporary storage on the PC, so a slower destination drive can affect real transfer speeds. The device, connection, available files, and destination all affect how much time you save.

## Requirements

### Requirements to run the application

- A Windows x64 PC running a [version of Windows supported by .NET 10](https://learn.microsoft.com/en-us/dotnet/core/install/windows#supported-versions). Install the [.NET 10 Windows Desktop Runtime for x64](https://dotnet.microsoft.com/download/dotnet/10.0) if using the smaller build.
- Apple’s Windows device support, installed with [Apple Devices or iTunes](https://support.apple.com/en-us/118290).
- An iPhone or iPad that trusts the PC, a USB data cable for initial pairing, and free space at the download destination. Wi‑Fi transfers also require Wi‑Fi syncing enabled and both devices on the same local network.

### Requirements to build the application

- Windows with [Visual Studio](https://visualstudio.microsoft.com/) and the **.NET desktop development** workload.
- The [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

## Build from source

Open `iSync.slnx` in Visual Studio and build in **Release**, or run `dotnet build iSync.slnx -c Release`. The single executable is written to `iSync/bin/Release/iSync.exe`.

The native DLLs needed to build are included. At runtime, iSync extracts its embedded libraries under `%LOCALAPPDATA%\iSync`. To explore the interface without connecting an Apple device, start `iSync.exe --demo` and select a sample device.

## Licenses

iSync is licensed under the [MIT License](LICENSE). Open **Settings → Third-Party Licenses** for the application license and bundled component notices. [Bundled license texts](iSync/Tools/Licenses)

The self-contained build includes Microsoft’s .NET 10 Windows Desktop Runtime and its license notices. By using or redistributing the bundled Microsoft components, you agree to the applicable terms. [Microsoft’s Windows runtime licensing information](https://github.com/dotnet/core/blob/main/license-information-windows.md)

The device libraries come from [libimobiledevice](https://libimobiledevice.org/) and the Windows builds documented in their notices. HEIC decoding uses [libheif 1.23.7](https://github.com/strukturag/libheif/tree/v1.23.7) and [libde265 1.1.3](https://github.com/strukturag/libde265/tree/v1.1.3). The initial release includes the corresponding [third-party source archive](https://github.com/JDawgTechie/iSync/releases/download/v1.0/iSync-v1.0-third-party-source.zip) and build information.

To use compatible replacement DLLs, set `ISYNC_DEVICE_LIBRARY_FOLDER` or `ISYNC_HEIF_LIBRARY_FOLDER` to the full path of a folder containing the complete replacement DLL set, then start iSync. The device set contains libimobiledevice, libimobiledevice-glue, libplist, libusbmuxd, libcrypto, and libssl. The HEIC set contains libheif and libde265.
