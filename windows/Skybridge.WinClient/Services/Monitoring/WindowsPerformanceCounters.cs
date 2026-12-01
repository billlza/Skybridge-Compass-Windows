using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Skybridge.WinClient.Services;

/// <summary>One local PDH query. Keep the wildcard counters so new engine instances participate.</summary>
internal sealed class WindowsPerformanceCounters : IDisposable
{
    private const uint FormatDouble = 0x200;
    private const uint MoreData = 0x800007D2;
    private const int BufferLimit = 8 * 1024 * 1024;
    private readonly QueryHandle _query;
    private readonly uint _openError;
    private readonly Channel _cpu, _gpu, _zones;
    private IntPtr _buffer;
    private uint _capacity;
    private uint _samples;
    private readonly Dictionary<GpuEngine, double> _engines = new();
    internal (uint All, int Named, int Hardware) GpuInstances { get; private set; }

    public WindowsPerformanceCounters(bool groupCpu)
    {
        _openError = PdhOpenQueryW(IntPtr.Zero, UIntPtr.Zero, out _query);
        if (groupCpu) _cpu = Add(@"\Processor Information(_Total)\% Processor Time");
        _gpu = Add(@"\GPU Engine(*)\Utilization Percentage");
        _zones = Add(@"\Thermal Zone Information(*)\Temperature");
    }

    private readonly record struct Channel(IntPtr Handle, uint Error);
    private Channel Add(string path) => _openError != 0 ? new(IntPtr.Zero, _openError)
        : AddCounter(path);
    private Channel AddCounter(string path)
    {
        uint error = PdhAddEnglishCounterW(_query, path, UIntPtr.Zero, out IntPtr handle);
        return new(handle, error);
    }

    public uint Collect()
    {
        uint error = _openError == 0 ? PdhCollectQueryData(_query) : _openError;
        _samples = error == 0 ? Math.Min(2u, _samples + 1) : 0;
        return error;
    }

    public MonitorReading GroupCpu(uint collected)
    {
        string source = MonitorCounters.Cpu;
        if (_cpu.Error != 0 || collected != 0) return Failure(source, _cpu.Error != 0 ? _cpu.Error : collected);
        if (_samples < 2) return MonitorReading.Sampling(source);
        uint error = PdhGetFormattedCounterValue(_cpu.Handle, FormatDouble, IntPtr.Zero, out var value);
        if (error != 0 || value.Status > 1) return Failure(source, error != 0 ? error : value.Status);
        return value.Number is >= 0 and <= 100 ? MonitorReading.Measured(source, value.Number, "All processor groups")
            : MonitorReading.Missing(source, "The driver returned an invalid reading");
    }

    public (MonitorReading Reading, PhysicalGpu? Adapter) Gpu(uint collected, IReadOnlyDictionary<ulong, string> adapters)
    {
        string source = MonitorCounters.Gpu;
        GpuInstances = default;
        uint error = _gpu.Error != 0 ? _gpu.Error : collected;
        if (error != 0) return (Failure(source, error), null);
        if (_samples < 2) return (MonitorReading.Sampling(source), null);
        error = ReadArray(_gpu, out uint count);
        if (error != 0) return (Failure(source, error), null);
        _engines.Clear();
        int named = 0, matched = 0;
        bool incomplete = false;
        uint invalid = 0;
        for (int i = 0; i < count; i++)
        {
            var item = Item(i);
            if (!MonitorCounters.TryEngine(Marshal.PtrToStringUni(item.Name), out var engine)) continue;
            named++;
            if (!adapters.ContainsKey(engine.Gpu.Luid)) continue;
            matched++;
            if (!MonitorCounters.Accumulate(engine, item.Value.Status, item.Value.Number, _engines))
            {
                incomplete = true;
                if (item.Value.Status > 1) invalid = item.Value.Status;
            }
        }
        GpuInstances = (count, named, matched);
        // An invalid process counter makes its whole engine incomplete. Do not turn
        // a partially observed adapter into a lower device-wide utilization.
        if (incomplete)
            return (MonitorReading.Missing(source, "Windows returned incomplete GPU engine counters", invalid == 0 ? null : invalid), null);
        if (MonitorCounters.Busiest(_engines) is not { } busy)
        {
            string reason = count == 0 ? "Windows reports no GPU engine instances"
                : named == 0 ? "Windows reported unrecognized GPU engine instances"
                : matched == 0 ? "No engine counters belong to the hardware adapters in this session"
                : "Windows returned invalid counter data";
            return (MonitorReading.Missing(source, reason), null);
        }
        return (MonitorReading.Measured(source, busy.Percent, $"{adapters[busy.Gpu.Luid]} · GPU {busy.Gpu.Index}"), busy.Gpu);
    }

