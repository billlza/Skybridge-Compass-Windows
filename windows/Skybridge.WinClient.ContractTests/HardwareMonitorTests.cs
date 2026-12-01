using System.Runtime.InteropServices;
using System.Text.Json;
using Skybridge.WinClient.Services;

internal static class HardwareMonitorTests
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static Task Calculations()
    {
        var previous = new CpuTicks(20, 50, 30);
        Require(new CpuTicks(50, 90, 50).Since(previous).Value == 50, "Kernel ticks already include idle");
        Require(new CpuTicks(50, 80, 30).Since(previous).Value == 0, "A measured idle CPU must remain zero");
        Require(previous.Since(previous).State == MonitorReadState.Sampling &&
            new CpuTicks(5, 12, 8).Since(previous).Value == null, "No interval or reset must start a new baseline");
        Require(MonitorCounters.TryEngine("pid_15_luid_0x00000001_0x00ABCDEF_phys_2_eng_3_engtype_3D", out var engine)
            && engine.Gpu == new PhysicalGpu(0x100abcdef, 2) && engine.Node == 3, "GPU engine identity extraction");
        Require(!MonitorCounters.TryEngine("pid_3_luid_0x0_wrong_phys_2_eng_3", out _), "Malformed LUID accepted");
        var totals = new Dictionary<GpuEngine, double> { [engine] = 30 + 15, [new(engine.Gpu, 4)] = 68,
            [new(new(2, 0), 0)] = 40 };
        Require(MonitorCounters.Busiest(totals) == new EngineLoad(engine.Gpu, 68), "Independent engines or adapters were added together");
        Require(MonitorCounters.Busiest(new()) == null, "Missing counters reported idle");
        Require(MonitorCounters.DriverTemperature(615, "GPU").Value == 61.5, "WDDM temperature units");
        Require(MonitorCounters.DriverTemperature(0, "GPU").Value == null && MonitorCounters.DriverTemperature(uint.MaxValue, "GPU").Value == null,
            "Missing sensor or sentinel became a temperature");
        Require(Marshal.SizeOf<WindowsGpuSensors.AdapterPerformance>() == 64 &&
            Marshal.OffsetOf<WindowsGpuSensors.AdapterPerformance>("Temperature").ToInt32() == 56, "WDDM adapter ABI");
        var error = MonitorReading.Missing(MonitorCounters.GpuTemp, "Windows denied sensor access", 0xC0000022);
        var zone = MonitorReading.Measured(MonitorCounters.Zone, 39, "Firmware thermal zone");
        var fallback = new MonitorHardwareSnapshot(default, default, error, zone);
        Require(fallback.Temperature == zone && fallback.GpuTemperature.Value == null && error.Detail.Contains("C0000022"),
            "Firmware temperature attributed to GPU, or native failure lost");
        return Task.CompletedTask;
    }


    internal static async Task SessionBoundaries()
    {
        var client = new DelayedMonitor();
        var publication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        var session = new MonitorPollingSession(client, _ => { Interlocked.Increment(ref count); publication.TrySetResult(); },
            () => { }, error => throw new InvalidOperationException("Unexpected polling error", error));
        var interval = TimeSpan.FromHours(1);
        await session.Configure(true, interval);
        await client.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = session.Configure(false, interval);
        Require(!stop.IsCompleted, "Stop completed while a Windows read was still in flight");
        client.Finish();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Require(count == 0 && !session.IsSampling && client.Stops == 1, "The stopped window published an old sample");
        client.Arm();
        await session.Configure(true, interval);
        await client.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        client.Finish();
        await publication.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await session.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Require(count == 1 && client.Starts == 2 && client.Stops == 2 && !session.IsSampling, "Restart did not own exactly one fresh sampling session");
    }

    // A controlled in-flight read exercises cancellation. NativeAsync and the GUI benchmark use Windows hardware APIs.
    private sealed class DelayedMonitor : ISystemMonitorWorkspaceClient
    {
        private TaskCompletionSource<SystemMonitorWorkspaceSnapshot> _pending = NewPending();
        public TaskCompletionSource Entered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Starts, Stops;
        private static TaskCompletionSource<SystemMonitorWorkspaceSnapshot> NewPending() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Arm() { Entered = new(TaskCreationOptions.RunContinuationsAsynchronously); _pending = NewPending(); }
        public void Finish() => _pending.SetResult(new(DateTimeOffset.UtcNow, [], [], [], []));
        public Task<SystemMonitorWorkspaceSnapshot> BuildReadOnlySnapshotAsync() { Entered.TrySetResult(); return _pending.Task; }
        public bool CanStartMonitoring() => Starts == Stops;
        public bool CanStopMonitoring() => Starts != Stops;
        public Task<SystemMonitorWorkspaceActionResult> BuildStartMonitoringActionAsync() { Starts++; return Task.FromResult(new SystemMonitorWorkspaceActionResult("Started","Started")); }
        public Task<SystemMonitorWorkspaceActionResult> BuildStopMonitoringActionAsync() { Stops++; return Task.FromResult(new SystemMonitorWorkspaceActionResult("Stopped","Stopped")); }
        public string BuildInitialStatus() => throw new NotSupportedException();
        public string BuildPendingStatus() => throw new NotSupportedException();
        public string BuildCompletedStatus(SystemMonitorWorkspaceSnapshot snapshot) => throw new NotSupportedException();
        public string BuildCompletedStatusMessage() => throw new NotSupportedException();
        public bool CanEnableAdvancedMonitoring() => false;
        public string BuildStartMonitoringPendingStatus() => throw new NotSupportedException();
        public string BuildStopMonitoringPendingStatus() => throw new NotSupportedException();
        public string BuildAdvancedMonitoringPendingStatus() => throw new NotSupportedException();
        public Task<SystemMonitorWorkspaceActionResult> BuildAdvancedMonitoringActionAsync() => throw new NotSupportedException();
    }

    internal static async Task NativeAsync(string output)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows native counters are required.");
        using var sampler = new WindowsMonitorSampler();
        var first = sampler.Read();
        Require(first.Cpu.State == MonitorReadState.Sampling && first.Cpu.Value == null, "A CPU rate was fabricated before its baseline.");
        var samples = new List<object>();
        for (int i = 0; i < 3; i++)
        {
            await Task.Delay(1100);
            var row = sampler.Read();
            Require(row.Cpu.State == MonitorReadState.Measured && row.Cpu.Value is >= 0 and <= 100, "No native CPU rate");
            foreach (var reading in new[] { row.Gpu, row.GpuTemperature, row.FirmwareTemperature })
            {
                Require(reading.State != MonitorReadState.Sampling, "Sensor stayed in warm-up");
                Require(reading.State == MonitorReadState.Measured ? reading.Value.HasValue : reading.Value is null && !string.IsNullOrWhiteSpace(reading.Explanation),
                    "Unreadable hardware needs a specific reason and no number");
            }
            samples.Add(new { utc = DateTimeOffset.UtcNow, cpu = row.Cpu, gpu = row.Gpu, gpuTemperature = row.GpuTemperature, firmwareZone = row.FirmwareTemperature });
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { source = "native-windows", logicalProcessors = Environment.ProcessorCount, samples },
            new JsonSerializerOptions { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }));
    }
}
