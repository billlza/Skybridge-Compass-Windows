using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.DXGI;

namespace Skybridge.WinClient.Services;

internal sealed class WindowsGpuSensors : IDisposable
{
    private const int DxgiNotFound = unchecked((int)0x887A0002);
    private const uint PhysicalAdapterCount = 30;
    private const uint AdapterPerfData = 62;
    private IDXGIFactory1? _factory;
    private readonly Dictionary<ulong, string> _names = new();
    internal IReadOnlyDictionary<ulong, string> Adapters => _names;

    public MonitorReading? RefreshTopology()
    {
        try
        {
            if (_factory is not null && _factory.IsCurrent) return _names.Count == 0 ? NoHardware() : null;
            Dispose();
            _factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint i = 0; ; i++)
            {
                var result = _factory.EnumAdapters1(i, out var adapter);
                if (result.Code == DxgiNotFound) break;
                result.CheckError();
                using (adapter)
                {
                    var desc = adapter.Description1;
                    if ((desc.Flags & AdapterFlags.Software) == 0)
                        _names[unchecked((ulong)(long)desc.Luid)] = desc.Description;
                }
            }
            return _names.Count == 0 ? NoHardware() : null;
        }
        catch (Exception ex) when (ex is SharpGenException or COMException or DllNotFoundException or EntryPointNotFoundException)
        {
            Dispose();
            return MonitorReading.Missing("DXGI", "Windows could not enumerate graphics adapters", unchecked((uint)ex.HResult));
        }
    }

    private static MonitorReading NoHardware() => MonitorReading.Missing("DXGI", "No hardware GPU is exposed to this Windows session");

    public MonitorReading ReadTemperature(PhysicalGpu? selected)
    {
        if (_names.Count == 0) return NoHardware();
        MonitorReading? best = null, firstFailure = null;
        foreach (var (luid, name) in _names)
        {
            if (selected.HasValue && selected.Value.Luid != luid) continue;
            var open = new AdapterOpen { Luid = luid };
            uint code = D3DKMTOpenAdapterFromLuid(ref open);
            if (code != 0) { firstFailure ??= DriverError(code, "D3DKMTOpenAdapterFromLuid"); continue; }
            try
            {
                uint first = selected?.Index ?? 0, count = 0;
                if (selected.HasValue)
                {
                    if (first >= 64) { firstFailure ??= MonitorReading.Missing(MonitorCounters.GpuTemp, "The graphics driver returned an invalid adapter count"); continue; }
                    count = first + 1; // PDH identified the physical index for the busiest hardware engine.
                }
                else
                {
                    code = ReadInfo(open.Handle, PhysicalAdapterCount, ref count);
                    if (code != 0) { firstFailure ??= DriverError(code, "PhysicalAdapterCount"); continue; }
                }
                if (count is 0 or > 64)
                {
                    firstFailure ??= MonitorReading.Missing(MonitorCounters.GpuTemp, "The graphics driver returned an invalid adapter count");
                    continue;
                }
                for (uint index = first; index < count; index++)
                {
                    var data = new AdapterPerformance { PhysicalIndex = index };
                    code = ReadInfo(open.Handle, AdapterPerfData, ref data);
                    var value = code == 0 ? MonitorCounters.DriverTemperature(data.Temperature, $"{name} · GPU {index}") : DriverError(code, "AdapterPerfData");
                    if (value.State != MonitorReadState.Measured) firstFailure ??= value;
                    else if (best is null || value.Value > best.Value.Value) best = value;
                }
            }
            finally
            {
                // KMT handles belong to this call, including when an adapter disappears.
                var close = new AdapterClose { Handle = open.Handle };
                uint closed = D3DKMTCloseAdapter(ref close);
                if (closed != 0) throw new ExternalException("D3DKMTCloseAdapter failed", unchecked((int)closed));
            }
        }
        return best ?? firstFailure ?? MonitorReading.Missing(MonitorCounters.GpuTemp, "The selected GPU is no longer present");
    }

    private static MonitorReading DriverError(uint status, string stage)
    {
        string reason = status == 0xC0000022 ? "Windows denied sensor access" : stage switch
        {
            "D3DKMTOpenAdapterFromLuid" => "Windows could not open the selected display adapter",
            "PhysicalAdapterCount" => "The graphics driver could not enumerate physical adapters",
            _ when status is 0xC0000002 or 0xC000000D or 0xC00000BB => "The graphics driver does not expose a temperature sensor",
            _ => "The graphics driver rejected the temperature query"
        };
        return MonitorReading.Missing("WDDM / " + stage, reason, status);
    }

    private static uint ReadInfo<T>(uint handle, uint type, ref T data) where T : unmanaged
    {
        int bytes = Marshal.SizeOf<T>();
        IntPtr buffer = Marshal.AllocHGlobal(bytes);
        try
        {
            Marshal.StructureToPtr(data, buffer, false);
            var query = new AdapterQuery { Handle = handle, Type = type, Buffer = buffer, Size = (uint)bytes };
            uint status = D3DKMTQueryAdapterInfo(ref query);
            if (status == 0) data = Marshal.PtrToStructure<T>(buffer);
            return status;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose()
    {
        _factory?.Dispose();
        _factory = null;
        _names.Clear();
    }

    // Windows SDK d3dkmthk.h. Temperature is ULONG in tenths of degrees Celsius.
    [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct AdapterOpen { public ulong Luid; public uint Handle; }
    [StructLayout(LayoutKind.Sequential)] private struct AdapterClose { public uint Handle; }
    [StructLayout(LayoutKind.Sequential)] private struct AdapterQuery { public uint Handle, Type; public IntPtr Buffer; public uint Size; }
    [StructLayout(LayoutKind.Sequential)] internal struct AdapterPerformance
    {
        public uint PhysicalIndex;
        public ulong MemoryFrequency, MaxMemoryFrequency, MaxMemoryFrequencyOC, MemoryBandwidth, PcieBandwidth;
        public uint FanRpm, Power, Temperature;
        public byte PowerStateOverride;
    }
    [DllImport("gdi32.dll", ExactSpelling = true)] private static extern uint D3DKMTOpenAdapterFromLuid(ref AdapterOpen open);
    [DllImport("gdi32.dll", ExactSpelling = true)] private static extern uint D3DKMTQueryAdapterInfo(ref AdapterQuery query);
    [DllImport("gdi32.dll", ExactSpelling = true)] private static extern uint D3DKMTCloseAdapter(ref AdapterClose close);
}
