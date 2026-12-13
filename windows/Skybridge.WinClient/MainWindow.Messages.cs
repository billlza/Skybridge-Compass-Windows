using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.Audio;
using Skybridge.WinClient.Services.Messaging;
using Skybridge.WinClient.Services.RemoteControl;
using Skybridge.WinClient.ViewModels;

namespace Skybridge.WinClient;

public sealed partial class MainWindow
{
    private void AddPairedActions(RemoteControlIdentityStore.RememberedPeer peer)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        string name = $"{peer.Name} · {peer.Fingerprint[..12]}";
        if (peer.LanFiles || peer.RemoteControl) row.Children.Add(MessageButton(peer, name));
        else row.Children.Add(new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
        var menu = new MenuFlyout();
        var manage = new Button { Content = RemoteControlText("DeviceTrustManage"), Flyout = menu };
        AutomationProperties.SetName(manage, $"{RemoteControlText("DeviceTrustManage")} {name}");
        var disconnect = new MenuFlyoutItem { Text = RemoteControlText("DeviceDisconnect"), IsEnabled = false };
        WeakReference<LanProductControlSession>? shown = null;
        menu.Opening += (_, _) =>
        {
            var link = ReadFileAccountOwner() is { } epoch ? _remoteControlWorkspace.DeviceConnection(epoch, peer) : null;
            shown = link is null ? null : new(link);
            disconnect.IsEnabled = shown is not null;
        };
        disconnect.Click += async (_, _) =>
        {
            if (shown is null || !shown.TryGetTarget(out var link))
            {
                MessageError.Text = RemoteControlText("DeviceDisconnectFailed");
                MessageError.Visibility = Visibility.Visible;
                return;
            }
            await ConfirmDeviceActionAsync(peer, manage, disconnect.Text, RemoteControlText("DeviceDisconnectBody"),
                RemoteControlText("DeviceDisconnected"), RemoteControlText("DeviceDisconnectFailed"),
                (owner, token) => _remoteControlWorkspace.DisconnectDeviceAsync(owner, peer, link, token));
        };
        menu.Items.Add(disconnect);
        foreach (var action in new[] { RemoteControlIdentityStore.PairingAction.Repair, RemoteControlIdentityStore.PairingAction.Forget })
        {
            bool forget = action == RemoteControlIdentityStore.PairingAction.Forget;
            var item = new MenuFlyoutItem { Text = RemoteControlText(forget ? "DeviceTrustForget" : "DeviceTrustRepair") };
            item.Click += async (_, _) => await ConfirmDeviceActionAsync(peer, manage, item.Text,
                RemoteControlText(forget ? "DeviceTrustForgetBody" : "DeviceTrustRepairBody"),
                RemoteControlText(forget ? "DeviceTrustForgotten" : "DeviceTrustRepaired"), RemoteControlText("DeviceTrustFailure"),
                (owner, token) => _remoteControlWorkspace.MaintainPairingAsync(owner, peer, action, token));
            menu.Items.Add(item);
        }
        Grid.SetColumn(manage, 1);
        row.Children.Add(manage);
        MessageActions.Children.Add(row);
    }

