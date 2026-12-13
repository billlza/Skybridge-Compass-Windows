using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.RemoteControl;

public sealed partial class RemoteControlViewerWindow
{
    private readonly WindowsLiveConnectionCodes _codes;
    private readonly WindowDialogCoordinator _dialogs;
    private WindowsWebRtcFileRecipient? _selection;
    private RoomShare? _share;
    private bool Sharing => _share is not null;

    private sealed class RoomShare(WebRtcDesktopHost host, CancellationToken lifetime, CancellationToken transport)
    {
        internal WebRtcDesktopHost Host { get; } = host;
        internal CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(lifetime, transport);
        internal Task Completion = Task.CompletedTask;
    }

    internal void SelectRoom(WindowsWebRtcFileRecipient peer)
    {
        if (_changingHost || _background.Count != 0 || _connectionLifetime is not null)
        {
            StatusText.Text = _text("RemoteHostBusy");
            return;
        }
        if (_closing || Sharing) return;
        PeerSearch.Text = "";
        _selection = peer;
        RebuildPeers();
    }

    private void OnRoomChanged()
    {
        if (!DispatcherQueue.TryEnqueue(RebuildPeers) && !_closing)
            throw new InvalidOperationException("The WebRTC room change could not reach the desktop picker.");
    }

    private async void OnShareRoomClicked(object sender, RoutedEventArgs args)
    {
        try
        {
            if (Sharing)
            {
                await StopSharingAsync();
                return;
            }
            if (_closing || _changingHost || _background.Count != 0 || _refreshing ||
                _connectionLifetime is not null || PeerPicker.SelectedItem is not RoomChoice choice) return;
            var transport = _workspace.RoomScreenPermission;
            if (transport.IsCancellationRequested) throw new InvalidOperationException(_text("RemoteUdpDisabled"));
            var account = _currentAccount() ?? throw new InvalidOperationException(_text("RemoteViewerSignInRequired"));
            var clipboard = ShareClipboard.IsChecked == true
                ? _workspace.RemoteClipboard?.Request() ?? throw new InvalidOperationException(_text("RemoteViewerClipboardUnavailable.Text"))
                : null;
            ShareClipboard.IsChecked = false;
            RequestSound.IsChecked = false;
            var preferences = _workspace.DesktopPreferences();
            var link = _codes.OpenDesktop(choice.Peer);
            WindowsDesktopDisplay? approved = null;
            var host = new WebRtcDesktopHost(link,
                (config, video, audio) => new WindowsRemoteControlStream(config, video, audio, preferences,
                    approved ?? throw new InvalidOperationException("No display was approved for this viewer.")),
                (prompt, token) => ConfirmRoomShareAsync(prompt, account, display => approved = display, token), clipboard,
                (access, enabled) => PresentRoomShare(choice.Peer, access, enabled));
            var operation = new RoomShare(host, _lifetime.Token, transport);
            _share = operation;
            UpdateActions();
            StatusText.Text = _text("WebRtcScreenWaiting");
            operation.Completion = RunShareAsync(operation);
            await operation.Completion;
        }
        catch (Exception failure) { if (!_closing) StatusText.Text = failure.Message; }
    }

    private async Task RunShareAsync(RoomShare share)
    {
        try
        {
            await _workspace.ShareInRoomAsync(share.Host, share.Stop.Token);
            if (!_closing) StatusText.Text = _text(share.Host.Ready.IsCompletedSuccessfully
                ? "WebRtcSharingEnded" : "WebRtcNotShared");
        }
        catch (OperationCanceledException) when (share.Stop.IsCancellationRequested || _codes.DesktopPeer is null)
        {
            if (!_closing) StatusText.Text = _text("WebRtcSharingEnded");
        }
        finally
        {
            if (share.Host.Ready.IsFaulted) _ = share.Host.Ready.Exception;
            share.Host.Dispose();
            if (!share.Host.HasNativeOwner) ClearShare(share);
            else if (!_closing) ShareRoomButton.Content = _text("WebRtcReleaseAgain");
        }
    }

    private void ClearShare(RoomShare owner)
    {
        if (!ReferenceEquals(owner, _share)) return;
        _share = null;
        owner.Stop.Dispose();
        if (!_closing)
        {
            Title = _text("RemoteViewerTitle");
            RebuildPeers();
            UpdateActions();
        }
    }

