using System;
using System.Threading.Tasks;
using Skybridge.WinClient.Services;

namespace Skybridge.WinClient.ViewModels;

internal sealed class WorkspaceBusyCoordinator
{
    private readonly Func<bool> _isBusy;
    private readonly Action<bool> _setBusy;
    private readonly WorkspaceStatusPatchApplier _statusPatchApplier;
    private readonly IWorkspaceErrorStatusClient _workspaceErrorStatusClient;

    public WorkspaceBusyCoordinator(
        Func<bool> isBusy,
        Action<bool> setBusy,
        WorkspaceStatusPatchApplier statusPatchApplier,
        IWorkspaceErrorStatusClient workspaceErrorStatusClient)
    {
        _isBusy = isBusy;
        _setBusy = setBusy;
        _statusPatchApplier = statusPatchApplier;
        _workspaceErrorStatusClient = workspaceErrorStatusClient;
    }

    private bool _monitorActionPending;
    private bool _interactiveActionPending;
    public bool ScheduledDiscoveryActive { get; private set; }
    public bool InteractiveActionIsBusy => _interactiveActionPending || (_isBusy() && !ScheduledDiscoveryActive);
    public bool MonitorIsBusy => _monitorActionPending || InteractiveActionIsBusy;
    public event Action? CommandAvailabilityChanged;

    public Task RunAsync(WorkspaceErrorScope errorScope, Func<Task> action) =>
        errorScope switch
        {
            WorkspaceErrorScope.SystemMonitor => RunMonitorAsync(action),
            WorkspaceErrorScope.TopBar => RunInteractiveActionAsync(errorScope, action),
            _ => RunExclusiveAsync(errorScope, action, scheduledDiscovery: false)
        };

    public Task RunScheduledDiscoveryAsync(Func<Task> action) =>
        RunExclusiveAsync(WorkspaceErrorScope.DeviceDiscovery, action, scheduledDiscovery: true);

    public Task RunConnectionCodeAsync(Func<Task> action) =>
        RunInteractiveActionAsync(WorkspaceErrorScope.CrossNetwork, action);

    public Task RunFileSelectionAsync(Func<Task> action) =>
        RunInteractiveActionAsync(WorkspaceErrorScope.FileTransfer, action);

    public Task RunRemoteDesktopPickerAsync(Func<Task> action) =>
        RunInteractiveActionAsync(WorkspaceErrorScope.RemoteDesktop, action);

    private async Task RunInteractiveActionAsync(WorkspaceErrorScope errorScope, Func<Task> action)
    {
        if (InteractiveActionIsBusy) return;
        _interactiveActionPending = true;
        try
        {
            _setBusy(true);
            CommandAvailabilityChanged?.Invoke();
            await RunWithoutBusyGuardAsync(errorScope, action);
        }
        finally
        {
            _interactiveActionPending = false;
            _setBusy(ScheduledDiscoveryActive);
            CommandAvailabilityChanged?.Invoke();
        }
    }

    private async Task RunMonitorAsync(Func<Task> action)
    {
        if (MonitorIsBusy) return;
        _monitorActionPending = true;
        try
        {
            CommandAvailabilityChanged?.Invoke();
            await RunWithoutBusyGuardAsync(WorkspaceErrorScope.SystemMonitor, action);
        }
        finally
        {
            _monitorActionPending = false;
            CommandAvailabilityChanged?.Invoke();
        }
    }

    private async Task RunExclusiveAsync(WorkspaceErrorScope errorScope, Func<Task> action, bool scheduledDiscovery)
    {
        if (_isBusy())
        {
            return;
        }

        try
        {
            ScheduledDiscoveryActive = scheduledDiscovery;
            _setBusy(true);
            await action();
        }
        catch (Exception ex)
        {
            _statusPatchApplier.Apply(
                _workspaceErrorStatusClient.BuildErrorPatch(errorScope, ex.Message));
        }
        finally
        {
            ScheduledDiscoveryActive = false;
            _setBusy(_interactiveActionPending);
        }
    }

    public async Task RunWithoutBusyGuardAsync(
        WorkspaceErrorScope errorScope,
        Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            _statusPatchApplier.Apply(
                _workspaceErrorStatusClient.BuildErrorPatch(errorScope, ex.Message));
        }
    }

    public Task RefreshReadOnlyWorkspaceAsync<TSnapshot>(
        WorkspaceErrorScope errorScope,
        Func<string> buildPendingStatus,
        Func<Task<TSnapshot>> buildSnapshotAsync,
        Action<TSnapshot> applySnapshot,
        Func<TSnapshot, string> buildCompletedStatus,
        Func<string> buildCompletedStatusMessage,
        Action<string> setWorkspaceStatus,
        Action<string> setStatusMessage) =>
        RunAsync(errorScope, async () =>
        {
            setWorkspaceStatus(buildPendingStatus());
            var snapshot = await buildSnapshotAsync();
            applySnapshot(snapshot);
            setWorkspaceStatus(buildCompletedStatus(snapshot));
            setStatusMessage(buildCompletedStatusMessage());
        });
}
