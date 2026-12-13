using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.FileTransfer;
using Skybridge.WinClient.Services.RemoteControl;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Skybridge.WinClient;

public sealed partial class MainWindow
{
    private bool _connectingFileTransfer;
    private bool _disconnectingFileTransfer;

    private async void OnFileReceiveClicked(object sender, RoutedEventArgs args)
    {
        if (_hostShutdownInProgress || !FileReceiveButton.IsEnabled) return;
        FileReceiveButton.IsEnabled = false;
        try
        {
            if (_fileTransferWorkspace.HasPassiveReception) { await _fileTransferWorkspace.StopPassiveReceptionAsync(); return; }
            var epoch = ViewModel.AccountSession.ReadAudioAuthorization() ?? throw new InvalidOperationException(RemoteControlText("FileTransferLiveSignIn"));
            var networks = await WindowsDeviceWorkspace.OperatorNetworkInterfacesAsync(CancellationToken.None);
            if (networks.Count == 0) throw new InvalidOperationException(RemoteControlText("FileReceiveNoNetwork"));
            var picker = new ComboBox { MinWidth = 260, DisplayMemberPath = nameof(RemoteControlNetworkInterface.DisplayName),
                ItemsSource = networks, SelectedIndex = networks.Count == 1 ? 0 : -1, PlaceholderText = RemoteControlText("AudioReceiveNetworkLabel") };
            var answer = await _dialogs.ShowAsync(() =>
            {
                epoch.RequireCurrent();
                var dialog = new ContentDialog
                {
                    XamlRoot = RootShell.XamlRoot, Title = RemoteControlText("FileReceiveNetworkTitle"), Content = picker,
                    PrimaryButtonText = RemoteControlText("FileReceiveStart"), CloseButtonText = RemoteControlText("FileTransferLiveCancel"),
                    IsPrimaryButtonEnabled = picker.SelectedItem is RemoteControlNetworkInterface, DefaultButton = ContentDialogButton.Close
                };
                picker.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = picker.SelectedItem is RemoteControlNetworkInterface;
                return new NativeWindowDialog(dialog);
            }, CancellationToken.None);
            if (answer != WindowDialogResult.Primary || picker.SelectedItem is not RemoteControlNetworkInterface selected) return;
            epoch.RequireCurrent();
            await _fileTransferWorkspace.StartPassiveReceptionAsync(selected, epoch, new NativePairingApproval(this, filesOnly: true));
        }
        catch (Exception failure) { ViewModel.ApplyLiveFileTransfer(await _fileTransferWorkspace.BuildReadOnlySnapshotAsync(), failure.Message); }
        finally
        {
            FileReceiveButton.Content = RemoteControlText(_fileTransferWorkspace.HasPassiveReception ? "FileReceiveStop" : "FileReceiveStart");
            FileReceiveButton.IsEnabled = !_hostShutdownInProgress;
        }
    }

    private void OnFileInvitationClicked(object sender, RoutedEventArgs args)
    {
        ViewModel.SelectDiscoveryMode(ViewModels.DiscoveryMode.Qr);
        ViewModel.SelectedFeature = ViewModel.NavigationItems.Single(item => item.Id == FeatureEntryId.DeviceDiscovery);
    }

    private void OnFileTransferDragOver(object sender, DragEventArgs args)
    {
        args.AcceptedOperation = !_hostShutdownInProgress && !ViewModel.InteractiveActionIsBusy &&
            args.DataView.Contains(StandardDataFormats.StorageItems) ? DataPackageOperation.Copy : DataPackageOperation.None;
    }

    private async void OnFileTransferDrop(object sender, DragEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            if (_hostShutdownInProgress || !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            await ViewModel.RunFileSelectionAsync(async () =>
            {
                var items = await args.DataView.GetStorageItemsAsync();
                var hasFolder = items.Any(item => item.IsOfType(StorageItemTypes.Folder));
                if (hasFolder && items.Count != 1) throw new InvalidOperationException(RemoteControlText("FileTransferLiveSelectionLimit"));
                var result = await _fileTransferWorkspace.StageDroppedPathsAsync(items.Select(item => item.Path).ToArray(), hasFolder);
                ViewModel.ApplyLiveFileTransfer(await _fileTransferWorkspace.BuildReadOnlySnapshotAsync(), result.Status);
            });
        }
        catch (Exception failure) { ViewModel.ApplyLiveFileTransfer(await _fileTransferWorkspace.BuildReadOnlySnapshotAsync(), failure.Message); }
        finally { deferral.Complete(); }
    }

