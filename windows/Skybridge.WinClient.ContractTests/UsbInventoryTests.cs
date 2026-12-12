using System.Globalization;
using Skybridge.WinClient.Services;

internal static class UsbInventoryTests
{
    internal static readonly (string Name, Func<Task> Run)[] Cases =
    [
        ("USB inventory separates devices and volume readings under 261 order and label combinations", Orders),
        ("USB volume failures preserve the physical device count and never report zero free space", NoReading)
    ];

    private static void Check(bool yes, string message)
    {
        if (!yes) throw new InvalidOperationException(message);
    }

    private static IEnumerable<string> Permutations(string input)
    {
        if (input.Length == 0) yield return "";
        foreach (char c in input)
            foreach (var suffix in Permutations(input.Replace(c.ToString(), ""))) yield return c + suffix;
    }

    private static Task Orders()
    {
        int runs = 0, totalDevices = 0, totalVolumes = 0;
        foreach (var labels in new[] { "same", "matching", "unrelated" })
        foreach (var (devices, mounts) in new[] { ("ABC","ABC"), ("ABC","AB"), ("AB","ABC"), ("A","ABC"), ("ABC","A"),
            ("","ABC"), ("ABC",""), ("",""), ("A","A"), ("A","C") })
        foreach (var deviceOrder in Permutations(devices))
        foreach (var mountOrder in Permutations(mounts))
        {
            string Name(char c) => labels == "same" ? "Disk" : "Disk " + c;
            var physical = deviceOrder.Select(c => new EnumeratedUsbDevice(c.ToString(), Name(c), UsbDeviceTypeKind.ExternalDrive,
                0x100, 0x222, "serial-" + c, "USB", ["USB"], "instance-" + c)).ToArray();
            var volumes = mountOrder.Select(c => new UsbVolumeItem(c + @":\", labels == "unrelated" ? "Volume " + c : Name(c),
                "NTFS", c * 1_000_000_000L, c * 500_000_000L)).ToArray();
            var snapshot = UsbInventory.Project(physical, volumes);
            Check(snapshot.Devices.Count == physical.Length && snapshot.Volumes.Count == volumes.Length, "Inventory changed size.");
            foreach (var row in snapshot.Devices)
            {
                Check(row.DeviceId.Length == 1 && devices.Contains(row.DeviceId, StringComparison.Ordinal) &&
                    row.Capabilities.SequenceEqual(["USB"]) && row.ConnectionInterface == "USB" && !row.IsMfiCertified &&
                    row.SerialNumber == "serial-" + row.DeviceId && row.Instance == "instance-" + row.DeviceId,
                    "Physical USB device gained another drive or lost its connection identity.");
            }
            Check(string.Concat(snapshot.Devices.Select(row => row.DeviceId)) == devices, "Device projection depends on order.");
            Check(snapshot.Volumes.SequenceEqual(volumes.OrderBy(v => v.DriveLetter, StringComparer.Ordinal)), "Volume facts moved.");
            foreach (var label in new[] { "Total Devices", "Storage Devices" })
                Check(snapshot.Stats.Single(stat => stat.Title == label).Value == devices.Length.ToString(CultureInfo.InvariantCulture),
                    "A volume was counted as a physical device.");
            runs++;
            totalDevices += snapshot.Devices.Count;
            totalVolumes += snapshot.Volumes.Count;
        }
        Check(runs == 261 && totalDevices == 636 && totalVolumes == 636, "Incomplete inventory permutation matrix.");
        return Task.CompletedTask;
    }
    private static Task NoReading()
    {
        var snapshot = UsbInventory.Project([], [UsbVolumeItem.Unavailable(@"E:\"), new(@"F:\", "", "exFAT", 1024, 0)]);
        Check(snapshot.Devices.Count == 0 && snapshot.Volumes.Count == 2, "Mounted volumes alone created USB devices.");
        Check(snapshot.Volumes[0] is { NeedsRefresh:true, HasReadings:false, Capacity:"—", Free:"—" }, "Invented free space.");
        Check(snapshot.Volumes[1] is { NeedsRefresh:false, Free:"0 B", DisplayName: @"F:\" }, "Suppressed a measured zero.");
        return Task.CompletedTask;
    }
}
