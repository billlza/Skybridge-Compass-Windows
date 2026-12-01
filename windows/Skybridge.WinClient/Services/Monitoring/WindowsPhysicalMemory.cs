using System.Runtime.InteropServices;

namespace Skybridge.WinClient.Services;

internal static class WindowsPhysicalMemory
{
    internal static MonitorReading Read()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status))
            return MonitorReading.Missing("Windows / GlobalMemoryStatusEx", "Windows could not read physical memory", unchecked((uint)Marshal.GetLastWin32Error()));
        if (status.TotalPhysical == 0 || status.AvailablePhysical > status.TotalPhysical)
            return MonitorReading.Missing("Windows / GlobalMemoryStatusEx", "The driver returned an invalid reading");
        ulong used = status.TotalPhysical - status.AvailablePhysical;
        return MonitorReading.Measured("Windows / GlobalMemoryStatusEx", used * 100d / status.TotalPhysical,
            $"{used / 1073741824d:0.0} / {status.TotalPhysical / 1073741824d:0.0} GiB");
    }

    [StructLayout(LayoutKind.Sequential)] private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
