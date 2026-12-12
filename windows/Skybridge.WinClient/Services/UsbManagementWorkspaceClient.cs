using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;

namespace Skybridge.WinClient.Services;

public interface IUsbManagementWorkspaceClient
{
    string BuildInitialStatus();

    string BuildPendingStatus();

    string BuildCompletedStatus(UsbManagementWorkspaceSnapshot snapshot);

    string BuildCompletedStatusMessage();

    Task<UsbManagementWorkspaceSnapshot> BuildReadOnlySnapshotAsync();
}

/// <summary>
/// Read-only USB workspace provider for the Mac-style USB Management screen.
///
/// Enumeration is REAL and in-framework (no extra NuGet package): it uses the
/// WinRT <see cref="DeviceInformation.FindAllAsync(string)"/> projection — already on the
/// app's <c>net10.0-windows10.0.22621.0</c> TFM with TargetPlatformMinVersion
/// <c>10.0.19041.0</c> and already exercised elsewhere
/// (WeatherClient consumes Windows.Devices.Geolocation) — against the
/// <see cref="Windows.Devices.Usb.UsbDevice.GetDeviceSelector()"/> AQS selector, which is
/// what surfaces real Vendor/Product IDs. DriveInfo describes separate removable
/// volumes. It does not supply a verified link to a particular WinRT device.
///
/// This mirrors the Mac <c>USBCConnectionManager.enumerateUSBDevicesSnapshot()</c> shape:
/// per-device VID/PID/name/serial + a coarse device-type classification + capability chips.
/// It is honest — when nothing is connected the collections come back empty (the view shows
/// the empty state) and no placeholder/fake rows are ever fabricated. Fields that genuinely
/// cannot be read from a given source stay blank rather than carrying invented values.
/// </summary>
public sealed class UsbManagementWorkspaceClient : IUsbManagementWorkspaceClient
{
    public string BuildInitialStatus() => DefaultInitialStatus;

    public string BuildPendingStatus() => DefaultPendingStatus;

    public string BuildCompletedStatus(UsbManagementWorkspaceSnapshot snapshot) =>
        BuildDefaultCompletedStatus(snapshot);

    public string BuildCompletedStatusMessage() => DefaultCompletedStatusMessage;

    public static string DefaultInitialStatus { get; } = "Ready";

    public static string DefaultPendingStatus { get; } = "Refreshing...";

    public static string DefaultCompletedStatusMessage { get; } = "USB management workspace updated";

    public static string BuildDefaultCompletedStatus(UsbManagementWorkspaceSnapshot snapshot) =>
        $"Last scan {snapshot.CapturedAt:HH:mm:ss} UTC";

    // ---- Vendor allow-lists, mirroring USBCConnectionManager's hardcoded lists ----
    private const ushort AppleVendorId = 0x05AC;

    private static readonly HashSet<ushort> AndroidVendorIds = new()
    {
        0x18D1, 0x04E8, 0x0BB4, 0x22B8, 0x19D2, 0x12D1, 0x0FCE, 0x0489, 0x1004, 0x2717, 0x2A45
    };

    private static readonly HashSet<ushort> StorageVendorIds = new()
    {
        0x0781, 0x0930, 0x058F, 0x090C, 0x13FE, 0x0951, 0x8564, 0x1058, 0x04C5, 0x0480
    };

