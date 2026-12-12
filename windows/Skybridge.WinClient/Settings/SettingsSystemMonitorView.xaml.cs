using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Skybridge.WinClient.ViewModels;
using Skybridge.WinClient.Services;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Provider;
using WinRT.Interop;

namespace Skybridge.WinClient.Settings;

// =====================================================================================
//  SettingsSystemMonitorView — Tab 6 (系统监控 / System Monitor) code-behind.
//
//  Most of this tab is declarative: every ToggleSwitch / ComboBox / Slider / TextBox is two-way
//  bound to a SettingsCoordinator property in XAML, so no code-behind is needed for them.
//
//  This file adds the two maintenance affordances the macOS tab has (高级 section):
//      • 导出监控数据 (Export monitor data)
//      • 清除监控历史 (Clear monitor history)
//  Both are tappable Borders (NOT <Button>s — the frozen 1/5/3 push-button surfaces
//  [SettingsHeader=1 / Toolbar=5 / Maintenance=3] live in SettingsView and are asserted by
//  verify-windows-ui-action-order.ps1:170-172; this tab must never add a push-button). Their
//  Tapped handlers do REAL work against the live SessionViewModel inherited via DataContext —
//  no fabricated data, no new ICommand, no DI-root touch.
//
//  导出监控数据 — opens a Windows.Storage.Pickers.FileSavePicker (JSON or CSV), and writes the
//  CURRENT live System-Monitor snapshot: the real SystemMonitorOverview / SystemMonitorDetails /
//  SystemMonitorIndicators rows the workspace client produced from actual Process / GC /
//  DriveInfo / NetworkInterface reads, plus the persisted alert thresholds and monitor config
//  read off the SettingsCoordinator. Every value comes from real state.
//
//  A one-shot read replaces the displayed rows. A failed or interrupted refresh
//  keeps the last readings and reports failure through the monitor error path.
//
//  (重置监控数据 already maps to the Maintenance ResetMonitorData push-button in SettingsView and
//  is intentionally left there — not duplicated on this tab.)
// =====================================================================================
public sealed partial class SettingsSystemMonitorView : UserControl
{
    private readonly SettingsStatusText _status = new();
    private bool _monitorActionPending;

    public SettingsSystemMonitorView()
    {
        InitializeComponent();
    }

    // The SessionViewModel inherited from SettingsView (RootShell DataContext).
    private SessionViewModel? ViewModel => DataContext as SessionViewModel;

    // Export the measured values together with the same window's saved thresholds.
    private async void OnExportMonitorDataTapped(object sender, TappedRoutedEventArgs e)
    {
        var vm = ViewModel;
        if (vm is null || _monitorActionPending) return;
        _monitorActionPending = true;
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName =
                    $"skybridge-monitor-{DateTimeOffset.Now:yyyyMMdd-HHmmss}",
            };
            picker.FileTypeChoices.Add("JSON", new List<string> { ".json" });
            picker.FileTypeChoices.Add("CSV", new List<string> { ".csv" });

            // WinUI 3 (unpackaged) requires the picker be associated with the owning HWND.
            var hwnd = ResolveWindowHandle();
            if (hwnd == IntPtr.Zero)
                throw new InvalidOperationException("The monitor export picker has no owner window.");

            InitializeWithWindow.Initialize(picker, hwnd);

