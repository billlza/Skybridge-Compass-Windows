using Skybridge.WinClient.Services;

namespace Skybridge.WinClient.ViewModels;

internal sealed class ReadOnlyWorkspaceSnapshotHandlers
{
    private readonly WorkspaceSnapshotApplier _snapshotApplier;
    private readonly WorkspaceObservableCollections _collections;
    private readonly ISystemMonitorWorkspaceClient _monitor;

    public ReadOnlyWorkspaceSnapshotHandlers(
        WorkspaceSnapshotApplier snapshotApplier,
        WorkspaceObservableCollections collections,
        ISystemMonitorWorkspaceClient monitor)
    {
        _snapshotApplier = snapshotApplier;
        _collections = collections;
        _monitor = monitor;
    }

    public void ApplyCoreDiagnostics(CoreDiagnosticsSnapshot snapshot) =>
        _snapshotApplier.ApplyCoreDiagnostics(snapshot, _collections.CoreDiagnosticFacts);

    public void ApplyFileTransfer(FileTransferWorkspaceSnapshot snapshot) =>
        _snapshotApplier.ApplyFileTransfer(
            snapshot,
            _collections.FileTransferQueue,
            _collections.FileTransferHistory,
            _collections.FileTransferSecurityFacts);

    public void ApplyUsbManagement(UsbManagementWorkspaceSnapshot snapshot) =>
        _snapshotApplier.ApplyUsbManagement(
            snapshot,
            _collections.UsbDeviceStats,
            _collections.UsbDevices,
            _collections.UsbVolumes);

    public void ApplyRemoteDesktop(RemoteDesktopWorkspaceSnapshot snapshot) =>
        _snapshotApplier.ApplyRemoteDesktop(
            snapshot,
            _collections.RemoteDesktopSessions,
            _collections.RemoteDesktopControlFacts);

    public void ApplySystemMonitor(SystemMonitorWorkspaceSnapshot snapshot) =>
        _snapshotApplier.ApplySystemMonitor(
            MonitorSnapshotRows.ReconcileControls(_monitor, snapshot),
            _collections.SystemMonitorOverview,
            _collections.SystemMonitorDetails,
            _collections.SystemMonitorIndicators,
            _collections.SystemMonitorInsights);

    public void ApplyMonitorControls() =>
        MonitorSnapshotRows.PublishControls(_monitor, _collections.SystemMonitorIndicators, _collections.SystemMonitorDetails);

    public void ApplySettings(SettingsWorkspaceSnapshot snapshot) =>
        _snapshotApplier.ApplySettings(
            snapshot,
            _collections.SettingsTabs,
            _collections.SettingsActions,
            _collections.SettingsDetails);
}
