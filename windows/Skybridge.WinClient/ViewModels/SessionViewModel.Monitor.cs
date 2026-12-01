using System.Globalization;
using Skybridge.WinClient.Services;

namespace Skybridge.WinClient.ViewModels;

public sealed partial class SessionViewModel
{
    private readonly MonitorPollingSession _monitorPoll;
    private bool _monitorVisible;
    private bool? _manualMonitor;
    private long _monitorSampleNumber;

    public string MonitorSignal => (_monitorPoll.IsSampling ? "running/" : "stopped/") +
        _monitorSampleNumber.ToString(CultureInfo.InvariantCulture);

    private TimeSpan MonitorInterval => TimeSpan.FromSeconds(Math.Clamp(Settings.SystemMonitorRefreshInterval, 0.5, 60));
    private bool WantsMonitor => !_disposed && _monitorVisible && IsSystemMonitorSelected && (_manualMonitor ?? Settings.EnableAutoRefresh);

    internal void SetMonitorVisible(bool visible)
    {
        if (_monitorVisible == visible) return;
        _monitorVisible = visible;
        UpdateMonitorPresentation();
    }

    internal void MonitorPreferencesChanged(bool autoChanged)
    {
        if (autoChanged) _manualMonitor = null;
        UpdateMonitorPresentation();
    }

    private async void UpdateMonitorPresentation()
    {
        try { await _monitorPoll.Configure(WantsMonitor, MonitorInterval); }
        catch (Exception error) { ReportMonitorFailure(error); }
    }

    private async Task<SystemMonitorWorkspaceActionResult> RequestMonitoringAsync(bool enabled)
    {
        _manualMonitor = enabled;
        var result = await _monitorPoll.Configure(WantsMonitor, MonitorInterval);
        return result ?? (enabled ? SystemMonitorWorkspaceClient.BuildDefaultStartMonitoringActionResult()
                                 : SystemMonitorWorkspaceClient.BuildDefaultStopMonitoringActionResult());
    }

    private async void PrimeDashboardMonitor()
    {
        try
        {
            var snapshot = await _systemMonitorClient.BuildDashboardSnapshotAsync();
            if (!_disposed && !_monitorPoll.IsSampling && _monitorSampleNumber == 0)
                _readOnlyWorkspaceSnapshotHandlers.ApplySystemMonitor(snapshot);
        }
        catch (Exception error) { ReportMonitorFailure(error); }
    }

    private void PublishMonitorSample(SystemMonitorWorkspaceSnapshot snapshot)
    {
        if (_disposed) return;
        _readOnlyWorkspaceSnapshotHandlers.ApplySystemMonitor(snapshot);
        SystemMonitorStatus = _systemMonitorClient.BuildCompletedStatus(snapshot);
        _monitorSampleNumber++;
        OnPropertyChanged(nameof(MonitorSignal));
    }

    private void MonitorStateChanged()
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(IsSystemMonitoring));
        OnPropertyChanged(nameof(MonitorSignal));
        _workspaceShellRefreshCoordinator.RefreshCommandStates();
        if (!_monitorPoll.IsSampling)
        {
            for (int i = 0; i < SystemMonitorIndicators.Count; i++)
                if (SystemMonitorIndicators[i].Label == "Monitoring")
                    SystemMonitorIndicators[i] = new("Monitoring", "Idle", "Periodic sampling is stopped");
        }
    }

    private void ReportMonitorFailure(Exception error)
    {
        if (!_disposed) SystemMonitorStatus = "Monitor read failed · " + error.Message;
    }

    internal Task StopMonitorAsync()
    {
        _monitorVisible = false;
        return _monitorPoll.StopAsync();
    }
}
