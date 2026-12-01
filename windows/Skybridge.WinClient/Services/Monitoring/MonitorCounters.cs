using System.Globalization;

namespace Skybridge.WinClient.Services;

internal enum MonitorReadState { Measured, Sampling, Unavailable, Paused }

internal readonly record struct MonitorReading(
    string Source, MonitorReadState State, double? Value, string Explanation, uint? NativeError = null)
{
    public static MonitorReading Measured(string source, double value, string explanation) =>
        double.IsFinite(value) ? new(source, MonitorReadState.Measured, value, explanation)
        : Missing(source, "The driver returned an invalid reading");
    public static MonitorReading Missing(string source, string explanation, uint? error = null) =>
        new(source, MonitorReadState.Unavailable, null, explanation, error);
    public static MonitorReading Sampling(string source) =>
        new(source, MonitorReadState.Sampling, null, "Waiting for two counter samples");

    public string Display(string unit) => State switch
    {
        MonitorReadState.Measured => Value!.Value.ToString("0.0", CultureInfo.CurrentCulture) + unit,
        MonitorReadState.Sampling => "Sampling...",
        MonitorReadState.Paused => "Paused",
        _ => "Unavailable"
    };
    public string Detail => $"{Source} · {Explanation}" + (NativeError is uint code ? $" (0x{code:X8})" : "");
}

internal readonly record struct PhysicalGpu(ulong Luid, uint Index);
internal readonly record struct GpuEngine(PhysicalGpu Gpu, uint Node);
internal readonly record struct EngineLoad(PhysicalGpu Gpu, double Percent);
internal readonly record struct MonitorHardwareSnapshot(
    MonitorReading Cpu, MonitorReading Gpu, MonitorReading GpuTemperature, MonitorReading FirmwareTemperature)
{
    private static MonitorReading Idle(string source) => new(source, MonitorReadState.Paused, null, "Live hardware monitoring is paused");
    internal static MonitorHardwareSnapshot Paused => new(Idle(CpuTicks.Source), Idle(MonitorCounters.Gpu),
        Idle(MonitorCounters.GpuTemp), Idle(MonitorCounters.Zone));

    // A firmware zone is a distinct sensor. Keep the failed GPU temperature in the details.
    public MonitorReading Temperature => GpuTemperature.State == MonitorReadState.Measured
        || FirmwareTemperature.State != MonitorReadState.Measured ? GpuTemperature : FirmwareTemperature;
}

internal static class MonitorCounters
{
    public const string Cpu = "PDH / Processor Information(_Total)";
    public const string Gpu = "WDDM / GPU Engine";
    public const string GpuTemp = "WDDM / AdapterPerfData";
    public const string Zone = "ACPI / Thermal Zone Information";

    public static bool TryEngine(ReadOnlySpan<char> name, out GpuEngine engine)
    {
        engine = default;
        // The process and engine type are labels. The LUID, physical GPU and scheduler
        // node identify the engine shared by all contributing processes.
        int at = name.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return false;
        var rest = name[(at + 6)..];
        if (!Part(ref rest, out var high) || !Part(ref rest, out var low)
            || !Part(ref rest, out var phys) || !phys.Equals("phys", StringComparison.OrdinalIgnoreCase)
            || !Part(ref rest, out var adapter) || !Part(ref rest, out var eng) || !eng.Equals("eng", StringComparison.OrdinalIgnoreCase)
            || !Part(ref rest, out var node) || !Hex(high, out uint hi) || !Hex(low, out uint lo)
            || !uint.TryParse(adapter, NumberStyles.None, CultureInfo.InvariantCulture, out uint index)
            || !uint.TryParse(node, NumberStyles.None, CultureInfo.InvariantCulture, out uint ordinal)) return false;
        engine = new(new(((ulong)hi << 32) | lo, index), ordinal);
        return true;
    }

    private static bool Hex(ReadOnlySpan<char> value, out uint number)
    {
        number = 0;
        return value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && value.Length <= 10
            && uint.TryParse(value[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out number);
    }

    private static bool Part(ref ReadOnlySpan<char> value, out ReadOnlySpan<char> part)
    {
        int next = value.IndexOf('_');
        part = next < 0 ? value : value[..next];
        value = next < 0 ? default : value[(next + 1)..];
        return !part.IsEmpty;
    }

    internal static bool Accumulate(GpuEngine engine, uint status, double percent, Dictionary<GpuEngine, double> totals)
    {
        if (status > 1 || !double.IsFinite(percent) || percent is < 0 or > 100) return false;
        totals.TryGetValue(engine, out double sum);
        totals[engine] = sum + percent;
        return true;
    }

    public static EngineLoad? Busiest(Dictionary<GpuEngine, double> totals)
    {
        EngineLoad? result = null;
        foreach (var (engine, percent) in totals)
        {
            // Independent process counters may overlap slightly at the sampling boundary.
            if (!double.IsFinite(percent) || percent < 0 || percent > 101) return null;
            double value = Math.Min(100, percent);
            if (!result.HasValue || value > result.Value.Percent ||
                (value == result.Value.Percent && (engine.Gpu.Luid < result.Value.Gpu.Luid ||
                 engine.Gpu.Luid == result.Value.Gpu.Luid && engine.Gpu.Index < result.Value.Gpu.Index)))
                result = new(engine.Gpu, value);
        }
        return result;
    }

    public static MonitorReading DriverTemperature(uint tenths, string adapter)
    {
        if (tenths == 0) return MonitorReading.Missing(GpuTemp, "The graphics driver returned no temperature reading");
        if (tenths > 2000) return MonitorReading.Missing(GpuTemp, "The driver returned an invalid reading");
        return MonitorReading.Measured(GpuTemp, tenths / 10.0, adapter);
    }
}
