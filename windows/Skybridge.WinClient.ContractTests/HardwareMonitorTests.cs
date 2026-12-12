using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.ViewModels;

internal static class HardwareMonitorTests
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static Task Calculations()
    {
        var rows = new System.Collections.ObjectModel.ObservableCollection<SystemMonitorMetricView>();
        void Apply(params SystemMonitorMetric[] samples) => MonitorSnapshotRows.Apply(rows, samples, row => row.Label, SystemMonitorMetricView.FromMetric);
        Apply(new SystemMonitorMetric("CPU", "7%", "source", "busy"));
        var firstRow = rows.Single();
        int replacements = 0;
        var changes = new List<string?>();
        rows.CollectionChanged += (_, _) => replacements++;
        firstRow.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Apply(new SystemMonitorMetric("CPU", "12%", "source", "busy"));
        Apply(new SystemMonitorMetric("CPU", "12%", "source", "busy"));
        Require(ReferenceEquals(firstRow, rows.Single()) && changes.SequenceEqual(["Value"]) && replacements == 0,
            "A new reading must update the existing tile exactly once without rebuilding it");
        Apply(new SystemMonitorMetric("GPU", "Unavailable", "driver"));
        Apply();
        Require(replacements == 2 && rows.Count == 0, "Changed and removed sensors must update their layout");
        var previous = new CpuTicks(20, 50, 30);
        Require(new CpuTicks(50, 90, 50).Since(previous).Value == 50, "Kernel ticks already include idle");
        Require(new CpuTicks(50, 80, 30).Since(previous).Value == 0, "A measured idle CPU must remain zero");
        Require(previous.Since(previous).State == MonitorReadState.Sampling &&
            new CpuTicks(5, 12, 8).Since(previous).Value == null, "No interval or reset must start a new baseline");
        Require(MonitorCounters.TryEngine("pid_15_luid_0x00000001_0x00ABCDEF_phys_2_eng_3_engtype_3D", out var engine)
            && engine.Gpu == new PhysicalGpu(0x100abcdef, 2) && engine.Node == 3, "GPU engine identity extraction");
        Require(!MonitorCounters.TryEngine("pid_3_luid_0x0_wrong_phys_2_eng_3", out _), "Malformed LUID accepted");
        var adapters = new Dictionary<ulong, string> { [engine.Gpu.Luid] = "first", [2] = "second" };
        var totals = new Dictionary<GpuEngine, double>();
        bool Add(string instance, uint status, double percent)
        {
            if (!MonitorCounters.TryEngine(instance, out var id) || !adapters.ContainsKey(id.Gpu.Luid)) return true;
            return MonitorCounters.Accumulate(id, status, percent, totals);
        }
        Require(Add("pid_15_luid_0x00000001_0x00ABCDEF_phys_2_eng_3_engtype_3D", 0, 30)
            && Add("pid_24_luid_0x00000001_0x00ABCDEF_phys_2_eng_3_engtype_3D", 1, 28)
            && Add("pid_24_luid_0x00000001_0x00ABCDEF_phys_2_eng_4_engtype_Copy", 0, 11)
            && Add("pid_24_luid_0x00000000_0x00000002_phys_0_eng_3_engtype_3D", 0, 40)
            && Add("pid_24_luid_0x00000000_0x00000003_phys_0_eng_3_engtype_3D", 0, 99)
            && totals.Count == 3 && MonitorCounters.Busiest(totals) == new EngineLoad(engine.Gpu, 58),
            "Processes must be summed on the same hardware engine before taking the busiest engine across GPUs");
        Require(!Add("pid_15_luid_0x00000001_0x00ABCDEF_phys_2_eng_3_engtype_3D", 0xC0000BBA, 0)
            && !Add("pid_15_luid_0x00000001_0x00ABCDEF_phys_2_eng_3_engtype_3D", 0, double.NaN),
            "Missing or invalid per-process samples must invalidate a load reading");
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


    internal static async Task ExportCompletionAsync()
    {
        var directory = Directory.CreateTempSubdirectory("monitor-export-");
        try { await CheckExport(Path.Combine(directory.FullName, "sample.csv")); }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task CheckExport(string path)
    {
        const string sample = "Metric,Value\nMonitor,Paused\n";
        int completions = 0;
        async Task Commit(bool accepted)
        {
            await MonitorExport.WriteAsync(() => File.WriteAllTextAsync(path, sample), async () =>
            {
                completions++;
                Require(await File.ReadAllTextAsync(path) == sample, "Completed before writing the sample");
                return accepted;
            });
        }
        await Commit(true);
        Require(completions == 1, "Missing or duplicate export completion");
        try { await Commit(false); throw new InvalidOperationException("Provider refusal reported as saved"); }
        catch (IOException failure) { Require(failure.Message.Contains("storage provider"), "Lost provider refusal"); }
        Require(completions == 2, "Retried a refused update");
        foreach (bool accepted in new[] { true, false })
        {
            int count = 0;
            try
            {
                await MonitorExport.WriteAsync(() => File.WriteAllTextAsync(Path.Combine(path, "invalid.csv"), sample),
                    () => { count++; return Task.FromResult(accepted); });
                throw new InvalidOperationException("A failed write reported success");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or AggregateException)
            {
                if (accepted) Require(error is IOException or UnauthorizedAccessException, "Missing write failure");
                else Require(error is AggregateException aggregate && aggregate.InnerExceptions.Count == 2 &&
                    aggregate.InnerExceptions[0] is IOException or UnauthorizedAccessException &&
                    aggregate.InnerExceptions[1] is IOException completion && completion.Message.Contains("storage provider"),
                    "The provider failure hid the original write failure");
            }
            Require(count == 1, "Failed write left a pending or duplicate update");
        }
    }

    internal static async Task ControlSnapshotAsync(bool native = false)
    {
        using var client = new SystemMonitorWorkspaceClient();
        var previous = native ? await client.BuildDashboardSnapshotAsync() : new SystemMonitorWorkspaceSnapshot(
            DateTimeOffset.UtcNow, [], [new("Advanced", "off", "")],
            [new("Monitoring", "Idle", ""), new("Advanced", "Off", "")], []);
        var indicators = new System.Collections.ObjectModel.ObservableCollection<SystemMonitorIndicatorView>();
        var details = new System.Collections.ObjectModel.ObservableCollection<SystemMonitorMetricView>();
        void Deliver(SystemMonitorWorkspaceSnapshot result)
        {
            result = MonitorSnapshotRows.ReconcileControls(client, result);
            MonitorSnapshotRows.Apply(indicators, result.Indicators, x => x.Label, SystemMonitorIndicatorView.FromIndicator);
            MonitorSnapshotRows.Apply(details, result.Details, x => x.Label, SystemMonitorMetricView.FromMetric);
        }
        Deliver(previous);
        var mode = indicators.Single(x => x.Label == "Advanced");
        var detail = details.Single(x => x.Label == "Advanced");
        var activity = indicators.Single(x => x.Label == "Monitoring");
        Require(mode.State == "Off" && activity.State == "Idle", "Unexpected initial monitor mode");
        await client.BuildAdvancedMonitoringActionAsync();
        MonitorSnapshotRows.PublishControls(client, indicators, details);
        Require(mode.State == "Read-only" && detail.Value == "read-only enabled" && activity.State == "Idle",
            "Advanced controls stayed stale while periodic sampling was paused");
        await client.BuildStartMonitoringActionAsync();
        MonitorSnapshotRows.PublishControls(client, indicators, details);
        Require(activity.State == "Active" && activity.Detail.Contains("samples=0"), "Control refresh counted a hardware sample");
        Deliver(previous);
        Require(activity.State == "Active" && mode.State == "Read-only", "A late dashboard read rolled back live settings");
        var active = native ? await client.BuildDashboardSnapshotAsync() : new SystemMonitorWorkspaceSnapshot(
            DateTimeOffset.UtcNow, [], [new("Advanced", "read-only enabled", "")],
            [new("Monitoring", "Active", ""), new("Advanced", "Read-only", "")], []);
        Deliver(active);
        Require(activity.Detail.Contains(native ? "samples=1" : "samples=0"), "A single real read changed the sample count more than once");
        await client.BuildStopMonitoringActionAsync();
        MonitorSnapshotRows.PublishControls(client, indicators, details);
        Require(activity.State == "Idle" && detail.Detail.Contains("activations=1"), "Stopping left the controls stale");
        Deliver(active);
        Require(activity.State == "Idle" && mode.State == "Read-only" && ReferenceEquals(mode, indicators.Single(x => x.Label == "Advanced")),
            "A late read undid stop or replaced the visible advanced indicator");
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

    private static async Task CheckProcessWorkingSetAsync()
    {
        using var client = new SystemMonitorWorkspaceClient();
        using var process = Process.GetCurrentProcess();
        await client.BuildDashboardSnapshotAsync();
        async Task CheckReading()
        {
            process.Refresh();
            long before = process.WorkingSet64;
            var snapshot = await client.BuildDashboardSnapshotAsync();
            process.Refresh();
            long after = process.WorkingSet64;
            var row = snapshot.Details.Single(x => x.Label == "Process working set");
            var fields = row.Value.Split(' ');
            Require(fields.Length == 2, "The monitor did not expose this process's resident size.");
            long unit = fields[1] switch { "B" => 1L, "KB" => 1L << 10, "MB" => 1L << 20,
                "GB" => 1L << 30, "TB" => 1L << 40, _ => throw new InvalidDataException("Unknown working-set unit.") };
            double displayed = double.Parse(fields[0], CultureInfo.CurrentCulture) * unit;
            // The view rounds to one decimal. Allow four MiB of process activity inside the two independent OS reads.
            double margin = unit * 0.05 + (4L << 20);
            Require(displayed > 0 && displayed >= Math.Min(before, after) - margin && displayed <= Math.Max(before, after) + margin,
                "Displayed resident memory disagrees with the independent Windows process counter.");
        }
        await CheckReading();
        var touched = new byte[32 << 20];
        for (int i = 0; i < touched.Length; i += Environment.SystemPageSize) touched[i] = 1;
        await CheckReading();
        GC.KeepAlive(touched);
    }

    internal static async Task NativeAsync(string output)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows native counters are required.");
        await CheckProcessWorkingSetAsync();
        using var sampler = new WindowsMonitorSampler();
        using var reference = new WindowsPerformanceCounters(groupCpu: true);
        var first = sampler.Read();
        reference.Collect();
        Require(first.Cpu.State == MonitorReadState.Sampling && first.Cpu.Value == null, "A CPU rate was fabricated before its baseline.");
        var samples = new List<object>();
        var differences = new List<double>();
        for (int i = 0; i < 3; i++)
        {
            await Task.Delay(1100);
            var row = sampler.Read();
            var independent = reference.GroupCpu(reference.Collect());
            if (independent.Value.HasValue && row.Cpu.Value.HasValue)
                differences.Add(Math.Abs(independent.Value.Value - row.Cpu.Value.Value));
            Require(row.Cpu.State == MonitorReadState.Measured && row.Cpu.Value is >= 0 and <= 100, "No native CPU rate");
            foreach (var reading in new[] { row.Gpu, row.GpuTemperature, row.FirmwareTemperature })
            {
                Require(reading.State != MonitorReadState.Sampling, "Sensor stayed in warm-up");
                Require(reading.State == MonitorReadState.Measured ? reading.Value.HasValue : reading.Value is null && !string.IsNullOrWhiteSpace(reading.Explanation),
                    "Unreadable hardware needs a specific reason and no number");
            }
            samples.Add(new { utc = DateTimeOffset.UtcNow, cpu = row.Cpu, performanceCounterCpu = independent, gpu = row.Gpu, gpuTemperature = row.GpuTemperature, firmwareZone = row.FirmwareTemperature });
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { source = "native-windows", logicalProcessors = Environment.ProcessorCount, topology = sampler.DescribeAdapters(), cpuDifferencePoints = differences, samples },
            new JsonSerializerOptions { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }));
        Require(differences.Count >= 2 && differences.Order().ElementAt(differences.Count / 2) <= 8,
            "System CPU busy time disagrees with an independent Windows Processor Information counter over the same intervals");
    }
}