    private void OnDraftChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_hostShutdownInProgress) return;
        var (files, sending) = _fileTransferWorkspace.DraftSnapshot();
        RetireFilePreviews(sending ? null : files);
        DraftPanel.Visibility = files.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        DraftFiles.ItemsSource = files;
        DraftFiles.IsEnabled = DraftClear.IsEnabled = DraftSend.IsEnabled = !sending;
        DraftPause.Visibility = sending && _fileTransferWorkspace.CanPause ? Visibility.Visible : Visibility.Collapsed;
        DraftSend.Content = RemoteControlText(_fileTransferWorkspace.CanContinue ? "FileTransferContinue" : "FileTransferStart");
        DraftCancel.Visibility = sending ? Visibility.Visible : Visibility.Collapsed;
    });

    private async void OnSendDraft(object sender, RoutedEventArgs args)
    {
        try { await ViewModel.RunFileSelectionAsync(async () => { await _fileTransferWorkspace.SendDraftAsync(); }); }
        catch (Exception failure) { ViewModel.ApplyLiveFileTransfer(_fileTransferWorkspace.Snapshot(), failure.Message); }
    }

    private void OnPauseDraft(object sender, RoutedEventArgs args) => _fileTransferWorkspace.PauseBatch();
    private void OnCancelDraft(object sender, RoutedEventArgs args) => _fileTransferWorkspace.CancelBatch();
    private void OnEditDraft(object sender, RoutedEventArgs args)
    {
        var isClear = ReferenceEquals(sender, DraftClear);
        var file = (sender as FrameworkElement)?.DataContext as DraftFile;
        if (!isClear && file is null) return;
        try { _fileTransferWorkspace.EditDraft(isClear ? null : file); }
        catch (InvalidOperationException failure) { ViewModel.ApplyLiveFileTransfer(_fileTransferWorkspace.Snapshot(), failure.Message); }
    }

    private async void OnFileTransferAccountChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ViewModel.IsSignedIn) && !ViewModel.IsSignedIn && !_hostShutdownInProgress)
        {
            _usbOpening?.Cancel();
            CancelAdvancedDesktops();
            _fileTransferWorkspace.ForgetAccountDraft();
            await DisconnectFileTransferAsync();
        }
    }

    private async void OnFileTransferDisconnectClicked(object sender, RoutedEventArgs args) => await DisconnectFileTransferAsync();

    private async Task DisconnectFileTransferAsync()
    {
        if (_disconnectingFileTransfer) return;
        _disconnectingFileTransfer = true;
        FileTransferDisconnectButton.IsEnabled = false;
        try { await _fileTransferWorkspace.DisconnectAsync(); }
        catch (Exception failure) { ViewModel.ApplyLiveFileTransfer(await _fileTransferWorkspace.BuildReadOnlySnapshotAsync(), failure.Message); }
        finally { FileReceiveButton.Content = RemoteControlText(_fileTransferWorkspace.HasPassiveReception ? "FileReceiveStop" : "FileReceiveStart"); _disconnectingFileTransfer = false; if (!_hostShutdownInProgress) FileTransferDisconnectButton.IsEnabled = true; }
    }

    private void OnTerminalFileTransfer(FileTransferHistoryItem item)
    {
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (!_hostShutdownComplete)
                _notifications.ObserveTransfer(item, RemoteControlText, ViewModel.Settings.ShowFileTransferNotifications);
        }) && !_hostShutdownComplete)
            WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "notifications", "The transfer notification could not be dispatched.");
    }

    private async void OnRevealReceivedFile(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: ViewModels.FileTransferHistoryItemView { CanRevealReceivedFile: true } item }) return;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(item.Detail);
            var folder = await file.GetParentAsync() ?? throw new DirectoryNotFoundException(RemoteControlText("FileTransferRevealFailed"));
            var options = new Windows.System.FolderLauncherOptions();
            options.ItemsToSelect.Add(file);
            if (!await Windows.System.Launcher.LaunchFolderAsync(folder, options))
                throw new IOException(RemoteControlText("FileTransferRevealFailed"));
        }
        catch (Exception error)
        {
            ViewModel.ApplyLiveFileTransfer(_fileTransferWorkspace.Snapshot(), error.Message);
        }
    }

    private async void OnClearTransferHistoryClicked(object sender, RoutedEventArgs args) =>
        await ViewModel.ClearFileTransferHistoryAsync();

    private void OnFileTransferChanged(FileTransferWorkspaceSnapshot snapshot, string status)
    {
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (!_hostShutdownComplete)
            {
                var current = _fileTransferWorkspace.Snapshot();
                ViewModel.ApplyLiveFileTransfer(current, _fileTransferWorkspace.BuildCompletedStatus(current));
            }
        }) && !_hostShutdownComplete)
            throw new InvalidOperationException("The transfer state could not be presented in the application window.");
    }

    private async void OnDiscoveredFilePeerClicked(object sender, RoutedEventArgs args)
    {
        if (_connectingFileTransfer || _hostShutdownInProgress || sender is not Button { DataContext: ViewModels.DiscoveredPeerView { Candidate: { } row } }) return;
        _connectingFileTransfer = true;
        try
        {
            var peers = ViewModel.DiscoveredPeers.Select(p => p.Candidate).OfType<DiscoveryBrowserPeerCandidate>().ToArray();
            if (!peers.Any(p => ReferenceEquals(p, row))) throw new InvalidOperationException(RemoteControlText("FileTransferLiveNoPeers"));
            var selected = DiscoveryPeerRoutes.JoinFileTransferServices(row, peers);
            ViewModel.SelectedFeature = ViewModel.NavigationItems.Single(item => item.Id == FeatureEntryId.FileTransfer);
            await _fileTransferWorkspace.ConnectSelectedPeerAsync(selected);
        }
        catch (Exception failure)
        {
            ViewModel.ApplyLiveFileTransfer(await _fileTransferWorkspace.BuildReadOnlySnapshotAsync(), failure.Message);
            _notifications.Add(RemoteControlText("FileTransferLiveConnect"), failure.Message, "\uEA39");
        }
        finally { _connectingFileTransfer = false; }
    }

    private async void OnFileTransferConnectClicked(object sender, RoutedEventArgs args)
    {
        if (_connectingFileTransfer || _hostShutdownInProgress) return;
        _connectingFileTransfer = true;
        FileTransferConnectButton.IsEnabled = false;
        try { await _fileTransferWorkspace.ConnectSelectedPeerAsync(); }
        catch (Exception failure)
        {
            ViewModel.ApplyLiveFileTransfer(await _fileTransferWorkspace.BuildReadOnlySnapshotAsync(), failure.Message);
        }
        finally { _connectingFileTransfer = false; if (!_hostShutdownInProgress) FileTransferConnectButton.IsEnabled = true; }
    }

    private sealed class NativeFileTransferSelection(MainWindow window) : IFileTransferSelectionClient
    {
        private readonly WindowsDiscoveryBrowserClient _peerDiscovery =
            WindowsNativeRuntimeDependencyFactory.CreateFeaturePeerDiscoveryClient();
        public string DestinationDirectory
        {
            get { window._operatorSettings.RequireTrustedTransferSettings(); return Environment.ExpandEnvironmentVariables(window.ViewModel.Settings.DefaultTransferPath); }
        }
        public bool KeepAwakeDuringTransfer => window.ViewModel.Settings.KeepSystemAwakeDuringTransfer;
        public FileTransferSlots TransferSlots => window._fileTransferSlots;
        public FileSendSettings SendSettings
        {
            get { window._operatorSettings.RequireTrustedTransferSettings(); return new(window.ViewModel.Settings.TransferBufferSize, window.ViewModel.Settings.TransferSpeedLimitMBps,
                window.ViewModel.Settings.AutoRetryFailedTransfers, window.ViewModel.Settings.RetryCount); }
        }
        public PublishReceivedFile PublishIncoming => (partial, root, name, hash, authorize, token) =>
        {
            var settings = window._operatorSettings;
            settings.RequireTrustedTransferSettings();
            var scan = settings.ScanTransferFilesForVirus;
            var level = settings.ScanLevel;
            void AuthorizePublication(Action publish) => authorize(() =>
            {
                settings.RequireTrustedTransferSettings();
                if (settings.ScanTransferFilesForVirus && (!scan || level != settings.ScanLevel))
                    throw new IOException("File scan settings changed before the file could be saved.");
                publish();
            });
            return scan ? WindowsReceivedFileScan.PublishAsync(partial, root, name, hash, level, AuthorizePublication, token)
                : ClassicFileTransferReceiver.PublishVerifiedAsync(partial, root, name, hash, AuthorizePublication, token);
        };

        public async Task<IReadOnlyList<string>> SelectPathsAsync(bool folder, CancellationToken cancellationToken)
        {
            var files = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(window.AppWindow.Id);
            if (folder)
            {
                var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(window.AppWindow.Id);
                var selected = await picker.PickSingleFolderAsync().AsTask(cancellationToken);
                if (selected is null) return [];
                files.SuggestedFolder = selected.Path;
            }
            var selection = await files.PickMultipleFilesAsync().AsTask(cancellationToken);
            return selection.Select(file => file.Path).ToArray();
        }

        public async Task<bool> ConfirmResendAsync(string name, CancellationToken token)
        {
            var result = await window._dialogs.ShowAsync(() => new NativeWindowDialog(new ContentDialog
            {
                XamlRoot = window.RootShell.XamlRoot,
                Title = window.RemoteControlText("FileTransferDraftCheckReceipt"),
                Content = name,
                PrimaryButtonText = window.RemoteControlText("FileTransferDraftResend"),
                CloseButtonText = window.RemoteControlText("FileTransferLiveCancel"),
                DefaultButton = ContentDialogButton.Close
            }), token);
            return result == WindowDialogResult.Primary;
        }

        public async Task<FileRecipientSelection?> SelectRecipientAsync(IReadOnlyList<LanFileRecipient> connected, WindowsWebRtcFileRecipient? webRtc, CancellationToken cancellationToken)
        {
            if (connected.Count > 0 || webRtc != null)
            {
                var names = connected.GroupBy(peer => peer.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                    .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
                var choices = connected.Select(peer => new ConnectedChoice(new FileRecipientSelection.Connected(peer), names.Contains(peer.DisplayName)
                    ? $"{peer.DisplayName} · {(peer.IsUsb ? "USB" : "LAN")} · {peer.DeviceId}" : $"{peer.DisplayName} · {(peer.IsUsb ? "USB" : "LAN")}")).ToList();
                if (webRtc is not null) choices.Add(new(new FileRecipientSelection.WebRtc(webRtc), $"{webRtc.Name} · WebRTC"));
                var picker = new ComboBox {
                    MinWidth = 380, DisplayMemberPath = nameof(ConnectedChoice.Name),
                    PlaceholderText = window.RemoteControlText("FileTransferLiveChoosePeer"),
                    ItemsSource = choices
                };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(picker, "Skybridge.FileTransfer.ConnectedPeer");
                var dialog = new ContentDialog {
                    XamlRoot = window.RootShell.XamlRoot, Title = window.RemoteControlText("FileTransferLiveConnectedRecipients"),
                    Content = picker, PrimaryButtonText = window.RemoteControlText("FileTransferLiveSendToSelected"),
                    SecondaryButtonText = window.RemoteControlText("FileTransferLiveDiscoverAnother"),
                    CloseButtonText = window.RemoteControlText("FileTransferLiveCancel"), IsPrimaryButtonEnabled = false
                };
                picker.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = picker.SelectedItem is ConnectedChoice;
                var result = await window._dialogs.ShowAsync(() => new NativeWindowDialog(dialog), cancellationToken);
                if (result == WindowDialogResult.Primary)
                {
                    var selected = picker.SelectedItem as ConnectedChoice ?? throw new InvalidOperationException("No file receiver was selected.");
                    return selected.Selection;
                }
                if (result != WindowDialogResult.Secondary) return null;
            }
            var candidate = await SelectPeerAsync(cancellationToken);
            return candidate is null ? null : new FileRecipientSelection.Discovered(candidate);
        }

        private sealed record ConnectedChoice(FileRecipientSelection Selection, string Name);

        public async Task<DiscoveryBrowserPeerCandidate?> SelectPeerAsync(CancellationToken cancellationToken)
        {
            // File operations own their discovery result. The UI refresh command may
            // legitimately skip while busy, and its filtered cache is not a lookup result.
            var snapshot = await _peerDiscovery.BuildReadOnlySnapshotAsync(new(
                DiscoveryBrowserAction.Refresh, SkyBridgeProtocolConstants.TcpControlDnsSdService,
                "", "", false, WindowsDiscoveryBrowserClient.DefaultInputPolicy.ExtendedSearchSeconds), cancellationToken);
            var candidates = snapshot.Peers.ToArray();
            var files = DiscoveryPeerRoutes.FileConnectionChoices(candidates);
            if (files.Count == 0) throw new InvalidOperationException(window.RemoteControlText("FileTransferLiveNoPeers"));
            var picker = new ComboBox { MinWidth = 380, ItemsSource = files.Select(peer => new PeerChoice(peer,
                peer.IsLinuxFileControl ? $"{peer.Peer.DisplayName} · {window.RemoteControlText("FileTransferLinuxCheck")}" : peer.Peer.DisplayName)).ToArray(),
                DisplayMemberPath = nameof(PeerChoice.Name), PlaceholderText = window.RemoteControlText("FileTransferLiveChoosePeer") };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(picker, "Skybridge.FileTransfer.Peer");
            var dialog = new ContentDialog {
                XamlRoot = window.RootShell.XamlRoot, Title = window.RemoteControlText("FileTransferLiveChoosePeer"), Content = picker,
                PrimaryButtonText = window.RemoteControlText("FileTransferLiveConnect"), CloseButtonText = window.RemoteControlText("FileTransferLiveCancel"),
                IsPrimaryButtonEnabled = false
            };
            picker.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = picker.SelectedItem is PeerChoice;
            var result = await window._dialogs.ShowAsync(() => new NativeWindowDialog(dialog), cancellationToken);
            if (result != WindowDialogResult.Primary) return null;
            var selected = (picker.SelectedItem as PeerChoice)?.Candidate ?? throw new InvalidOperationException("No transfer peer was selected.");
            return DiscoveryPeerRoutes.JoinFileTransferServices(selected, candidates);
        }

        public async Task<bool> CompareLanDeviceAsync(string device, string digits, CancellationToken token)
        {
            var result = await window._dialogs.ShowAsync(() =>
            {
                token.ThrowIfCancellationRequested(); window.RestoreMainWindow();
                var body = new StackPanel { Spacing = 12 };
                body.Children.Add(new TextBlock { Text = device, TextWrapping = TextWrapping.Wrap });
                var code = new TextBlock { Text = digits, FontSize = 32, IsTextSelectionEnabled = true };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(code, "Skybridge.FileTransfer.PairingCode");
                body.Children.Add(code);
                body.Children.Add(new TextBlock { Text = window.RemoteControlText("WebRtcPairingCompare"), TextWrapping = TextWrapping.Wrap });
                return new NativeWindowDialog(new ContentDialog
                {
                    XamlRoot = window.RootShell.XamlRoot, Title = window.RemoteControlText("LanPairingTitle"), Content = body,
                    PrimaryButtonText = window.RemoteControlText("LanPairingSave"),
                    CloseButtonText = window.RemoteControlText("WebRtcPairingMismatch"), DefaultButton = ContentDialogButton.Close
                });
            }, token);
            return result == WindowDialogResult.Primary;
        }

        public async Task<bool> ApproveIncomingAsync(ClassicFileMetadata metadata, string destinationDirectory, CancellationToken cancellationToken)
        {
            return await window._dialogs.ShowAsync(() =>
            {
                var details = new TextBlock
                {
                    Text = $"{metadata.SenderDeviceName}\n{metadata.FileName}\n{metadata.FileSize:N0} B\n{destinationDirectory}",
                    TextWrapping = TextWrapping.Wrap
                };
                AutomationProperties.SetAutomationId(details, "Skybridge.FileTransfer.Incoming.Details");
                var dialog = new ContentDialog
                {
                    XamlRoot = window.RootShell.XamlRoot, Title = window.RemoteControlText("FileTransferLiveIncoming"),
                    Content = details,
                    PrimaryButtonText = window.RemoteControlText("FileTransferLiveAccept"), CloseButtonText = window.RemoteControlText("FileTransferLiveDecline")
                };
                AutomationProperties.SetAutomationId(dialog, "Skybridge.FileTransfer.Incoming");
                return new NativeWindowDialog(dialog);
            }, cancellationToken).ConfigureAwait(false) == WindowDialogResult.Primary;
        }

        private sealed record PeerChoice(DiscoveryBrowserPeerCandidate Candidate, string Name);
    }
}