    private async Task ConfirmDeviceActionAsync(RemoteControlIdentityStore.RememberedPeer peer, Button source,
        string title, string body, string status, string failure, Func<AccountAudioAuthorization, CancellationToken, Task> apply)
    {
        if (!source.IsEnabled || _hostShutdownInProgress || ReadFileAccountOwner() is not { } epoch) return;
        source.IsEnabled = false;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shellLifetime.Token);
        var token = lifetime.Token;
        void Changed(object? sender, AccountIdentity identity)
        {
            if (!ReferenceEquals(epoch, ReadFileAccountOwner())) lifetime.Cancel();
        }
        ViewModel.AccountSession.IdentityChanged += Changed;
        try
        {
            var confirmed = await _dialogs.ShowAsync(() => new NativeWindowDialog(new ContentDialog
            {
                XamlRoot = RootShell.XamlRoot, Title = title,
                Content = new TextBlock
                {
                    Text = $"{body}\n\n{peer.Name}\n{peer.Id}\n{peer.Fingerprint}",
                    TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
                },
                PrimaryButtonText = title, CloseButtonText = RemoteControlText("FileTransferLiveCancel"),
                DefaultButton = ContentDialogButton.Close
            }), token);
            if (confirmed != WindowDialogResult.Primary || !ReferenceEquals(epoch, ReadFileAccountOwner())) return;
            await apply(epoch, token);
            token.ThrowIfCancellationRequested();
            MessageError.Visibility = Visibility.Collapsed;
            await _dialogs.ShowAsync(() => new NativeWindowDialog(new ContentDialog
            {
                XamlRoot = RootShell.XamlRoot, Title = title, Content = status,
                CloseButtonText = RemoteControlText("DeviceTextDone")
            }), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception error) when (DeviceMailbox.IsStoreFailure(error) || error is AggregateException or OperationCanceledException)
        {
            if (!token.IsCancellationRequested)
            {
                MessageError.Text = failure;
                MessageError.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            ViewModel.AccountSession.IdentityChanged -= Changed;
            source.IsEnabled = true;
        }
    }

    private Button MessageButton(RemoteControlIdentityStore.RememberedPeer peer, string name)
    {
        var button = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Content = new TextBlock { Text = $"{RemoteControlText("DeviceTextOpen")} · {name}", TextWrapping = TextWrapping.Wrap }
        };
        AutomationProperties.SetName(button, $"{RemoteControlText("DeviceTextOpen")} {peer.Name} {peer.Fingerprint[..12]}");
        button.Click += async (_, _) =>
        {
            if (_hostShutdownInProgress || ReadFileAccountOwner() is not { } epoch) return;
            button.IsEnabled = false;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_shellLifetime.Token);
            var token = lifetime.Token;
            void Changed(object? sender, AccountIdentity identity)
            {
                if (!ReferenceEquals(epoch, ReadFileAccountOwner())) lifetime.Cancel();
            }
            ViewModel.AccountSession.IdentityChanged += Changed;
            try
            {
                var mailbox = await _remoteControlWorkspace.OpenMessagesAsync(epoch, peer, token);
                token.ThrowIfCancellationRequested();
                using var view = new ConversationView(this, mailbox, peer.Name, lifetime);
                await _dialogs.ShowAsync(() => new NativeWindowDialog(view.Dialog), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error) when (DeviceMailbox.IsStoreFailure(error))
            {
                if (!token.IsCancellationRequested)
                {
                    MessageError.Text = RemoteControlText("DeviceTextFailure");
                    MessageError.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                ViewModel.AccountSession.IdentityChanged -= Changed;
                lifetime.Cancel();
                button.IsEnabled = true;
            }
        };
        return button;
    }

    private sealed class ConversationView : IDisposable
    {
        private readonly MainWindow _host;
        private readonly DeviceMailbox _box;
        private readonly CancellationTokenSource _lifetime;
        private readonly CancellationToken _token;
        private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(2) };
        private readonly StackPanel _rows = new() { Spacing = 10 };
        private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
        private readonly TextBox _draft = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 116 };
        private readonly Button _permission = new();
        private readonly ComboBox _follow = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
        private readonly TextBlock _followHint = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        private FollowMode _mode;
        private bool _projecting;
        private readonly Button _send = new() { HorizontalAlignment = HorizontalAlignment.Right };
        private long? _revision;
        private bool _allowed;
        private bool _busy;
        private bool _refreshing;
        private long _change;
        private bool _closed;
        internal ContentDialog Dialog { get; }

