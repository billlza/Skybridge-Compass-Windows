using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Skybridge.WinClient.RemoteControl;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.Audio;
using Skybridge.WinClient.Services.RemoteControl;
using Skybridge.WinClient.ViewModels;

namespace Skybridge.WinClient;

public sealed partial class MainWindow
{
    private async Task<WindowsDesktopDisplay?> PickSharingDisplayAsync(RemoteControlHostSessionStatus peer)
    {
        var displays = WindowsDesktopDisplay.Choices(WindowsDesktopCapture.EnumerateDisplays());
        if (displays.Length == 1) return displays[0];

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        SharingDisplayPicker? picker = null;
        var answer = await _dialogs.ShowAsync(() =>
        {
            picker = new SharingDisplayPicker(displays, RemoteControlText);
            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(new TextBlock
            {
                Text = $"{peer.DeviceName}\n{peer.DeviceId}",
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
            });
            panel.Children.Add(new TextBlock { Text = RemoteControlText("RemoteDisplayNotice"), TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(picker.Control);
            return new NativeWindowDialog(new ContentDialog
            {
                XamlRoot = RootShell.XamlRoot, Title = RemoteControlText("RemoteCaptureDisplay"), Content = panel,
                PrimaryButtonText = RemoteControlText("RemoteConfirmDisplay"),
                CloseButtonText = RemoteControlText("FileTransferLiveCancel"), DefaultButton = ContentDialogButton.Close
            });
        }, deadline.Token);
        if (answer != WindowDialogResult.Primary) return null;
        deadline.Token.ThrowIfCancellationRequested();
        return (picker ?? throw new InvalidOperationException("The display picker was not opened.")).RequireSelection();
    }

    private sealed class DesktopRun(AdvancedProtocol protocol, string title, AccountAudioAuthorization account)
    {
        internal readonly AdvancedProtocol Protocol = protocol;
        internal readonly string Title = title;
        internal readonly AccountAudioAuthorization Account = account;
        internal readonly CancellationTokenSource Stop = new();
        internal AdvancedViewerWindow? Viewer;
        internal RemoteDesktopSessionItem? Summary;
        internal Task Completion = Task.CompletedTask;
    }
    private readonly HashSet<DesktopRun> _manualDesktops = [];
    private CancellationTokenSource? _choosingDesktop;
    private readonly ManualDesktopHistory _desktopHistory = new();
    private AccountAudioAuthorization? _desktopOwner;

    private void OnDesktopIdentityChanged(object? sender, AccountIdentity identity)
    {
        RefreshClipboardPermission();
        _remoteControlViewer?.AccountChanged(identity.IsSignedIn ? ReadFileAccountOwner() : null);
        // A token refresh may preserve the exact owner. A replacement sign-in cannot.
        if (_desktopOwner is not null && (!identity.IsSignedIn || !_desktopOwner.IsCurrent ||
            !ReferenceEquals(_desktopOwner, ReadFileAccountOwner()))) CancelAdvancedDesktops();
    }

    private void OnManualDesktopActions(object sender, RoutedEventArgs args)
    {
        if (sender is Button button) ShowManualSessionMenu(button);
    }

    private void OnManualSessionContext(UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs args)
    {
        if (sender is FrameworkElement anchor && ShowManualSessionMenu(anchor)) args.Handled = true;
    }

    private bool ShowManualSessionMenu(FrameworkElement anchor)
    {
        if (_hostShutdownInProgress || anchor.DataContext is not RemoteDesktopSessionItemView { HasSessionActions: true } row)
            return false;
        var caption = RemoteControlText("ManualExpired");
        var menu = new MenuFlyout();
        var id = row.SessionId;
        var owner = _desktopOwner;
        void Add(string key, Action action)
        {
            var item = new MenuFlyoutItem { Text = RemoteControlText(key) };
            AutomationProperties.SetAutomationId(item, $"Skybridge.Advanced.{key}");
            item.Click += (_, _) =>
            {
                try
                {
                    if (_hostShutdownInProgress || owner is not { IsCurrent: true } ||
                        !ReferenceEquals(owner, ReadFileAccountOwner()) || !ReferenceEquals(owner, _desktopOwner))
                        throw new InvalidOperationException(caption);
                    action();
                }
                catch (Exception failure) { ViewModel.ReportRemoteDesktopError(failure); }
            };
            menu.Items.Add(item);
        }

        DesktopRun Current()
        {
            return _manualDesktops.SingleOrDefault(session => session.Summary?.SessionId == id &&
                ReferenceEquals(session.Account, owner) && !session.Stop.IsCancellationRequested && session.Viewer != null)
                ?? throw new InvalidOperationException(caption);
        }
        if (row.IsRecent)
        {
            Add("ManualReconnect", () =>
            {
                if (!_desktopHistory.Contains(id)) throw new InvalidOperationException(caption);
                var command = ViewModel.AdvancedRemoteDesktopConnectCommand;
                if (!command.CanExecute(null)) throw new InvalidOperationException(RemoteControlText("ManualBusy"));
                // The ordinary foreground picker always starts with blank fields and fresh consent.
                command.Execute(null);
            });
            Add("ManualRemove", () =>
            {
                if (!_desktopHistory.Remove(id)) throw new InvalidOperationException(caption);
                ViewModel.SetManualDesktopHistory(_desktopHistory.Snapshot());
            });
        }
        else
        {
            Add("ManualFocus", () => Current().Viewer?.Activate());
            Add("ManualCopy", () =>
            {
                var session = Current();
                var active = session.Summary ?? throw new InvalidOperationException(caption);
                var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
                var text = $"{active.TargetName} · {active.Transport} · {active.Quality}";
                if (session.Viewer?.StatisticsText() is { } sample) text += "\n" + sample;
                data.SetText(text);
                var options = new Windows.ApplicationModel.DataTransfer.ClipboardContentOptions
                {
                    IsAllowedInHistory = false, IsRoamable = false
                };
                if (!Windows.ApplicationModel.DataTransfer.Clipboard.SetContentWithOptions(data, options))
                    throw new InvalidOperationException(RemoteControlText("ManualCopyFailed"));
            });
            Add("UsbDisconnect", () => Current().Viewer?.CloseIfOpen());
        }
        menu.ShowAt(anchor);
        return true;
    }

    private DesktopConnectionPickers CreateDesktopPickers() => new(
        () =>
        {
            ViewModel.SelectedFeature = ViewModel.NavigationItems.Single(item => item.Id == FeatureEntryId.DeviceDiscovery);
            return Task.FromResult(DesktopNotice(RemoteControlText("ManualDiscovery")));
        }, ChooseAdvancedDesktopAsync, DesktopSummaries);

    private IReadOnlyList<RemoteDesktopSessionItem> DesktopSummaries() =>
        _manualDesktops.Where(run => run.Account.IsCurrent && ReferenceEquals(run.Account, ReadFileAccountOwner()) &&
            !run.Stop.IsCancellationRequested).Select(run => run.Summary).OfType<RemoteDesktopSessionItem>().ToArray();

    private static RemoteDesktopWorkspaceActionResult DesktopNotice(string message) => new(message, message, message);

    private void CancelAdvancedDesktops()
    {
        var clearRows = _desktopOwner is not null;
        _desktopOwner = null;
        _desktopHistory.Clear();
        _choosingDesktop?.Cancel();
        foreach (var run in _manualDesktops.ToArray())
        {
            run.Stop.Cancel();
            run.Viewer?.CloseIfOpen();
        }
        if (clearRows && !_hostShutdownInProgress)
        {
            ViewModel.SetManualDesktopHistory(_desktopHistory.Snapshot());
            ViewModel.SetManualDesktopSessions(DesktopSummaries(), RemoteControlText("RemoteViewerDisconnected"));
        }
    }

    private async Task StopAdvancedDesktopsAsync()
    {
        CancelAdvancedDesktops();
        await Task.WhenAll(_manualDesktops.Select(run => run.Completion).ToArray());
    }

    private async Task<RemoteDesktopWorkspaceActionResult> ChooseAdvancedDesktopAsync()
    {
        string T(string key) => RemoteControlText(key);
        if (_hostShutdownInProgress || _choosingDesktop is not null)
            throw new InvalidOperationException(T("ManualBusy"));
        // The form can be inspected without a session. Only the same active
        // account that opened it may authorize a connection.
        var epoch = ReadFileAccountOwner();
        using var lifetime = new CancellationTokenSource();
        _choosingDesktop = lifetime;
        var secret = new PasswordBox { Header = T("ManualPassword"), MaxLength = 16384 };
        try
        {
            var mode = new ComboBox
            {
                Header = T("ManualProtocol"), HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = new[] { "RDP", "VNC", "SSH", T("ManualCamera") }, SelectedIndex = 0
            };
            var endpoint = new TextBox { Header = T("ManualAddress"), MaxLength = 2048 };
            var port = new TextBox { Header = T("ManualPort"), MaxLength = 5, Text = "3389" };
            var user = new TextBox { Header = T("ManualUser"), MaxLength = 255 };
            var label = new TextBox { Header = T("ManualName"), MaxLength = 80 };
            var acknowledgement = new CheckBox();
            var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = .85 };
            var panel = new StackPanel { Spacing = 12, MinWidth = 340 };
            if (epoch is not { IsCurrent: true })
                panel.Children.Add(new TextBlock { Text = T("ManualSignIn"), TextWrapping = TextWrapping.Wrap });
            var target = new Grid { ColumnSpacing = 10 };
            target.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            target.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Grid.SetColumn(port, 1);
            port.Width = 96;
            target.Children.Add(endpoint);
            target.Children.Add(port);
            foreach (var item in new FrameworkElement[] { mode, target, label, user, secret, acknowledgement, hint })
                panel.Children.Add(item);
            foreach (var (element, id) in new (FrameworkElement, string)[]
                { (mode,"Protocol"), (endpoint,"Address"), (port,"Port"), (user,"Username"), (secret,"Password"),
                  (acknowledgement,"Consent"), (label,"Name") })
                AutomationProperties.SetAutomationId(element, $"Skybridge.Advanced.{id}");
            var dialog = new ContentDialog
            {
                XamlRoot = RootShell.XamlRoot, Title = T("ManualTitle"),
                Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 500 },
                PrimaryButtonText = T("ManualConnect"), CloseButtonText = T("FileTransferLiveCancel"),
                DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false
            };
            AdvancedProtocol Protocol() => mode.SelectedIndex switch
            {
                0 => AdvancedProtocol.Rdp, 1 => AdvancedProtocol.Vnc, 2 => AdvancedProtocol.Ssh,
                3 => AdvancedProtocol.Camera, _ => throw new InvalidOperationException(T("ManualProtocol"))
            };
            AdvancedEndpointConsent? confirmed = null;
            bool HasConsent() => acknowledgement.IsChecked == true &&
                confirmed?.Matches(Protocol(), endpoint.Text, port.Text) == true;
            void RevokeConsent()
            {
                confirmed = null;
                acknowledgement.IsChecked = false;
                dialog.IsPrimaryButtonEnabled = false;
            }
            void Validate()
            {
                var p = Protocol();
                var camera = p == AdvancedProtocol.Camera;
                var plain = endpoint.Text.Trim().StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase);
                var acknowledgementRequired = AdvancedEndpointConsent.Required(p, endpoint.Text);
                acknowledgement.Visibility = acknowledgementRequired ? Visibility.Visible : Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = epoch is { IsCurrent: true } && !string.IsNullOrWhiteSpace(endpoint.Text) &&
                    (camera
                        ? (plain || endpoint.Text.Trim().StartsWith("rtsps://", StringComparison.OrdinalIgnoreCase)) &&
                            (user.Text.Length == 0) == (secret.Password.Length == 0)
                        : ushort.TryParse(port.Text, out var n) && n > 0 &&
                            (p == AdvancedProtocol.Vnc || !string.IsNullOrWhiteSpace(user.Text))) &&
                    (!acknowledgementRequired || HasConsent());
            }
            void Configure()
            {
                var p = Protocol();
                bool camera = p == AdvancedProtocol.Camera;
                secret.Password = "";
                user.Text = "";
                endpoint.Text = "";
                RevokeConsent();
                port.Visibility = camera ? Visibility.Collapsed : Visibility.Visible;
                port.Text = camera ? "" : AdvancedTarget.DefaultPort(p).ToString(System.Globalization.CultureInfo.InvariantCulture);
                label.Visibility = camera ? Visibility.Visible : Visibility.Collapsed;
                endpoint.Header = camera ? T("ManualCameraAddress") : T("ManualAddress");
                endpoint.PlaceholderText = camera ? "rtsps://192.168.1.20/live" : T("ManualHost");
                user.Visibility = p == AdvancedProtocol.Vnc ? Visibility.Collapsed : Visibility.Visible;
                secret.Visibility = p == AdvancedProtocol.Rdp ? Visibility.Collapsed : Visibility.Visible;
                secret.MaxLength = p switch { AdvancedProtocol.Vnc => 8, AdvancedProtocol.Camera => 1024, _ => 16384 };
                hint.Text = T("ManualHint" + p);
                acknowledgement.Content = new TextBlock
                    { Text = T(camera ? "ManualPlainCamera" : "ManualPlainVnc"), TextWrapping = TextWrapping.Wrap };
                Validate();
            }
            mode.SelectionChanged += (_, _) => Configure();
            // TextChanging runs synchronously before the next render or UIA read.
            endpoint.TextChanging += (_, _) => RevokeConsent();
            port.TextChanging += (_, _) => RevokeConsent();
            endpoint.TextChanged += (_, _) => Validate();
            port.TextChanged += (_, _) => Validate();
            user.TextChanged += (_, _) => Validate();
            secret.PasswordChanged += (_, _) => Validate();
            acknowledgement.Checked += (_, _) =>
            {
                confirmed = new(Protocol(), endpoint.Text, port.Text);
                Validate();
            };
            acknowledgement.Unchecked += (_, _) => { confirmed = null; Validate(); };
            Configure();
            var result = await _dialogs.ShowAsync(() => new NativeWindowDialog(dialog), lifetime.Token);
            if (result != WindowDialogResult.Primary) return DesktopNotice(T("FileTransferLiveCancelled"));
            lifetime.Token.ThrowIfCancellationRequested();
            if (epoch is null) throw new InvalidOperationException(T("ManualSignIn"));
            epoch.RequireCurrent();
            var protocol = Protocol();
            bool isCamera = protocol == AdvancedProtocol.Camera;
            var consent = HasConsent();
            if (AdvancedEndpointConsent.Required(protocol, endpoint.Text) && !consent)
                throw new InvalidOperationException(T(isCamera ? "ManualPlainCamera" : "ManualPlainVnc"));
            if (_manualDesktops.Count >= 8) throw new InvalidOperationException(T("ManualBusy"));
            if (isCamera && _manualDesktops.Any(s => s.Protocol == AdvancedProtocol.Camera))
                throw new InvalidOperationException(T("ManualOneCamera"));
            var host = isCamera ? endpoint.Text.Trim() : AdvancedTarget.Host(endpoint.Text.Trim());
            var number = isCamera ? (ushort)0 : AdvancedTarget.Port(port.Text);
            var title = isCamera ? (string.IsNullOrWhiteSpace(label.Text) ? T("ManualCamera") : label.Text.Trim()) : $"{protocol.ToString().ToUpperInvariant()} · {host}";
            if (title.Any(char.IsControl)) throw new InvalidDataException(T("ManualName"));
            var run = new DesktopRun(protocol, title, epoch);
            if (!ReferenceEquals(epoch, ReadFileAccountOwner())) throw new InvalidOperationException(T("ManualSignIn"));
            _desktopOwner = epoch;
            _manualDesktops.Add(run);
            run.Completion = RunDesktopAsync(run, host, number, user.Text, secret.Password, consent);
            return DesktopNotice(T("ManualStarting"));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return DesktopNotice(T("FileTransferLiveCancelled"));
        }
        finally { secret.Password = ""; _choosingDesktop = null; }
    }

    private async Task RunDesktopAsync(DesktopRun run, string host, ushort port, string user, string password, bool consent)
    {
        var token = run.Stop.Token;
        var final = RemoteControlText("RemoteViewerDisconnected");
        try
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            run.Account.RequireCurrent();
            if (run.Protocol == AdvancedProtocol.Rdp)
            {
                await AdvancedRemotePlatform.RunRdpAsync(host, port, user,
                    () => ViewModel.SetManualDesktopSessions(DesktopSummaries(), RemoteControlText("ManualRdpOpened")), token);
                return;
            }
            var viewer = new AdvancedViewerWindow(run.Title, run.Protocol, RemoteControlText, run.Stop.Cancel,
                _operatorSettings.RequirePointerPreferences);
            run.Viewer = viewer;
            viewer.Activate();
            var pin = run.Protocol == AdvancedProtocol.Ssh
                ? await Task.Run(() => AdvancedRemotePlatform.ReadHost(host, port), token) : null;
            token.ThrowIfCancellationRequested();
            run.Account.RequireCurrent();
            using var connection = new AdvancedRemoteSession(run.Protocol, host, port, user, password, consent, pin);
            password = "";
            using var registration = token.Register(connection.Stop);
            while (true)
            {
                var update = await connection.NextAsync();
                if (update.Kind == "ended")
                {
                    if (update.Error is not null) throw new IOException(update.Error);
                    break;
                }
                token.ThrowIfCancellationRequested();
                run.Account.RequireCurrent();
                switch (update.Kind)
                {
                    case "verifyHost":
                        if (pin is not null || update.Fingerprint is not { Length: 50 } fingerprint ||
                            !fingerprint.StartsWith("SHA256:", StringComparison.Ordinal))
                            throw new InvalidDataException(RemoteControlText("ManualHostMismatch"));
                        if (!await viewer.ConfirmHostAsync(host, port, fingerprint, token))
                        {
                            final = RemoteControlText("FileTransferLiveCancelled");
                            return;
                        }
                        run.Account.RequireCurrent();
                        await Task.Run(() => AdvancedRemotePlatform.RememberHost(host, port, fingerprint), token);
                        token.ThrowIfCancellationRequested();
                        run.Account.RequireCurrent();
                        connection.Trust(fingerprint);
                        pin = fingerprint;
                        break;
                    case "active":
                        viewer.Connected(connection);
                        var transport = run.Protocol == AdvancedProtocol.Camera
                            ? (host.StartsWith("rtsps://", StringComparison.OrdinalIgnoreCase) ? "RTSPS" : "RTSP")
                            : run.Protocol.ToString().ToUpperInvariant();
                        run.Summary = new(run.Title, RemoteControlText("ManualActive"), transport,
                            run.Protocol switch { AdvancedProtocol.Camera => "H.264", AdvancedProtocol.Ssh => "PTY", _ => "RFB" },
                            RemoteControlText(run.Protocol == AdvancedProtocol.Camera ? "ManualViewOnly" : "ManualInteractive"))
                        {
                            SessionId = Guid.NewGuid()
                        };
                        ViewModel.SetManualDesktopSessions(DesktopSummaries(), RemoteControlText("ManualActive"));
                        break;
                    case "terminal": case "picture": viewer.Present(update); break;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            final = RemoteControlText("FileTransferLiveCancelled");
        }
        catch (Exception error) { final = error.Message; }
        finally
        {
            password = "";
            _manualDesktops.Remove(run);
            run.Viewer?.Finish(final);
            run.Stop.Dispose();
            if (!_hostShutdownInProgress && run.Account.IsCurrent && ReferenceEquals(run.Account, _desktopOwner) &&
                ReferenceEquals(run.Account, ReadFileAccountOwner()))
            {
                if (run.Summary is { } active)
                {
                    _desktopHistory.Record(active, DateTimeOffset.UtcNow, RemoteControlText("ManualEnded"));
                    ViewModel.SetManualDesktopHistory(_desktopHistory.Snapshot());
                }
                ViewModel.SetManualDesktopSessions(DesktopSummaries(), final);
            }
        }
    }
}
