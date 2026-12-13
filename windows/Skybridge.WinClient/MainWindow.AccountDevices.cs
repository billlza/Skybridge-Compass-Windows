using System.Net.Http;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.Audio;
using Skybridge.WinClient.ViewModels;
namespace Skybridge.WinClient;
public sealed partial class MainWindow
{
    private AccountDevicesCoordinator? _accountDevices;
    private HttpClient? _accountDeviceHttp;
    private AudioAccountMembershipProvider? _audioMembership;
    private AudioAccountCredentialDispatcher? _audioCredentials;
    private AccountDevicesEntry? _accountDevicesReturnFocus;
    private void ConfigureAccountDevices()
    {
        _accountDeviceHttp=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(8)};
        var account=ViewModel.AccountSession;
        _audioCredentials=new AudioAccountCredentialDispatcher(action => DispatcherQueue.TryEnqueue(() => action()),account.GetAudioAuthenticationAsync);
        _audioMembership=new AudioAccountMembershipProvider(_accountDeviceHttp,account.ReadAudioAuthorization,_audioCredentials.AuthenticateAsync);
        _accountDevices=new AccountDevicesCoordinator(new AccountDeviceRosterClient(_accountDeviceHttp,new AudioAccountRegistryObserver(_audioMembership)),account.GetDeviceAuthenticationAsync,
            _remoteControlWorkspace.AccountIdentityAsync,WindowsAccountDeviceMetadata.ReadAsync,RemoteControlText);
        AccountDevicesFooter.Configure(_accountDevices,"AccountDevices.OpenFooter");
        AccountDevicesDashboard.Configure(_accountDevices,"AccountDevices.OpenDashboard",glassSurface: true);
        GeneralSettingsPanel.AccountEntry.Configure(_accountDevices,"AccountDevices.OpenSettings");
        AccountDevicesOverlay.Configure(_accountDevices);
        AccountDevicesDiscovery.Configure(_accountDevices, embedded: true);
        AccountDevicesFooter.OpenRequested+=OnOpenAccountDevices;
        AccountDevicesDashboard.OpenRequested+=OnOpenAccountDevices;
        GeneralSettingsPanel.AccountEntry.OpenRequested+=OnOpenAccountDevices;
        AccountDevicesOverlay.CloseRequested+=OnCloseAccountDevices;
        account.IdentityChanged+=OnAccountDevicesIdentityChanged;
        _codeAccountScope = account.AccountDeviceScope;
        _accountDevices.SetAccount(account.AccountDeviceScope);
        _accountDevices.PropertyChanged += OnRecentDirectoryChanged;
        _accountDevices.Start();
    }
    private int _rememberedPeersRead;

    private void OnSavedPeersChanged() => DispatcherQueue.TryEnqueue(RefreshRememberedPeers);

    private void OnRecentDirectoryChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(AccountDevicesCoordinator.Summary)) UpdateRecentPeers();
    }

    private IReadOnlyList<Services.RemoteControl.RemoteControlIdentityStore.RememberedPeer>? _pairedForHistory;

    private IEnumerable<string> ProtectedDevices() => ViewModel.DiscoveredPeers.Select(p => p.DeviceId)
        .Concat(_accountDevices?.RegisteredDeviceIds ?? []);

    private void UpdateRecentPeers()
    {
        RecentPeersCard.Visibility = ViewModel.Settings.HideOfflineDevices ? Visibility.Collapsed : Visibility.Visible;
        ClearOfflinePeers.Content = null;
        RecentPeersText.Text = "";
        ClearOfflinePeers.Visibility = Visibility.Collapsed;
        if (_hostShutdownInProgress || ViewModel.Settings.HideOfflineDevices || _pairedForHistory is null ||
            !ViewModel.IsDeviceDiscoverySelected || !ViewModel.IsDiscoveryLocalScanModeSelected) return;
        var shown = _remoteControlWorkspace.RecentDevices.Read(ReadFileAccountOwner(), _pairedForHistory, ProtectedDevices());
        RecentPeersText.Text = shown.Count == 0 ? RemoteControlText("DiscoveryNoRecentPeers") :
            string.Join(Environment.NewLine, shown.Select(peer => $"{peer.Name} · {peer.ConnectedAt.ToLocalTime():g} · {peer.Fingerprint}"));
        if (shown.Count == 0) return;
        var label = string.Format(RemoteControlText("DiscoveryClearOffline"), shown.Count);
        ClearOfflinePeers.Content = new WorkspaceActionItemView("ClearOffline", label, "\uE74D", true, label,
            "Skybridge.DeviceDiscovery.ClearOffline", new AsyncRelayCommand(() => ClearOfflinePeersAsync(shown),
                () => !_hostShutdownInProgress && !ViewModel.Settings.HideOfflineDevices));
        ClearOfflinePeers.Visibility = Visibility.Visible;
    }

    private async Task ClearOfflinePeersAsync(IReadOnlyList<RecentDeviceConnection> shown)
    {
        if (_hostShutdownInProgress || ReadFileAccountOwner() is not { } owner || shown.Count == 0) return;
        var token = _shellLifetime.Token;
        ClearOfflinePeers.IsEnabled = false;
        try
        {
            var saved = await _remoteControlWorkspace.ReadRememberedPeersAsync(token);
            if (_hostShutdownInProgress || !ReferenceEquals(owner, ReadFileAccountOwner()) || !owner.IsCurrent) return;
            _remoteControlWorkspace.RecentDevices.ClearOffline(owner, shown, saved, ProtectedDevices());
            _pairedForHistory = saved;
            UpdateRecentPeers();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception error) when (Services.Messaging.DeviceMailbox.IsStoreFailure(error))
        {
            if (ReferenceEquals(owner, ReadFileAccountOwner()))
                RecentPeersText.Text = RemoteControlText("DiscoverySavedPeersUnavailable");
        }
        finally { ClearOfflinePeers.IsEnabled = true; }
    }

    private void OnRememberedDiscoveryChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ViewModel.IsDeviceDiscoverySelected) or nameof(ViewModel.IsDiscoveryLocalScanModeSelected)
            or nameof(ViewModel.IsSignedIn) or nameof(ViewModel.SelectedFeature))
            RefreshRememberedPeers();
        else if (args.PropertyName == nameof(ViewModel.DiscoveredPeerCount))
            UpdateRecentPeers();
    }

    private async void RefreshRememberedPeers()
    {
        var read = ++_rememberedPeersRead;
        var scope = ViewModel.AccountSession.AccountDeviceScope;
        MessageActions.Children.Clear();
        MessageError.Visibility = Visibility.Collapsed;
        RememberedPeersText.Text = "";
        _pairedForHistory = null;
        UpdateRecentPeers();
        if (_hostShutdownInProgress || scope is null || !ViewModel.IsDeviceDiscoverySelected || !ViewModel.IsDiscoveryLocalScanModeSelected) return;
        bool Current() => !_hostShutdownInProgress && read == _rememberedPeersRead && ViewModel.AccountSession.AccountDeviceScope == scope;
        try
        {
            var peers = await _remoteControlWorkspace.ReadRememberedPeersAsync(CancellationToken.None);
            if (!Current()) return;
            foreach (var peer in peers) AddPairedActions(peer);
            _pairedForHistory = peers;
            UpdateRecentPeers();
            RememberedPeersText.Text = peers.Count == 0 ? RemoteControlText("DiscoveryNoSavedPeers") :
                string.Join(Environment.NewLine, peers.Select(peer =>
                {
                    var scopes = new List<string>();
                    if (peer.RemoteControl) scopes.Add(RemoteControlText("DiscoveryTrustRemote"));
                    if (peer.LanFiles) scopes.Add(RemoteControlText("DiscoveryTrustFiles"));
                    if (peer.WebRtc) scopes.Add("WebRTC");
                    return $"{peer.Name} · {string.Join(" / ", scopes)} · {peer.Fingerprint}";
                }));
        }
        catch (Exception error)
        {
            if (Current()) RememberedPeersText.Text = RemoteControlText("DiscoverySavedPeersUnavailable") + " " + error.Message;
        }
    }

    private WindowsWebRtcFileRecipient? _directorySource;
    private object? _pendingDirectoryRead;

    private void OnRoomPeerChanged() => DispatcherQueue.TryEnqueue(UpdateRoomActions);

    private void UpdateRoomActions()
    {
        if (_hostShutdownInProgress) return;
        var desktop = ViewModel.IsSignedIn ? _liveCodes.DesktopPeer : null;
        CodeDesktopAction.Content = desktop is null ? null : new WorkspaceActionItemView("CodeDesktop",
            RemoteControlText("DesktopActionCodeDesktop"), "\uE7F4", true, desktop.Name, "Skybridge.CrossNetwork.Desktop",
            new AsyncRelayCommand(() => OpenRoomDesktopAsync(desktop),
                () => !_hostShutdownInProgress && ViewModel.IsSignedIn && _liveCodes.DesktopPeer == desktop));
        CodeDesktopAction.Visibility = desktop is not null ? Visibility.Visible : Visibility.Collapsed;
        var source = ViewModel.IsSignedIn ? _liveCodes.DirectorySource : null;
        if (source != _directorySource)
        {
            _directorySource = source;
            _pendingDirectoryRead = null;
            MacDirectoryDevices.Text = "";
            MacDirectoryStatus.Text = source?.Name ?? "";
        }
        MacDirectoryRequest.IsEnabled = source is not null && _pendingDirectoryRead is null;
    }

    private async void OnMacDirectoryRequest(object sender, Microsoft.UI.Xaml.RoutedEventArgs args)
    {
        UpdateRoomActions();
        if (_directorySource is not { } source || _pendingDirectoryRead is not null) return;
        var request = _pendingDirectoryRead = new object();
        var account = ViewModel.AccountSession.AccountDeviceScope;
        bool IsCurrent() => !_hostShutdownInProgress && ReferenceEquals(_pendingDirectoryRead, request)
            && account is not null && account == ViewModel.AccountSession.AccountDeviceScope && _liveCodes.DirectorySource == source;
        MacDirectoryRequest.IsEnabled = false;
        MacDirectoryDevices.Text = "";
        MacDirectoryStatus.Text = RemoteControlText("MacDirectoryWaiting");
        try
        {
            var reply = await _liveCodes.ReadMacDirectoryAsync(source);
            if (!IsCurrent()) return;
            MacDirectoryStatus.Text = reply.Status switch
            {
                "shared" => reply.Devices.Length == 0 ? RemoteControlText("MacDirectoryEmpty") : source.Name,
                "declined" => RemoteControlText("MacDirectoryDeclined"),
                "busy" => RemoteControlText("MacDirectoryBusy"),
                "unavailable" => RemoteControlText("MacDirectoryUnavailable"),
                _ => throw new InvalidDataException("Unknown Mac directory status.")
            };
            MacDirectoryDevices.Text = string.Join(Environment.NewLine, reply.Devices.Select(device =>
                $"{device.Name} · {device.Model} · {RemoteControlText(device.Online ? "MacDirectoryOnline" : "MacDirectoryOffline")} · {DateTimeOffset.FromUnixTimeMilliseconds(device.LastSeenMs).ToLocalTime():g}"));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or TimeoutException or OperationCanceledException or System.Text.Json.JsonException)
        {
            if (IsCurrent()) MacDirectoryStatus.Text = error.Message;
        }
        finally
        {
            if (ReferenceEquals(_pendingDirectoryRead, request)) _pendingDirectoryRead = null;
            UpdateRoomActions();
        }
    }

    private string? _codeAccountScope;
    private async void OnAccountDevicesIdentityChanged(object? sender, AccountIdentity account)
    {
        var scope = ViewModel.AccountSession.AccountDeviceScope;
        _accountDevices?.SetAccount(scope);
        if (_codeAccountScope != scope)
        {
            CancelQrScan();
            _codeAccountScope = scope;
            _fileTransferWorkspace.ForgetAccountDraft();
            RefreshRememberedPeers();
            await _liveCodes.StopAsync();
            ViewModel.ApplyLiveConnectionCodeStatus(RemoteControlText("FileTransferLiveDisconnected"), true);
        }
    }
    private void OnOpenAccountDevices(object? sender,EventArgs args)
    {
        _accountDevicesReturnFocus=sender as AccountDevicesEntry;
        AccountDevicesOverlay.Visibility=Visibility.Visible;
        // Keep keyboard traversal inside the modal and restore its invoking control.
        SidebarNavigation.IsEnabled=false;
        DispatcherQueue.TryEnqueue(() => { if(AccountDevicesOverlay.Visibility==Visibility.Visible) AccountDevicesOverlay.FocusClose(); });
        _accountDevices?.Refresh();
    }
    private void OnCloseAccountDevices(object? sender,EventArgs args)
    {
        AccountDevicesOverlay.Visibility=Visibility.Collapsed;
        SidebarNavigation.IsEnabled=true;
        _accountDevicesReturnFocus?.RestoreFocus();
    }
    private async Task StopAccountDevicesAsync()
    {
        if (_accountDevices is not null) _accountDevices.PropertyChanged -= OnRecentDirectoryChanged;
        ViewModel.AccountSession.IdentityChanged-=OnAccountDevicesIdentityChanged;
        AccountDevicesFooter.OpenRequested-=OnOpenAccountDevices;
        AccountDevicesDashboard.OpenRequested-=OnOpenAccountDevices;
        GeneralSettingsPanel.AccountEntry.OpenRequested-=OnOpenAccountDevices;
        AccountDevicesOverlay.CloseRequested-=OnCloseAccountDevices;
        // Revoke audio immediately and drain the existing device loop and UI credential callback
        // before releasing the shared HTTP transport. Hiding the overlay does not stop these owners.
        await Task.WhenAll(_accountDevices?.DisposeAsync().AsTask() ?? Task.CompletedTask,
            _audioMembership?.DisposeAsync().AsTask() ?? Task.CompletedTask,
            _audioCredentials?.DisposeAsync().AsTask() ?? Task.CompletedTask);
        _accountDeviceHttp?.Dispose();
    }
}
