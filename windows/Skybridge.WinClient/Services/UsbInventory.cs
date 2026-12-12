using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Skybridge.WinClient.Services;

/// <summary>Physical devices and mounted volumes are independent inventories.
/// Neither their order, count nor label conveys a link or any device authority.</summary>
internal static class UsbInventory
{
    internal static UsbManagementWorkspaceSnapshot Project(IReadOnlyList<EnumeratedUsbDevice> devices,
        IReadOnlyList<UsbVolumeItem> volumes)
    {
        var androidCount = devices.Count(d => d.DeviceTypeKind == UsbDeviceTypeKind.Android);
        var storageCount = devices.Count(d =>
            d.DeviceTypeKind is UsbDeviceTypeKind.ExternalDrive or UsbDeviceTypeKind.FlashDrive);

        var stats = new List<UsbDeviceStat>
        {
            new("MFi Certified", "—", "Windows USB inventory does not report MFi certification."),
            new("Android Devices", androidCount.ToString(CultureInfo.InvariantCulture), "ADB/MTP-class handsets"),
            new("Storage Devices", storageCount.ToString(CultureInfo.InvariantCulture), "External drives + flash media"),
            new("Total Devices", devices.Count.ToString(CultureInfo.InvariantCulture), "Connected USB devices")
        };

        return new UsbManagementWorkspaceSnapshot(
            DateTimeOffset.UtcNow,
            stats,
            devices.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(d => d.DeviceId, StringComparer.Ordinal).Select(d => d.ToItem()).ToArray(),
            volumes.OrderBy(v => v.DriveLetter, StringComparer.OrdinalIgnoreCase).ToArray());
    }
}

public sealed record UsbVolumeItem(string DriveLetter, string? Label, string? FileSystem, long? TotalBytes, long? AvailableBytes)
{
    public static UsbVolumeItem Unavailable(string driveLetter) => new(driveLetter, null, null, null, null);
    public bool HasReadings => TotalBytes.HasValue && AvailableBytes.HasValue;
    public bool NeedsRefresh => !HasReadings;
    public string DisplayName => string.IsNullOrWhiteSpace(Label) ? DriveLetter : $"{DriveLetter}  {Label}";
    public string Capacity => TotalBytes is { } bytes ? FormatBytes(bytes) : "—";
    public string Free => AvailableBytes is { } bytes ? FormatBytes(bytes) : "—";

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        var units = new[] { "KB", "MB", "GB", "TB" };
        var value = bytes / 1024d;
        var unitIndex = 0;
        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return $"{value:0.0} {units[unitIndex]}";
    }
}

internal sealed record EnumeratedUsbDevice(
    string DeviceId,
    string Name,
    UsbDeviceTypeKind DeviceTypeKind,
    ushort VendorId,
    ushort ProductId,
    string SerialNumber,
    string ConnectionInterface,
    IReadOnlyList<string> Capabilities, string? Instance = null)
{
    public UsbDeviceItem ToItem() => new(
        Name,
        DeviceId,
        DeviceTypeKind.ToDisplayString(),
        VendorId != 0 || ProductId != 0
            ? string.Create(CultureInfo.InvariantCulture, $"0x{VendorId:X4}")
            : string.Empty,
        VendorId != 0 || ProductId != 0
            ? string.Create(CultureInfo.InvariantCulture, $"0x{ProductId:X4}")
            : string.Empty,
        SerialNumber ?? string.Empty,
        ConnectionInterface,
        // A15 — pass the capability strings through as a list (no string.Join); the
        // view projects them to chips. A copied list keeps the record value-immutable.
        Capabilities.Count == 0
            ? System.Array.Empty<string>()
            : Capabilities.ToList(),
        DeviceTypeKind.ToKey(),
        IsMfiCertified: false,
        Instance: Instance);
}

/// <summary>Coarse device classification mirroring the Mac <c>USBCDeviceType</c>.</summary>
public enum UsbDeviceTypeKind
{
    AppleMfi,
    Android,
    ExternalDrive,
    FlashDrive,
    Audio,
    Unknown
}

internal static class UsbDeviceTypeKindExtensions
{
    public static string ToDisplayString(this UsbDeviceTypeKind kind) => kind switch
    {
        UsbDeviceTypeKind.AppleMfi => "Apple USB device",
        UsbDeviceTypeKind.Android => "Android device",
        UsbDeviceTypeKind.ExternalDrive => "External drive",
        UsbDeviceTypeKind.FlashDrive => "USB flash drive",
        UsbDeviceTypeKind.Audio => "Audio device",
        _ => "USB device"
    };

    // Stable key consumed by the icon/brush converters (not user-facing).
    public static string ToKey(this UsbDeviceTypeKind kind) => kind switch
    {
        UsbDeviceTypeKind.AppleMfi => "appleMfi",
        UsbDeviceTypeKind.Android => "android",
        UsbDeviceTypeKind.ExternalDrive => "externalDrive",
        UsbDeviceTypeKind.FlashDrive => "flashDrive",
        UsbDeviceTypeKind.Audio => "audio",
        _ => "unknown"
    };
}

public sealed record UsbManagementWorkspaceSnapshot(
    DateTimeOffset CapturedAt,
    IReadOnlyList<UsbDeviceStat> Stats,
    IReadOnlyList<UsbDeviceItem> Devices,
    IReadOnlyList<UsbVolumeItem> Volumes);

public sealed record UsbDeviceStat(
    string Title,
    string Value,
    string Detail);

public sealed record UsbDeviceItem(
    string Name,
    string DeviceId,
    string DeviceType,
    string VendorId,
    string ProductId,
    string SerialNumber,
    string ConnectionInterface,
    // A15 — the REAL per-device capability strings (e.g. "USB", "Connected", a drive
    // format, "<n> GB total/free"), kept as a list so the Mac LazyVGrid chip parity can
    // render each as its own chip instead of one joined "a; b; c" line. The values come
    // straight from the enumeration pass and stay non-localized (device formats / "USB" /
    // "Connected"). An empty list renders no chip row (honest — no fabricated capability).
    IReadOnlyList<string> Capabilities,
    string DeviceTypeKey,
    bool IsMfiCertified, string? Instance = null);