            StorageFile? file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                return; // user cancelled
            }

            // Snapshot the REAL live collections (the values currently shown on the monitor page).
            var overview = vm.SystemMonitorOverview
                .Select(m => new MonitorMetricExport(m.Label, m.Value, m.Detail))
                .ToList();
            var details = vm.SystemMonitorDetails
                .Select(m => new MonitorMetricExport(m.Label, m.Value, m.Detail))
                .ToList();
            var indicators = vm.SystemMonitorIndicators
                .Select(i => new MonitorIndicatorExport(i.Label, i.State, i.Detail))
                .ToList();
            var thresholds = BuildThresholdSnapshot(vm.Settings);

            var isCsv = string.Equals(file.FileType, ".csv", StringComparison.OrdinalIgnoreCase);
            var contents = isCsv
                ? BuildCsv(overview, details, indicators, thresholds)
                : BuildJson(overview, details, indicators, thresholds);

            CachedFileManager.DeferUpdates(file);
            await MonitorExport.WriteAsync(
                async () => await FileIO.WriteTextAsync(file, contents),
                async () =>
                {
                    var status = await CachedFileManager.CompleteUpdatesAsync(file);
                    return status is FileUpdateStatus.Complete or FileUpdateStatus.CompleteAndRenamed;
                });
            var message = string.Format(CultureInfo.CurrentCulture, _status["SettingsMonitorExportDone"],
                overview.Count + details.Count, indicators.Count, file.Path);
            await ShowResultAsync(_status["SettingsSystemMonitorExportTitle/Text"], message);
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or
            InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException or
            ArgumentException or OperationCanceledException or AggregateException)
        {
            WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "settings", $"Monitor export failed ({error.HResult:X8}).");
            await ShowResultAsync(_status["SettingsSystemMonitorExportTitle/Text"], _status["SettingsMonitorExportFailed"]);
        }
        finally { _monitorActionPending = false; }
    }

    private async void OnClearMonitorHistoryTapped(object sender, TappedRoutedEventArgs e)
    {
        var vm = ViewModel;
        if (vm is null || _monitorActionPending) return;
        _monitorActionPending = true;
        try
        {
            bool refreshed = await vm.RefreshMonitorHistoryFromSettingsAsync();
            if (ReferenceEquals(ViewModel, vm) && vm.IsSettingsSelected)
                await ShowResultAsync(_status["SettingsSystemMonitorClearHistoryTitle/Text"],
                    _status[refreshed ? "SettingsMonitorClearDone" : "SettingsMonitorClearFailed"]);
        }
        finally { _monitorActionPending = false; }
    }

    // Obtain the owning window HWND from the XamlRoot's content-island environment (same idiom as
    // the File-Transfer folder picker). Returns IntPtr.Zero if not yet attached to a live window.
    private IntPtr ResolveWindowHandle()
    {
        var environment = XamlRoot?.ContentIslandEnvironment;
        if (environment is null)
        {
            return IntPtr.Zero;
        }

        return Microsoft.UI.Win32Interop.GetWindowFromWindowId(environment.AppWindowId);
    }

    // Deliver the result only while this settings surface owns the dialog.
    private async System.Threading.Tasks.Task ShowResultAsync(string title, string message)
    {
        MonitorActionStatus.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        var root = XamlRoot;
        if (root is null)
        {
            return;
        }

        try
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = message,
                CloseButtonText = _status["SettingsActionDismiss"],
                XamlRoot = root,
            };
            await dialog.ShowAsync();
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "settings", $"Monitor result dialog unavailable ({error.HResult:X8}).");
            MonitorActionStatus.Text = message;
            MonitorActionStatus.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        }
    }

    private static MonitorThresholdsExport BuildThresholdSnapshot(SettingsCoordinator s)
    {
        return new MonitorThresholdsExport(
            s.CpuThreshold,
            s.MemoryThreshold,
            s.DiskThreshold,
            s.TemperatureThreshold,
            s.FanSpeedThreshold,
            s.EnableTemperatureMonitoring,
            s.EnableFanSpeedMonitoring,
            s.SystemMonitorRefreshInterval,
            s.SystemMonitorRetentionDays,
            s.EnablePerformanceAlerts,
            s.EnableSoundAlerts,
            s.EnableSystemNotifications,
            s.EnableThermalThrottlingAlert,
            s.EnableRemoteMonitoring);
    }

    private static string BuildJson(
        IReadOnlyList<MonitorMetricExport> overview,
        IReadOnlyList<MonitorMetricExport> details,
        IReadOnlyList<MonitorIndicatorExport> indicators,
        MonitorThresholdsExport thresholds)
    {
        var payload = new MonitorDataExport(
            DateTimeOffset.Now,
            overview,
            details,
            indicators,
            thresholds);
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
        };
        return JsonSerializer.Serialize(payload, options);
    }

    private static string BuildCsv(
        IReadOnlyList<MonitorMetricExport> overview,
        IReadOnlyList<MonitorMetricExport> details,
        IReadOnlyList<MonitorIndicatorExport> indicators,
        MonitorThresholdsExport thresholds)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# SkyBridge System Monitor export,{DateTimeOffset.Now:O}");
        sb.AppendLine("Section,Label,Value,Detail");
        foreach (var m in overview)
        {
            sb.AppendLine($"Overview,{Csv(m.Label)},{Csv(m.Value)},{Csv(m.Detail)}");
        }

        foreach (var m in details)
        {
            sb.AppendLine($"Details,{Csv(m.Label)},{Csv(m.Value)},{Csv(m.Detail)}");
        }

        foreach (var i in indicators)
        {
            sb.AppendLine($"Indicator,{Csv(i.Label)},{Csv(i.State)},{Csv(i.Detail)}");
        }

        var inv = CultureInfo.InvariantCulture;
        sb.AppendLine($"Threshold,CpuAlert,{thresholds.CpuThreshold.ToString("0.#", inv)},%");
        sb.AppendLine($"Threshold,MemoryAlert,{thresholds.MemoryThreshold.ToString("0.#", inv)},%");
        sb.AppendLine($"Threshold,DiskAlert,{thresholds.DiskThreshold.ToString("0.#", inv)},%");
        sb.AppendLine($"Threshold,TemperatureAlert,{thresholds.TemperatureThreshold.ToString("0.#", inv)},°C (enabled={thresholds.TemperatureMonitoring})");
        sb.AppendLine($"Threshold,FanSpeedAlert,{thresholds.FanSpeedThreshold.ToString("0.#", inv)},RPM (enabled={thresholds.FanSpeedMonitoring})");
        sb.AppendLine($"Config,RefreshIntervalSeconds,{thresholds.RefreshIntervalSeconds.ToString("0.#", inv)},");
        sb.AppendLine($"Config,RetentionDays,{thresholds.RetentionDays},");
        sb.AppendLine($"Config,PerformanceAlerts,{thresholds.PerformanceAlerts},");
        sb.AppendLine($"Config,SoundAlerts,{thresholds.SoundAlerts},");
        sb.AppendLine($"Config,NotificationCenter,{thresholds.NotificationCenter},");
        sb.AppendLine($"Config,ThermalThrottlingAlert,{thresholds.ThermalThrottlingAlert},");
        sb.AppendLine($"Config,RemoteMonitoring,{thresholds.RemoteMonitoring},");
        return sb.ToString();
    }

    // Minimal RFC-4180 CSV field escaping.
    private static string Csv(string? value)
    {
        var v = value ?? string.Empty;
        if (v.Contains(',') || v.Contains('"') || v.Contains('\n') || v.Contains('\r'))
        {
            return "\"" + v.Replace("\"", "\"\"") + "\"";
        }

        return v;
    }

    // ---- Export DTOs (local to this tab; serialized as the export payload) -----------------
    private sealed record MonitorMetricExport(string Label, string Value, string Detail);

    private sealed record MonitorIndicatorExport(string Label, string State, string Detail);

    private sealed record MonitorThresholdsExport(
        double CpuThreshold,
        double MemoryThreshold,
        double DiskThreshold,
        double TemperatureThreshold,
        double FanSpeedThreshold,
        bool TemperatureMonitoring,
        bool FanSpeedMonitoring,
        double RefreshIntervalSeconds,
        int RetentionDays,
        bool PerformanceAlerts,
        bool SoundAlerts,
        bool NotificationCenter,
        bool ThermalThrottlingAlert,
        bool RemoteMonitoring);

    private sealed record MonitorDataExport(
        DateTimeOffset ExportedAt,
        IReadOnlyList<MonitorMetricExport> Overview,
        IReadOnlyList<MonitorMetricExport> Details,
        IReadOnlyList<MonitorIndicatorExport> Indicators,
        MonitorThresholdsExport Thresholds);
}
