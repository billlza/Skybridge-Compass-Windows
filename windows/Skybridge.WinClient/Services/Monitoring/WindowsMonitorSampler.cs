using System.Runtime.InteropServices;

namespace Skybridge.WinClient.Services;

internal readonly record struct CpuTicks(ulong Idle, ulong Kernel, ulong User)
{
    internal const string Source = "Windows / GetSystemTimes";
    internal MonitorReading Since(CpuTicks previous)
    {
        if (Idle < previous.Idle || Kernel < previous.Kernel || User < previous.User) return MonitorReading.Sampling(Source);
        double total = (double)(Kernel - previous.Kernel) + (User - previous.User);
        double idle = Idle - previous.Idle;
        if (total <= 0 || idle > total) return MonitorReading.Sampling(Source);
        // Kernel includes idle. Work is the difference between total and idle ticks.
        return MonitorReading.Measured(Source, (total - idle) / total * 100, "System CPU busy time");
    }
}

internal sealed class WindowsMonitorSampler : IDisposable
{
    private readonly bool _multipleGroups = GetActiveProcessorGroupCount() > 1;
    private WindowsPerformanceCounters? _counters;
    private readonly WindowsGpuSensors _adapters = new();
    private CpuTicks? _previous;

    internal object DescribeAdapters()
    {
        var counts = _counters?.GpuInstances ?? default;
        return new { adapters = _adapters.Adapters.Values.ToArray(), engineInstances = counts.All,
            recognizedInstances = counts.Named, hardwareInstances = counts.Hardware };
    }

    public MonitorHardwareSnapshot Read()
    {
        _counters ??= new WindowsPerformanceCounters(_multipleGroups);
        uint status = _counters.Collect();
        var cpu = _multipleGroups ? _counters.GroupCpu(status) : ReadCpu();
        var firmware = _counters.Firmware(status);
        var topology = _adapters.RefreshTopology();
        if (topology.HasValue) return new(cpu, topology.Value, topology.Value, firmware);
        var gpu = _counters.Gpu(status, _adapters.Adapters);
        MonitorReading temperature;
        try { temperature = _adapters.ReadTemperature(gpu.Adapter); }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or ExternalException)
        {
            temperature = MonitorReading.Missing(MonitorCounters.GpuTemp, "Windows could not read the graphics temperature sensor", unchecked((uint)ex.HResult));
        }
        return new(cpu, gpu.Reading, temperature, firmware);
    }

    private MonitorReading ReadCpu()
    {
        if (!GetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
        {
            _previous = null;
            return MonitorReading.Missing(CpuTicks.Source, "Windows could not read system CPU times", unchecked((uint)Marshal.GetLastWin32Error()));
        }
        var snapshot = new CpuTicks(idle, kernel, user);
        var result = _previous.HasValue ? snapshot.Since(_previous.Value) : MonitorReading.Sampling(CpuTicks.Source);
        _previous = snapshot;
        return result;
    }

    public void Dispose()
    {
        _counters?.Dispose();
        _counters = null;
        _adapters.Dispose();
        _previous = null;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern ushort GetActiveProcessorGroupCount();
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
}
