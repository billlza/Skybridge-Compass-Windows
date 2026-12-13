using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.RemoteControl;
using Skybridge.WinClient.ViewModels;
using Windows.Graphics;

namespace Skybridge.WinClient.RemoteControl;

public sealed partial class RemoteControlViewerWindow : Window
{
    private readonly WindowsDeviceWorkspace _workspace;
    private readonly ObservableCollection<DiscoveredPeerView> _sourcePeers;
    private readonly ObservableCollection<PeerChoice> _peers = [];
    private readonly Func<Task<string>> _refreshPeers;
    private readonly Func<string, string> _text;
    private readonly Func<RemoteControlViewerAccount?> _currentAccount;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _connectionLifetime;
    private WindowsRemoteControlViewer? _connection;
    private Task? _connectOperation;
    private Task? _shutdownOperation;
    private Task? _stopOperation;
    private Action<RemoteControlAccess>? _accessHandler;
    private Action? _audioHandler;
    private Task _observation = Task.CompletedTask;
    private string _localFingerprint = "";
    private bool _refreshing, _closing, _shutdownComplete, _peerUpdatePending;

    internal RemoteControlViewerWindow(WindowsDeviceWorkspace workspace,
        ObservableCollection<DiscoveredPeerView> peers, Func<Task<string>> refreshPeers, Func<string, string> text,
        Func<RemoteControlViewerAccount?> currentAccount, WindowsLiveConnectionCodes codes,
        WindowsWebRtcFileRecipient? room, RectInt32 bounds)
    {
        _workspace = workspace;
        _sourcePeers = peers;
        _refreshPeers = refreshPeers;
        _text = text;
        _currentAccount = currentAccount;
        _codes = codes;
        _selection = room;
        _dialogs = new(action => DispatcherQueue.TryEnqueue(() => action()));
        InitializeComponent();
        AttachInput();
        Title = text("RemoteViewerTitle");
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "SkyBridgeCompass.ico"));
        AppWindow.MoveAndResize(bounds);
        PeerPicker.ItemsSource = _peers;
        _sourcePeers.CollectionChanged += OnPeersChanged;
        _codes.PeerChanged += OnRoomChanged;
        _workspace.DesktopPreferencesChanged += OnDesktopPreferencesChanged;
        if (_workspace.RemoteClipboard is { } clipboard) clipboard.Changed += OnClipboardChanged;
        AppWindow.Closing += OnClosing;
        Closed += OnClosed;
        StatusText.Text = text("RemoteViewerChoose");
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        ViewerRoot.Loaded -= OnLoaded;
        try
        {
            _localFingerprint = (await _workspace.GetConnectionIdentityAsync(_lifetime.Token)).PublicMaterial.ProtocolPublicKeyFingerprint;
            bool openRoom = _selection is not null;
            RebuildPeers();
            if (!openRoom) await RefreshAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception failure) { if (!_closing) StatusText.Text = failure.Message; }
    }

    private void OnPeersChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (_closing || _peerUpdatePending) return;
        _peerUpdatePending = true;
        if (!DispatcherQueue.TryEnqueue(() => { _peerUpdatePending = false; RebuildPeers(); }) && !_closing)
            throw new InvalidOperationException("The viewer could not present the updated discovery snapshot.");
    }
    private void RebuildPeers()
    {
        if (_closing || Sharing || _connection is not null || _connectOperation is { IsCompleted: false }) return;
        var selected = PeerPicker.SelectedItem as PeerChoice;
        var room = _selection ?? (selected as RoomChoice)?.Peer;
        _selection = null;
        _peers.Clear();
        if (_codes.DesktopPeer is { } live && _currentAccount() is not null)
            _peers.Add(new RoomChoice(live));
        foreach (var peer in _sourcePeers)
        {
            if (peer.Candidate is not { Routes.RemoteDesktop: { } endpoint } candidate ||
                candidate.Peer.PublicKeyFingerprint == _localFingerprint) continue;
            if (_peers.OfType<LanChoice>().Any(item => SameEndpoint(item.Candidate, candidate))) continue;
            _peers.Add(new LanChoice(candidate, $"{peer.DisplayName} · {endpoint.HostName}:{endpoint.Port}"));
        }
        if (room is not null)
            PeerPicker.SelectedItem = _peers.OfType<RoomChoice>().FirstOrDefault(item => item.Peer == room);
        else if (selected is LanChoice old)
            PeerPicker.SelectedItem = _peers.OfType<LanChoice>().FirstOrDefault(item => SameEndpoint(item.Candidate, old.Candidate));
        UpdateActions();
    }

    private async void OnRefreshClicked(object sender, RoutedEventArgs args) => await RefreshAsync();
    private async Task RefreshAsync()
    {
        if (_refreshing || _closing || Sharing || _connection is not null) return;
        _refreshing = true;
        UpdateActions();
        StatusText.Text = _text("RemoteViewerScanning");
        try
        {
            var status = await _refreshPeers();
            if (!_closing)
            {
                RebuildPeers();
                StatusText.Text = status;
            }
        }
        catch (Exception failure) { if (!_closing) StatusText.Text = failure.Message; }
        finally { _refreshing = false; if (!_closing) UpdateActions(); }
    }

    private void OnClipboardChanged()
    {
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (_closing) return;
            ShareClipboard.IsChecked = false;
            UpdateActions();
        }) && !_closing) throw new InvalidOperationException("The viewer could not display the clipboard permission change.");
    }

    private void OnDesktopPreferencesChanged(object? sender, SettingsChangedEventArgs args)
    {
        if (args.PropertyName is not ("" or nameof(SettingsService.EnableRemoteAudio) or nameof(SettingsService.RdEnableUDPTransport)))
            return;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (_closing) return;
            RequestSound.IsChecked = false;
            UpdateActions();
        }) && !_closing)
            throw new InvalidOperationException("The viewer could not update its audio permission.");
    }

    private void OnPeerChanged(object sender, SelectionChangedEventArgs args)
    {
        if (ShareClipboard is not null) ShareClipboard.IsChecked = false;
        if (RequestSound is not null) RequestSound.IsChecked = false;
        UpdateActions();
    }

    private async void OnConnectClicked(object sender, RoutedEventArgs args)
    {
        if (Sharing || _connectOperation is { IsCompleted: false } || _connection is not null || PeerPicker.SelectedItem is not PeerChoice peer) return;
        _connectOperation = ConnectAsync(peer);
        try { await _connectOperation; }
        catch (Exception failure) { if (!_closing) StatusText.Text = failure.Message; }
        finally { if (!_closing) { RebuildPeers(); UpdateActions(); } }
    }

    private async Task ConnectAsync(PeerChoice peer)
    {
        _connectionLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _stopOperation = null;
        var token = _connectionLifetime.Token;
        PeerPicker.IsEnabled = false;
        ConnectButton.IsEnabled = false;
        RefreshButton.IsEnabled = false;
        ShareClipboard.IsEnabled = false;
        RequestSound.IsEnabled = false;
        ShareRoomButton.IsEnabled = false;
        DisconnectButton.IsEnabled = true;
        StatusText.Text = _text("RemoteViewerAuthenticating");
        try
        {
            var account = _currentAccount() ?? throw new InvalidOperationException(_text("RemoteViewerSignInRequired"));
            var clipboard = ShareClipboard.IsChecked == true
                ? _workspace.RemoteClipboard?.Request() ?? throw new InvalidOperationException(_text("RemoteViewerClipboardUnavailable.Text"))
                : null;
            ShareClipboard.IsChecked = false;
            var soundRequested = RequestSound.IsChecked == true;
            RequestSound.IsChecked = false;
            var preferences = _workspace.DesktopPreferences();
            WindowsRemoteControlViewer connection;
            if (peer is RoomChoice selected)
            {
                token.ThrowIfCancellationRequested();
                connection = new WindowsRemoteControlViewer(_codes.OpenDesktop(selected.Peer), account, clipboard, preferences, token);
            }
            else if (peer is LanChoice lan)
            {
                var sound = soundRequested ? await ChooseAudioAsync(account, token) : null;
                if (soundRequested && sound is null)
                {
                    StatusText.Text = _text("RemoteViewerChoose");
                    await StopConnectionAsync();
                    return;
                }
                token.ThrowIfCancellationRequested();
                if (_currentAccount() != account || PeerPicker.SelectedItem is not LanChoice current || current != lan)
                    throw new InvalidOperationException(_text("WebRtcPeerChanged"));
                using var authority = await _workspace.PrepareViewerAuthenticationAsync(lan.Candidate, account, token);
                connection = await WindowsRemoteControlViewer.ConnectAsync(authority, clipboard, preferences, sound, token);
            }
            else throw new InvalidOperationException("Select a verified desktop.");
            _connection = connection;
            StartInput(connection, token);
            _accessHandler = access => OnAccessChanged(connection, access);
            connection.AccessChanged += _accessHandler;
            _audioHandler = () => OnAudioChanged(connection);
            connection.AudioActivityChanged += _audioHandler;
            _observation = ObserveAsync(connection);
            StatusText.Text = _text("RemoteViewerWaitingApproval");
            _ = await connection.Ready.WaitAsync(token);
            var player = await connection.Player.WaitAsync(token);
            if (_closing || token.IsCancellationRequested || _connection != connection) return;
            VideoElement.SetMediaPlayer(player);
            player.Play();
            _presenting = true;
            PresentationButton.Visibility = Visibility.Visible;
            SetFullScreen(preferences.FullScreen);
            InputSurface.IsEnabled = true;
            OnAccessChanged(connection, connection.Access ?? throw new InvalidOperationException("The host did not retain its approved viewing grant."));
            DisconnectButton.IsEnabled = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception failure)
        {
            if (!_closing) StatusText.Text = failure.Message;
            try { await StopConnectionAsync(); }
            catch (Exception cleanup) { throw new AggregateException("Remote connection and cleanup failed.", failure, cleanup); }
        }
        finally { if (!_closing) UpdateActions(); }
    }

    private void SetFullScreen(bool enabled)
    {
        if ((AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen) != enabled)
            AppWindow.SetPresenter(enabled ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);
        PresentationButton.Content = _text(enabled ? "ManualWindow" : "ManualFullScreen");
    }

    private void OnPresentationClicked(object sender, RoutedEventArgs args)
    {
        if (!_presenting || _closing) return;
        try
        {
            SetFullScreen(AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen);
            if (InputSurface.IsEnabled) InputSurface.Focus(FocusState.Programmatic);
        }
        catch (Exception failure) { StatusText.Text = failure.Message; }
    }

    private void OnAccessChanged(WindowsRemoteControlViewer owner, RemoteControlAccess access)
    {
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (_closing || _connection != owner || _stopOperation is not null) return;
            if (_inputGrant != access) { ClearInputState(); _inputGrant = access; }
            ShowStatus(owner, access);
        }) && !_closing)
            throw new InvalidOperationException("The viewer window could not receive the host's input ownership update.");
    }

    private void OnAudioChanged(WindowsRemoteControlViewer owner)
    {
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closing && _connection == owner && _stopOperation is null && owner.Access is { } access)
                ShowStatus(owner, access);
        }) && !_closing)
            throw new InvalidOperationException("The viewer window could not receive the audio status.");
    }

    private void ShowStatus(WindowsRemoteControlViewer owner, RemoteControlAccess access)
    {
        StatusText.Text = _text(!access.AllowsInput ? "RemoteViewerObserving" :
            owner.SharesClipboard ? "RemoteClipboardActive" : "RemoteViewerControlling");
        if (owner.ReceivesAudio)
            StatusText.Text += " · " + _text(owner.ReceivingAudio ? "RemoteViewerAudioReceiving" : "RemoteViewerAudioWaiting");
    }

    private async Task ObserveAsync(WindowsRemoteControlViewer connection)
    {
        var outcome = await connection.Completion;
        if (_closing || _connection != connection) return;
        InputSurface.IsEnabled = false;
        if (outcome.CleanupFailures.Count > 0)
            StatusText.Text = new AggregateException("Remote viewing cleanup failed.", outcome.CleanupFailures).Message;
        else if (_inputFailure is { } inputFailure) StatusText.Text = inputFailure.Message;
        else if (outcome.Failure is not null and not RemoteCaptureEndedException)
            StatusText.Text = outcome.Failure.Message;
        else StatusText.Text = _text(outcome.EndReason switch
        {
            RemoteStreamTermination.PermissionRevoked => "RemoteViewerRevoked",
            RemoteStreamTermination.UserStopped => "RemoteViewerHostEnded",
            RemoteStreamTermination.CaptureFailed => "RemoteViewerCaptureFailed",
            _ => "RemoteViewerDisconnected"
        });
        try { await FinishConnectionAsync(connection); }
        catch (Exception failure) { if (!_closing) StatusText.Text = failure.Message; }
    }

    private async void OnDisconnectClicked(object sender, RoutedEventArgs args)
    {
        try { await StopConnectionAsync(); StatusText.Text = _text("RemoteViewerDisconnected"); }
        catch (Exception failure) { StatusText.Text = failure.Message; }
    }

    private async Task StopConnectionAsync()
    {
        _connectionLifetime?.Cancel();
        if (_connection is { } connection) await FinishConnectionAsync(connection);
        await _observation;
        _connectionLifetime?.Dispose();
        _connectionLifetime = null;
        if (!_closing) { RebuildPeers(); UpdateActions(); }
    }

    private Task FinishConnectionAsync(WindowsRemoteControlViewer connection) =>
        _stopOperation ??= FinishConnectionCoreAsync(connection);

    private async Task FinishConnectionCoreAsync(WindowsRemoteControlViewer connection)
    {
        InputSurface.IsEnabled = false;
        _presenting = false;
        PresentationButton.Visibility = Visibility.Collapsed;
        _connectionLifetime?.Cancel();
        _inputs?.Writer.TryComplete();
        VideoElement.SetMediaPlayer(null);
        connection.AccessChanged -= _accessHandler;
        connection.AudioActivityChanged -= _audioHandler;
        _audioHandler = null;
        _accessHandler = null;
        await connection.DisposeAsync();
        await _inputPump;
        _inputs = null;
        ClearInputState();
        _connection = null;
        _connectionLifetime?.Dispose();
        _connectionLifetime = null;
        if (!_closing)
        {
            RebuildPeers(); UpdateActions();
            SetFullScreen(false);
        }
    }

    private void UpdateActions()
    {
        if (_closing) return;
        var idle = !Sharing && _connection is null && !_refreshing && _connectOperation is not { IsCompleted: false };
        var room = PeerPicker.SelectedItem as RoomChoice;
        RoomActions.Visibility = (Sharing || room is not null && idle) ? Visibility.Visible : Visibility.Collapsed;
        ShareRoomButton.IsEnabled = Sharing || (idle && room is not null && _codes.DesktopPeer == room.Peer);
        ShareRoomButton.Content = _text(Sharing ? "WebRtcStopSharing" : "WebRtcShareScreen");
        var clipboardEnabled = _workspace.RemoteClipboard?.Enabled == true;
        ShareClipboard.IsEnabled = idle && clipboardEnabled && PeerPicker.SelectedItem is PeerChoice;
        RequestSound.Visibility = idle && PeerPicker.SelectedItem is LanChoice ? Visibility.Visible : Visibility.Collapsed;
        RequestSound.IsEnabled = idle && !_workspace.RemoteAudioPermission.IsCancellationRequested;
        ToolTipService.SetToolTip(RequestSound, RequestSound.IsEnabled
            ? _text("RemoteViewerSound.Text") : _text("RemoteAudioDisabled"));
        ClipboardHint.Visibility = idle && !clipboardEnabled ? Visibility.Visible : Visibility.Collapsed;
        PeerPicker.IsEnabled = idle;
        RefreshButton.IsEnabled = idle;
        ConnectButton.IsEnabled = idle && PeerPicker.SelectedItem is PeerChoice;
        DisconnectButton.IsEnabled = _connection is not null || _connectionLifetime is not null;
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_shutdownComplete) return;
        args.Cancel = true;
        try { await CloseForShutdownAsync(); }
        catch (Exception failure) { StatusText.Text = failure.Message; _closing = false; _shutdownOperation = null; }
    }

    internal Task CloseForShutdownAsync()
    {
        if (_shutdownOperation is not null) return _shutdownOperation;
        _closing = true;
        _shutdownOperation = CloseCoreAsync();
        return _shutdownOperation;
    }

    private async Task CloseCoreAsync()
    {
        _lifetime.Cancel();
        var failures = new List<Exception>();
        try { await StopSharingAsync(); }
        catch (Exception failure) { failures.Add(failure); }
        try { await _dialogs.DisposeAsync(); }
        catch (Exception failure) { failures.Add(failure); }
        try { if (_connectOperation is { } connect) await connect; }
        catch (Exception failure) { failures.Add(failure); }
        try { await StopConnectionAsync(); }
        catch (Exception failure) { failures.Add(failure); }
        if (failures.Count > 0) throw new AggregateException("The remote viewer could not finish shutting down.", failures);
        _shutdownComplete = true;
        Close();
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _sourcePeers.CollectionChanged -= OnPeersChanged;
        _workspace.DesktopPreferencesChanged -= OnDesktopPreferencesChanged;
        _codes.PeerChanged -= OnRoomChanged;
        if (_workspace.RemoteClipboard is { } clipboard) clipboard.Changed -= OnClipboardChanged;
        AppWindow.Closing -= OnClosing;
        Closed -= OnClosed;
        _lifetime.Dispose();
    }

    private static bool SameEndpoint(DiscoveryBrowserPeerCandidate first, DiscoveryBrowserPeerCandidate next) =>
        string.Equals(first.Peer.DeviceId, next.Peer.DeviceId, StringComparison.OrdinalIgnoreCase)
        && first.Peer.PublicKeyFingerprint == next.Peer.PublicKeyFingerprint
        && first.Routes.RemoteDesktop == next.Routes.RemoteDesktop;

    private abstract record PeerChoice(string Label);
    private sealed record LanChoice(DiscoveryBrowserPeerCandidate Candidate, string Display) : PeerChoice(Display);
    private sealed record RoomChoice(WindowsWebRtcFileRecipient Peer) : PeerChoice(
        $"WebRTC · {Peer.Name} · {Peer.SignerFingerprint[..12]}");
}
