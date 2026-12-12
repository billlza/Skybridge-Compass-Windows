using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.RemoteControl;
using Skybridge.WinClient.ViewModels;
using System.Globalization;

namespace Skybridge.WinClient;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _usbOpening;
    private sealed record CableChoice(RemoteControlIdentityStore.RememberedPeer Peer)
    {
        public string Label => $"{Peer.Name} · {Peer.Fingerprint[..12]}";
    }

    private async void OnUsbConnect(object sender, RoutedEventArgs args)
    {
        if (_hostShutdownInProgress || _usbOpening is not null ||
            sender is not Button { DataContext: UsbDeviceItemView { CanConnectUsb: true, Instance: { } location } row } button) return;
        using var attempt = new CancellationTokenSource();
        _usbOpening = attempt;
        button.IsEnabled = false;
        try
        {
            var epoch = ReadFileAccountOwner() ?? throw new InvalidOperationException(RemoteControlText("FileTransferLiveSignIn"));
            epoch.RequireCurrent();
            var identity = await _remoteControlWorkspace.GetConnectionIdentityAsync(attempt.Token);
            var choices = identity.RememberedPeers().Where(p => p.LanFiles || p.RemoteControl).Select(p => new CableChoice(p)).ToArray();
            if (choices.Length == 0) throw new InvalidOperationException(RemoteControlText("UsbPairFirst"));
            var android = row.DeviceTypeKey == "android";
            var selected = new UsbCableSelection(location, ParseUsbNumber(row.VendorId), ParseUsbNumber(row.ProductId), android);
            if (!android)
            {
                UsbConnectionStatus.Text = RemoteControlText("UsbVerifying");
                UsbAbort.Visibility = Visibility.Visible;
                var advertisement = await NativeUsbCable.InspectAppleAsync(selected, attempt.Token);
                epoch.RequireCurrent();
                UsbAbort.Visibility = Visibility.Collapsed;
                UsbConnectionStatus.Text = "";
                choices = choices.Where(item => NativeUsbCable.MatchesApple(advertisement, item.Peer.Id, item.Peer.Fingerprint)).ToArray();
                if (choices.Length != 1) throw new InvalidDataException(RemoteControlText("UsbPairFirst"));
            }
            var picker = new ComboBox
            {
                DisplayMemberPath = nameof(CableChoice.Label), ItemsSource = choices, MinWidth = 320,
                PlaceholderText = RemoteControlText("UsbPairedPeer"), SelectedIndex = android ? -1 : 0, IsEnabled = android
            };
            AutomationProperties.SetAutomationId(picker, "Skybridge.Usb.Peer");
            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(new TextBlock { Text = row.Name, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(picker);
            panel.Children.Add(new TextBlock
            {
                Text = RemoteControlText(android ? "UsbAndroidNotice" : "UsbAppleNotice"),
                TextWrapping = TextWrapping.Wrap
            });
            var dialog = new ContentDialog
            {
                XamlRoot = RootShell.XamlRoot, Title = RemoteControlText("UsbConnect"), Content = panel,
                PrimaryButtonText = RemoteControlText("UsbConnect"), IsPrimaryButtonEnabled = picker.SelectedItem is CableChoice,
                CloseButtonText = RemoteControlText("FileTransferLiveCancel"), DefaultButton = ContentDialogButton.Close
            };
            picker.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = picker.SelectedItem is CableChoice;
            var answer = await _dialogs.ShowAsync(() => new NativeWindowDialog(dialog), attempt.Token);
            if (answer != WindowDialogResult.Primary || picker.SelectedItem is not CableChoice choice) return;
            epoch.RequireCurrent();
            if (!ViewModel.UsbDevices.Any(d => d.Instance == location && d.VendorId == row.VendorId && d.ProductId == row.ProductId &&
                d.DeviceId == row.DeviceId && d.CanConnectUsb))
                throw new InvalidDataException(RemoteControlText("UsbAttachmentChanged"));
            UsbConnectionStatus.Text = RemoteControlText("UsbVerifying");
            UsbAbort.Visibility = Visibility.Visible;
            var session = await _fileTransferWorkspace.ConnectUsbAsync(selected, choice.Peer, epoch, attempt.Token);
            ShowUsbSession(session);
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested) { UsbConnectionStatus.Text = RemoteControlText("FileTransferLiveCancelled"); }
        catch (Exception failure) { UsbConnectionStatus.Text = failure.Message; }
        finally
        {
            button.IsEnabled = true;
            UsbAbort.Visibility = Visibility.Collapsed;
            _usbOpening = null;
        }
    }

    private static ushort ParseUsbNumber(string value) =>
        value.Length == 6 && value.StartsWith("0x", StringComparison.Ordinal) &&
            ushort.TryParse(value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var result)
                ? result : throw new InvalidDataException("Invalid USB inventory ID.");

    private void OnUsbAbort(object sender, RoutedEventArgs args) => _usbOpening?.Cancel();

    private void ShowUsbSession(LanProductControlSession session)
    {
        var suite = session.NegotiatedSuite switch
        {
            0x0012 => "Q-Periapt", 0x0102 => "ML-KEM-768-FS", 0x0101 => "ML-KEM-768",
            _ => throw new InvalidDataException("Missing verified USB suite.")
        };
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.Children.Add(new TextBlock
        {
            Text = $"{RemoteControlText("UsbVerified")} · {session.PeerDisplayName} · {suite} · {session.PeerHandshakeIdentity.Fingerprint[..12]}",
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
        });
        var disconnect = new Button { Content = RemoteControlText("UsbDisconnect") };
        AutomationProperties.SetAutomationId(disconnect, "Skybridge.Usb.Disconnect");
        Grid.SetColumn(disconnect, 1);
        row.Children.Add(disconnect);
        disconnect.Click += async (_, _) =>
        {
            disconnect.IsEnabled = false;
            try { await _remoteControlWorkspace.DisconnectUsbAsync(session); }
            catch (Exception error) { UsbConnectionStatus.Text = error.Message; disconnect.IsEnabled = true; }
        };
        UsbConnectionStatus.Text = "";
        UsbLiveSessions.Children.Add(row);
        _ = ObserveUsbSessionAsync(session, row);
    }

    private async Task ObserveUsbSessionAsync(LanProductControlSession session, Grid row)
    {
        try
        {
            var failure = await session.Completion;
            await _remoteControlWorkspace.DisconnectUsbAsync(session);
            if (!_hostShutdownInProgress) UsbConnectionStatus.Text = failure?.Message ?? RemoteControlText("FileTransferLiveDisconnected");
        }
        catch (Exception error)
        {
            if (!_hostShutdownInProgress) UsbConnectionStatus.Text = error.Message;
        }
        finally { UsbLiveSessions.Children.Remove(row); }
    }
}