    public MonitorReading Firmware(uint collected)
    {
        string source = MonitorCounters.Zone;
        uint error = _zones.Error != 0 ? _zones.Error : collected;
        uint count = 0;
        if (error == 0) error = ReadArray(_zones, out count);
        if (error != 0) return Failure(source, error);
        double? hottest = null;
        uint invalid = 0;
        for (int i = 0; i < count; i++)
        {
            var item = Item(i);
            if (item.Value.Status > 1) { invalid = item.Value.Status; continue; }
            if (string.Equals(Marshal.PtrToStringUni(item.Name), "_Total", StringComparison.OrdinalIgnoreCase)) continue;
            double kelvin = item.Value.Number;
            if (kelvin is >= 200 and <= 473.15 && (!hottest.HasValue || kelvin > hottest.Value)) hottest = kelvin;
        }
        if (hottest.HasValue) return MonitorReading.Measured(source, hottest.Value - 273.15, "Hottest reported firmware thermal zone");
        return invalid != 0 ? Failure(source, invalid) : MonitorReading.Missing(source, "The firmware exposed no valid thermal-zone reading");
    }

    private uint ReadArray(Channel channel, out uint count)
    {
        count = 0;
        // PDH explicitly requires a fresh zero-size query after an undersized nonzero
        // buffer. Bound both allocation and growth when processes are joining/leaving.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint bytes = _capacity;
            uint status = PdhGetFormattedCounterArrayW(channel.Handle, FormatDouble, ref bytes, out count, _buffer);
            if (status == 0) return count <= _capacity / ItemBytes ? 0u : 0xC0000BC6;
            if (status != MoreData) return status;
            bytes = 0;
            status = PdhGetFormattedCounterArrayW(channel.Handle, FormatDouble, ref bytes, out _, IntPtr.Zero);
            if (status != MoreData || bytes == 0) return status == 0 ? 0x800007D5u : status;
            if (bytes > BufferLimit) return 0x8007000E;
            uint target = Math.Min(BufferLimit, Math.Max(bytes, _capacity + 4096));
            var next = _buffer == IntPtr.Zero ? Marshal.AllocHGlobal((int)target) : Marshal.ReAllocHGlobal(_buffer, (IntPtr)target);
            _buffer = next;
            _capacity = target;
        }
        return MoreData;
    }

    internal static MonitorReading Failure(string source, uint code) => MonitorReading.Missing(source, code switch
    {
        5 or 0x80070005 or 0xC0000BDB => "Windows denied sensor access",
        0xC0000BB8 or 0xC0000BB9 => "The Windows performance counter is not installed",
        0x800007D1 => "Windows reports no instances for this sensor",
        0x800007D5 => "Windows returned no sensor data",
        0x800007D3 => "Windows has not validated this sensor instance",
        0xC0000BC6 or 0xC0000BBA => "Windows returned invalid counter data",
        _ => "Windows could not read this performance counter"
    }, code);

    private static readonly int ItemBytes = Marshal.SizeOf<CounterItem>();
    private CounterItem Item(int i) => Marshal.PtrToStructure<CounterItem>(IntPtr.Add(_buffer, i * ItemBytes));
    public void Dispose()
    {
        _query.Dispose();
        if (_buffer != IntPtr.Zero) { Marshal.FreeHGlobal(_buffer); _buffer = IntPtr.Zero; _capacity = 0; }
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)] private struct FormattedValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double Number;
    }
    [StructLayout(LayoutKind.Sequential)] private struct CounterItem { public IntPtr Name; public FormattedValue Value; }
    private sealed class QueryHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public QueryHandle() : base(true) { }
        protected override bool ReleaseHandle() => PdhCloseQuery(handle) == 0;
    }
    [DllImport("pdh.dll", ExactSpelling = true)] private static extern uint PdhOpenQueryW(IntPtr source, UIntPtr tag, out QueryHandle query);
    [DllImport("pdh.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(QueryHandle query, string path, UIntPtr tag, out IntPtr counter);
    [DllImport("pdh.dll", ExactSpelling = true)] private static extern uint PdhCollectQueryData(QueryHandle query);
    [DllImport("pdh.dll", ExactSpelling = true)] private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out FormattedValue value);
    [DllImport("pdh.dll", ExactSpelling = true)] private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bytes, out uint count, IntPtr values);
    [DllImport("pdh.dll", ExactSpelling = true)] private static extern uint PdhCloseQuery(IntPtr query);
}