    private async Task StopSharingAsync()
    {
        if (_share is not { } owner) return;
        owner.Stop.Cancel();
        if (!owner.Completion.IsCompleted) await owner.Completion;
        if (!ReferenceEquals(owner, _share)) return;
        // A failed native release keeps its owner. Only an explicit stop
        // or window shutdown retries that exact owner.
        await _workspace.FinishRoomShareAsync(owner.Host);
        ClearShare(owner);
        if (!_closing) StatusText.Text = _text("WebRtcSharingEnded");
    }

    private async Task<WebRtcDesktopDecision> ConfirmRoomShareAsync(WebRtcDesktopPrompt prompt,
        RemoteControlViewerAccount account, Action<WindowsDesktopDisplay> approveDisplay, CancellationToken token)
    {
        SharingDisplayPicker? picker = null;
        bool soundApproved = false;
        var result = await _dialogs.ShowAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (_closing || _currentAccount() != account || _codes.DesktopPeer != prompt.Peer)
                throw new InvalidOperationException(_text("WebRtcPeerChanged"));
            Activate();
            var peer = prompt.Peer;
            var label = $"{peer.Name}\n{peer.DeviceId}\n{peer.SignerFingerprint}";
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            content.Children.Add(new TextBlock { Text = _text("WebRtcScreenNotice"), TextWrapping = TextWrapping.Wrap });
            picker = new SharingDisplayPicker(WindowsDesktopDisplay.Choices(WindowsDesktopCapture.EnumerateDisplays()), _text);
            content.Children.Add(picker.Control);
            if (prompt.ClipboardRequested && prompt.CanControl)
                content.Children.Add(new TextBlock { Text = _text("WebRtcClipboardNotice"), TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog
            {
                XamlRoot = ViewerRoot.XamlRoot, Title = _text("WebRtcAllowScreen"), Content = content,
                PrimaryButtonText = _text("WebRtcViewOnly"), CloseButtonText = _text("LanPairingReject"),
                DefaultButton = ContentDialogButton.Close
            };
            if (prompt.CanControl)
                dialog.SecondaryButtonText = _text(prompt.ClipboardRequested ? "WebRtcAllowWithClipboard" : "WebRtcAllowInput");
            if (prompt.SoundRequested)
            {
                var sound = new CheckBox
                {
                    Content = _text("RemoteHostSystemAudio.Text"),
                    IsChecked = false
                };
                AutomationProperties.SetAutomationId(sound, "Skybridge.RemoteControl.RoomSoundConsent");
                dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
                void UpdateSoundConsent(object sender, RoutedEventArgs args)
                {
                    soundApproved = sound.IsChecked == true;
                    dialog.IsPrimaryButtonEnabled = soundApproved;
                    dialog.IsSecondaryButtonEnabled = soundApproved && prompt.CanControl;
                }
                sound.Checked += UpdateSoundConsent;
                sound.Unchecked += UpdateSoundConsent;
                content.Children.Add(sound);
            }
            AutomationProperties.SetAutomationId(dialog, "Skybridge.RemoteControl.RoomApproval");
            return new MainWindow.NativeWindowDialog(dialog);
        }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (_currentAccount() != account || _codes.DesktopPeer != prompt.Peer)
            throw new InvalidOperationException(_text("WebRtcPeerChanged"));
        if (prompt.SoundRequested != soundApproved) return WebRtcDesktopDecision.Decline;
        var decision = result switch
        {
            WindowDialogResult.Primary when soundApproved => WebRtcDesktopDecision.ViewWithSound,
            WindowDialogResult.Secondary when soundApproved && prompt.CanControl => WebRtcDesktopDecision.ControlWithSound,
            WindowDialogResult.Primary => WebRtcDesktopDecision.View,
            WindowDialogResult.Secondary when prompt.CanControl => WebRtcDesktopDecision.Control,
            _ => WebRtcDesktopDecision.Decline
        };
        if (decision != WebRtcDesktopDecision.Decline)
        {
            var display = (picker ?? throw new InvalidOperationException("The display picker was not opened.")).RequireSelection();
            approveDisplay(display);
        }
        return decision;
    }

    private void PresentRoomShare(WindowsWebRtcFileRecipient peer, RemoteControlAccess access, bool clipboard)
    {
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (_closing || _share?.Host.Access != access || _codes.DesktopPeer != peer) return;
            var status = _text(!access.AllowsInput ? "WebRtcSharingView" : clipboard ? "WebRtcSharingClipboard" : "WebRtcSharingControl");
            if (_share.Host.SharesAudio) status += " · " + _text("RemoteHostAudioGranted");
            StatusText.Text = $"{status} · {peer.Name}";
            Title = status;
        }))
            throw new InvalidOperationException("The sharing indicator is unavailable.");
    }
}