    // USB instance-path VID/PID, e.g. "USB\VID_05AC&PID_12A8\..." or "...#vid_05ac&pid_12a8#...".
    private static readonly Regex VidPidRegex = new(
        @"VID_(?<vid>[0-9A-Fa-f]{4}).*?PID_(?<pid>[0-9A-Fa-f]{4})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public async Task<UsbManagementWorkspaceSnapshot> BuildReadOnlySnapshotAsync()
    {
        // 1) Real USB-device enumeration via the in-framework WinRT projection.
        var usbDevices = await EnumerateUsbDevicesAsync().ConfigureAwait(false);

        var volumes = await Task.Run(EnumerateRemovableVolumes).ConfigureAwait(false);
        return UsbInventory.Project(usbDevices, volumes);
    }

    private static async Task<List<EnumeratedUsbDevice>> EnumerateUsbDevicesAsync()
    {
        var results = new List<EnumeratedUsbDevice>();
        // Enumerate all USB peripherals via the GUID_DEVINTERFACE_USB_DEVICE interface-class AQS.
        // (UsbDevice.GetDeviceSelector requires a VID/PID or class, so it can't list "all"; this
        // generic interface AQS lists every USB device, and TryBuildDevice parses VID/PID from
        // each device's instance Id — USB\VID_xxxx&PID_yyyy&... .)
        const string usbDeviceInterfaceClass = "{A5DCBF10-6530-11D2-901F-00C04FB951ED}";
        var selector = $"System.Devices.InterfaceClassGuid:=\"{usbDeviceInterfaceClass}\"";
        var collection = await DeviceInformation
            .FindAllAsync(selector, UsbInformationProperties)
            .AsTask()
            .ConfigureAwait(false);

        foreach (var info in collection)
        {
            var device = TryBuildDevice(info);
            if (device is not null)
            {
                results.Add(device);
            }
        }

        return results;
    }

    private static readonly string[] UsbInformationProperties =
    {
        "System.Devices.DeviceInstanceId",
        "System.ItemNameDisplay"
    };

    private static EnumeratedUsbDevice? TryBuildDevice(DeviceInformation info)
    {
        var instanceId = ReadStringProperty(info, "System.Devices.DeviceInstanceId");
        var source = !string.IsNullOrWhiteSpace(instanceId) ? instanceId : info.Id;

        ushort vendorId = 0;
        ushort productId = 0;
        var match = VidPidRegex.Match(source ?? string.Empty);
        if (match.Success)
        {
            vendorId = ParseHex(match.Groups["vid"].Value);
            productId = ParseHex(match.Groups["pid"].Value);
        }

        var name = !string.IsNullOrWhiteSpace(info.Name)
            ? info.Name
            : ReadStringProperty(info, "System.ItemNameDisplay");
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "USB device";
        }

        var serial = ExtractSerial(instanceId);
        var kind = ClassifyDevice(vendorId, name);

        var deviceId = vendorId != 0 || productId != 0
            ? string.Create(CultureInfo.InvariantCulture, $"{vendorId:X4}:{productId:X4}{(string.IsNullOrEmpty(serial) ? string.Empty : ":" + serial)}")
            : (instanceId ?? info.Id ?? name);

        var capabilities = new List<string> { "USB" };
        if (info.IsEnabled)
        {
            capabilities.Add("Connected");
        }

        return new EnumeratedUsbDevice(
            DeviceId: deviceId,
            Name: name,
            DeviceTypeKind: kind,
            VendorId: vendorId,
            ProductId: productId,
            SerialNumber: serial,
            ConnectionInterface: "USB",
            Capabilities: capabilities,
            Instance: info.IsEnabled ? instanceId : null);
    }

    private static UsbDeviceTypeKind ClassifyDevice(ushort vendorId, string name)
    {
        var lowered = name.ToLowerInvariant();

        // AppleMfi is the historical routing and icon key only. A descriptor
        // cannot prove accessory certification or a SkyBridge signing identity.
        if (vendorId == AppleVendorId) return UsbDeviceTypeKind.AppleMfi;

        if (AndroidVendorIds.Contains(vendorId) ||
            lowered.Contains("android") || lowered.Contains("pixel") || lowered.Contains("galaxy"))
        {
            return UsbDeviceTypeKind.Android;
        }

        if (StorageVendorIds.Contains(vendorId) ||
            lowered.Contains("flash") || lowered.Contains("usb drive") || lowered.Contains("thumb"))
        {
            return UsbDeviceTypeKind.FlashDrive;
        }

        if (lowered.Contains("disk") || lowered.Contains("ssd") || lowered.Contains("hdd") ||
            lowered.Contains("drive") || lowered.Contains("storage"))
        {
            return UsbDeviceTypeKind.ExternalDrive;
        }

        if (lowered.Contains("audio") || lowered.Contains("headphone") || lowered.Contains("headset") ||
            lowered.Contains("microphone") || lowered.Contains("speaker"))
        {
            return UsbDeviceTypeKind.Audio;
        }

        return UsbDeviceTypeKind.Unknown;
    }

    private static List<UsbVolumeItem> EnumerateRemovableVolumes()
    {
        var volumes = new List<UsbVolumeItem>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType != DriveType.Removable || !drive.IsReady) continue;
            try
            {
                volumes.Add(new UsbVolumeItem(drive.Name, drive.VolumeLabel, drive.DriveFormat,
                    drive.TotalSize, drive.AvailableFreeSpace));
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // A drive can be ejected or blocked between IsReady and reading
                // its details. Keep the observed slot and disclose missing data.
                System.Diagnostics.Trace.TraceWarning("Removable volume metadata unavailable ({0}).", failure.GetType().Name);
                volumes.Add(UsbVolumeItem.Unavailable(drive.Name));
            }
        }
        return volumes;
    }

    private static string ReadStringProperty(DeviceInformation info, string key)
    {
        if (info.Properties.TryGetValue(key, out var value) && value is string text)
        {
            return text;
        }

        return string.Empty;
    }

    private static string ExtractSerial(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return string.Empty;
        }

        // Instance id is "USB\VID_xxxx&PID_yyyy\<serial-or-instance>".
        var lastSeparator = instanceId.LastIndexOf('\\');
        if (lastSeparator < 0 || lastSeparator == instanceId.Length - 1)
        {
            return string.Empty;
        }

        var tail = instanceId[(lastSeparator + 1)..];

        // A tail that contains '&' is an OS-generated instance path (not a real serial).
        if (tail.Contains('&'))
        {
            return string.Empty;
        }

        return tail;
    }

    private static ushort ParseHex(string value) =>
        ushort.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : (ushort)0;
}
