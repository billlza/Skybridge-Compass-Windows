using Microsoft.UI.Xaml;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.Audio;
using Skybridge.WinClient.Services.Messaging;
using Skybridge.WinClient.ViewModels;
using Windows.System.Power;

namespace Skybridge.WinClient;

public sealed partial class MainWindow
{
    private readonly DispatcherTimer _followTimer = new();
    private FollowSchedule _followSchedule = new(TimeProvider.System);
    private DirectClipboard? _directClipboard;
    private Task _followWork = Task.CompletedTask;
    private CancellationTokenSource? _followScope;
    private AccountAudioAuthorization? _followOwner;
    private DiscoveryBrowserSnapshot? _followDiscovery;
    private bool _followPending;
    private bool _followStarted;

    private void ConfigureFollow()
    {
        _directClipboard = new DirectClipboard(_remoteControlWorkspace.RemoteClipboard
            ?? throw new InvalidOperationException("No native clipboard port."), RemoteControl.WindowsRemoteClipboard.IsApplicationSource);
        _followStarted = true;
        ViewModel.DiscoveryPublished += FollowDiscovery;
        ViewModel.AccountSession.IdentityChanged += FollowIdentityChanged;
        _operatorSettings.SettingsChanged += FollowSettingsChanged;
        _followTimer.Tick += FollowTick;
        RefreshFollow();
    }

    private void FollowIdentityChanged(object? sender, AccountIdentity identity) => RefreshFollow();

    private void FollowSettingsChanged(object? sender, SettingsChangedEventArgs args)
    {
        if (args.PropertyName is "" or nameof(SettingsService.AutoConnectPairedDevices) or nameof(SettingsService.EnableClipboardSync))
            RefreshFollow();
    }

    private void FollowDiscovery(DiscoveryBrowserSnapshot? snapshot)
    {
        _followDiscovery = snapshot;
        if (!_followTimer.IsEnabled || snapshot is null) RefreshFollow();
    }

    private void FollowTick(object? sender, object args) => RefreshFollow();

    // Consume only published native discovery results. A display name, an
    // account-roster row or a saved endpoint can never start a connection.
    private void RefreshFollow()
    {
        if (!_followStarted || _hostShutdownInProgress) return;
        if (!DispatcherQueue.HasThreadAccess)
        {
            if (!DispatcherQueue.TryEnqueue(RefreshFollow))
                WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "follow", "Window dispatcher unavailable.");
            return;
        }
        var owner = _operatorSettings.RuntimeTruth.Trusted && _operatorSettings.AutoConnectPairedDevices
            ? ReadFileAccountOwner() : null;
        if (owner?.IsCurrent != true) owner = null;
        if (!ReferenceEquals(_followOwner, owner))
        {
            _followTimer.Stop();
            _directClipboard?.Replace([]);
            _followScope?.Cancel();
            _followScope?.Dispose();
            _followScope = owner is null ? null : CancellationTokenSource.CreateLinkedTokenSource(_shellLifetime.Token);
            if (_followOwner is not null) _followDiscovery = null;
            _followOwner = owner;
            _followSchedule = new(TimeProvider.System);
        }
        if (owner is not null && !_followTimer.IsEnabled)
        {
            _followTimer.Interval = FollowSchedule.Interval(PowerManager.PowerSupplyStatus == PowerSupplyStatus.Adequate,
                PowerManager.EnergySaverStatus == EnergySaverStatus.On, Random.Shared.NextDouble());
            _followTimer.Start();
        }
        _followPending = true;
        if (_followWork.IsCompleted) _followWork = ReconcileFollowAsync();
    }

    private async Task ReconcileFollowAsync()
    {
        // Publish the task before any callback can request another reconciliation.
        await Task.Yield();
        while (_followPending && _followStarted && !_hostShutdownInProgress)
        {
            _followPending = false;
            var owner = _followOwner;
            var schedule = _followSchedule;
            var token = _followScope?.Token ?? new CancellationToken(true);
            try
            {
                await _remoteControlWorkspace.RetireBackgroundAsync(a =>
                    !ReferenceEquals(a.Mailbox.Owner, owner) || !a.Current);
                if (owner is null || token.IsCancellationRequested || _disconnectingFileTransfer ||
                    ReadCurrentDeviceAccount() is not { } account) continue;
                var approvals = await Task.Run(() => _remoteControlWorkspace.ReadFollowApprovalsAsync(owner, token), token);
                token.ThrowIfCancellationRequested();
                await _remoteControlWorkspace.RetireBackgroundAsync(a => !a.Current || !approvals.Any(valid =>
                    ReferenceEquals(valid.Mailbox.Owner, a.Mailbox.Owner) && a.Peer.Digest == valid.Peer.Digest &&
                    a.Mode == valid.Mode && a.Version == valid.Version));
                var routes = new List<DirectClipboard.Route>();
                foreach (var approval in approvals)
                {
                    token.ThrowIfCancellationRequested();
                    if (!approval.Current) continue;
                    var session = _remoteControlWorkspace.ConnectedForFollow(approval);
                    if (session is null && schedule.Select(approval, _followDiscovery) is { } candidate &&
                        schedule.Begin(approval.Peer))
                    {
                        try
                        {
                            session = await _remoteControlWorkspace.ConnectControlAsync(
                                candidate, account, null, token, automatic: approval);
                        }
                        catch (Exception error) when (!token.IsCancellationRequested &&
                            (DeviceMailbox.IsStoreFailure(error) || error is TimeoutException or System.Net.Sockets.SocketException
                                or OperationCanceledException or NotSupportedException or AggregateException))
                        {
                            WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "follow",
                                $"Automatic connection deferred ({error.GetType().Name}).");
                        }
                        finally { schedule.End(approval.Peer, session?.IsReady == true); }
                    }
                    if (session is { IsReady: true, IsUsb: false } && approval.Mode == FollowMode.ConnectWithClipboard)
                        routes.Add(new(session, approval));
                }
                token.ThrowIfCancellationRequested();
                _directClipboard?.Replace(routes);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _directClipboard?.Replace([]);
            }
            catch (Exception error)
            {
                _directClipboard?.Replace([]);
                WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "follow", $"Could not verify automatic device connections ({error.GetType().Name}).");
                if (_followStarted && !_hostShutdownInProgress)
                {
                    MessageError.Text = RemoteControlText("DeviceTextFailure");
                    MessageError.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                if (_followStarted && _followTimer.IsEnabled)
                    _followTimer.Interval = FollowSchedule.Interval(PowerManager.PowerSupplyStatus == PowerSupplyStatus.Adequate,
                        PowerManager.EnergySaverStatus == EnergySaverStatus.On, Random.Shared.NextDouble());
            }
        }
    }

    private async Task StopFollowAsync()
    {
        if (!_followStarted) return;
        _followStarted = false;
        ViewModel.DiscoveryPublished -= FollowDiscovery;
        ViewModel.AccountSession.IdentityChanged -= FollowIdentityChanged;
        _operatorSettings.SettingsChanged -= FollowSettingsChanged;
        _followTimer.Tick -= FollowTick;
        _followTimer.Stop();
        _directClipboard?.Replace([]);
        _followScope?.Cancel();
        await _followWork;
        if (_directClipboard is not null) await _directClipboard.DisposeAsync();
        _followScope?.Dispose();
        _followScope = null;
        await _remoteControlWorkspace.RetireBackgroundAsync(_ => true);
    }
}