        internal ConversationView(MainWindow host, DeviceMailbox mailbox, string name, CancellationTokenSource lifetime)
        {
            _host = host;
            _box = mailbox;
            _lifetime = lifetime;
            _token = lifetime.Token;
            _draft.Header = Label("Compose");
            _draft.IsSpellCheckEnabled = false;
            _send.Content = Label("Send");
            _send.IsEnabled = false;
            _permission.Visibility = Visibility.Collapsed;
            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(new TextBlock
            {
                Text = $"{name} · {mailbox.Peer.Fingerprint}",
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
            });
            panel.Children.Add(new ScrollViewer
            {
                Content = _rows, MaxHeight = 196, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            });
            panel.Children.Add(_status);
            panel.Children.Add(_permission);
            _follow.Header = Label("Follow");
            foreach (string option in new[] { "Manual", "Connect", "ConnectWithClipboard" })
                _follow.Items.Add(Label(option));
            _follow.IsEnabled = false;
            _followHint.Text = Label("FollowHint");
            panel.Children.Add(_follow);
            panel.Children.Add(_followHint);
            panel.Children.Add(_draft);
            panel.Children.Add(_send);
            AutomationProperties.SetLiveSetting(_status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            Dialog = new ContentDialog
            {
                Title = Label("Title"), Content = panel, XamlRoot = host.RootShell.XamlRoot,
                CloseButtonText = Label("Done"), DefaultButton = ContentDialogButton.None
            };
            _draft.TextChanged += (_, _) => UpdateControls();
            _send.Click += async (_, _) => await UpdateAsync(Change.Send);
            _permission.Click += async (_, _) => await UpdateAsync(Change.Permission);
            _follow.SelectionChanged += async (_, _) =>
            {
                if (!_projecting && !_busy && _allowed && _follow.SelectedIndex >= 0 && _follow.SelectedIndex != (int)_mode)
                    await UpdateAsync(Change.Follow);
            };
            _refresh.Tick += Tick;
            Dialog.Opened += async (_, _) =>
            {
                _refresh.Start();
                await UpdateAsync(Change.Refresh);
            };
        }

        private string Label(string key) => _host.RemoteControlText("DeviceText" + key);
        private enum Change { Refresh, Send, Permission, Follow }

        private async void Tick(object? sender, object args) => await UpdateAsync(Change.Refresh);

        private void UpdateControls()
        {
            _draft.IsEnabled = _allowed && !_busy && !_box.Suspended;
            _send.IsEnabled = _draft.IsEnabled && !string.IsNullOrWhiteSpace(_draft.Text);
            _permission.IsEnabled = !_busy;
            _follow.IsEnabled = !_busy && _allowed;
        }

        private async Task UpdateAsync(Change operation)
        {
            if (_closed || _busy || _token.IsCancellationRequested) return;
            if (!_box.Owner.IsCurrent) { _lifetime.Cancel(); return; }
            bool readOnly = operation == Change.Refresh;
            if (readOnly && _refreshing) return;
            if (readOnly) _refreshing = true;
            else { _busy = true; ++_change; UpdateControls(); }
            var change = _change;
            var draft = _draft.Text;
            try
            {
                if (operation == Change.Send)
                {
                    try { DeviceText.Normalize(draft); }
                    catch (InvalidDataException) { _status.Text = Label("Invalid"); return; }
                    await Task.Run(() => _box.Enqueue(draft), _token);
                    if (_closed || _token.IsCancellationRequested) return;
                    if (_draft.Text == draft) _draft.Text = string.Empty;
                    _status.Text = Label("Queued");
                    _host._remoteControlWorkspace.WakeMessages(_box);
                }
                else if (operation == Change.Permission)
                {
                    bool enable = !_allowed;
                    await Task.Run(() => _box.SetPermission(enable), _token);
                    if (_closed || _token.IsCancellationRequested) return;
                    _host._remoteControlWorkspace.WakeMessages(_box);
                    _host.RefreshFollow();
                }
                else if (operation == Change.Follow)
                {
                    var selected = (FollowMode)_follow.SelectedIndex;
                    await Task.Run(() => _box.SetFollow(selected), _token);
                    _host.RefreshFollow();
                    if (_closed || _token.IsCancellationRequested) return;
                }
                var revision = _revision;
                var data = await Task.Run(() => _box.Read(revision), _token);
                if (change != _change || data is null || _closed || _token.IsCancellationRequested) return;
                _box.RequireCurrent();
                Show(data);
            }
            catch (OperationCanceledException) when (_token.IsCancellationRequested) { return; }
            // SQLITE_CONSTRAINT_TRIGGER is emitted by the two capacity checks in schema.sql.
            catch (Microsoft.Data.Sqlite.SqliteException error) when (error.SqliteExtendedErrorCode == 1811)
            {
                if (!_closed && change == _change) _status.Text = Label("Capacity");
            }
            catch (Exception error) when (DeviceMailbox.IsStoreFailure(error))
            {
                if (!_closed && change == _change && !_token.IsCancellationRequested)
                {
                    _refresh.Stop();
                    if (_box.Suspended) _host.RefreshFollow();
                    _revision = null;
                    _allowed = false;
                    _rows.Children.Clear();
                    _permission.Visibility = Visibility.Collapsed;
                    _follow.Visibility = Visibility.Collapsed;
                    _followHint.Visibility = Visibility.Collapsed;
                    _status.Text = Label("Failure");
                }
            }
            finally
            {
                if (readOnly) _refreshing = false;
                else _busy = false;
                if (!_closed) UpdateControls();
            }
        }

        private void Show(DeviceConversation data)
        {
            _revision = data.Revision;
            _allowed = data.Allowed;
            _mode = data.Follow;
            _projecting = true;
            try { _follow.SelectedIndex = (int)_mode; }
            finally { _projecting = false; }
            _follow.Visibility = _followHint.Visibility = _allowed ? Visibility.Visible : Visibility.Collapsed;
            _permission.Visibility = _box.FullTrust ? Visibility.Collapsed : Visibility.Visible;
            _permission.Content = Label(_allowed ? "Stop" : "Allow");
            _status.Text = Label(_box.Suspended ? "Suspended" : _allowed ? "Offline" : "Consent");
            _rows.Children.Clear();
            foreach (var item in data.Items)
            {
                var row = new StackPanel
                {
                    HorizontalAlignment = item.State == DeviceTextState.Received ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                    Spacing = 3, MaxWidth = 330
                };
                bool incoming = item.State == DeviceTextState.Received;
                var baseColor = (SolidColorBrush)Application.Current.Resources[
                    incoming ? "SkyBridgeTextSecondaryBrush" : "SkyBridgeAccentBrush"];
                row.Children.Add(new Border
                {
                    Background = new SolidColorBrush(baseColor.Color) { Opacity = incoming ? 0.12 : 0.22 },
                    Padding = new Thickness(8), CornerRadius = new CornerRadius(10),
                    Child = new TextBlock
                    {
                        Text = item.Letter.Text, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap
                    }
                });
                row.Children.Add(new TextBlock
                {
                    Text = $"{Label(item.State.ToString())} · {item.Letter.Timestamp().ToLocalTime():t}",
                    HorizontalAlignment = row.HorizontalAlignment, FontSize = 12, Opacity = 0.82
                });
                _rows.Children.Add(row);
            }
            if (_rows.Children.LastOrDefault() is FrameworkElement last) last.StartBringIntoView();
        }

        public void Dispose()
        {
            _closed = true;
            _refresh.Stop();
            _refresh.Tick -= Tick;
            _draft.Text = string.Empty;
            _rows.Children.Clear();
        }
    }
}
