using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.Audio;
using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.RemoteControl;

public sealed partial class RemoteControlViewerWindow
{
    // The visible host owns this window's player and input pump. An inactive
    // host retains its original transport, trust lifetime and completion owner.
    private sealed record ParkedHost(LanChoice Choice, WindowsRemoteControlViewer Connection,
        CancellationTokenSource Lifetime, Task Observation);

    private readonly List<ParkedHost> _background = [];
    private readonly AccountAudioAuthorization? _accountOwner;
    private LanChoice? _lanHost;
    private Task _hostOperation = Task.CompletedTask;
    private bool _changingHost;

    internal void AccountChanged(AccountAudioAuthorization? current)
    {
        if (_closing || _accountOwner is { IsCurrent: true } && ReferenceEquals(_accountOwner, current)) return;
        // Stop even if the UI dispatcher is shutting down. A new login with the
        // same display name must never adopt this window's pending connections.
        _lifetime.Cancel();
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try { await CloseForShutdownAsync(); }
            catch (Exception error) { StatusText.Text = error.Message; }
        }) && !_shutdownComplete)
            throw new InvalidOperationException("The retired desktop window could not close.");
    }

    private void RequireAccount()
    {
        if (_closing || _lifetime.IsCancellationRequested || _accountOwner?.IsCurrent != true || _currentAccount() is null)
            throw new InvalidOperationException(_text("RemoteViewerSignInRequired"));
    }

    private void RefreshHosts(bool idle)
    {
        var active = _lanHost is not null && _presenting;
        var next = _background.FirstOrDefault();
        HostBar.Visibility = active || next is not null || _changingHost ? Visibility.Visible : Visibility.Collapsed;
        CurrentHost.Text = _changingHost ? _text("RemoteHostChanging") : _lanHost?.Label ?? _text("RemoteViewerChoose");
        AddHost.Visibility = active && next is null ? Visibility.Visible : Visibility.Collapsed;
        AddHost.IsEnabled = active && next is null && !_changingHost;
        OtherHost.Tag = EndOtherHost.Tag = next;
        OtherHost.Visibility = EndOtherHost.Visibility = next is null ? Visibility.Collapsed : Visibility.Visible;
        OtherHost.IsEnabled = EndOtherHost.IsEnabled = next is not null && (active || idle) && !_changingHost;
        OtherHost.Content = next is null ? null : _text("RemoteHostSwitch") + " · " + next.Choice.Label;
        ToolTipService.SetToolTip(OtherHost, next?.Choice.Label);
    }

    private async void OnHostAction(object sender, RoutedEventArgs args)
    {
        if (_closing || _changingHost || _refreshing || Sharing || _connectOperation is { IsCompleted: false }) return;
        HostNotice.Visibility = Visibility.Collapsed;
        if (ReferenceEquals(sender, AddHost))
        {
            if (_background.Count != 0 || _lanHost is null || !_presenting) return;
            await ChangeHostAsync(null);
        }
        else if (sender is Button { Tag: ParkedHost next } && _background.Contains(next))
            await ChangeHostAsync(next, ReferenceEquals(sender, EndOtherHost));
    }

    private async Task ChangeHostAsync(ParkedHost? next, bool remove = false)
    {
        if (_changingHost || _closing) return;
        _changingHost = true;
        UpdateActions();
        try
        {
            _hostOperation = ChangeHostCoreAsync(next, remove);
            await _hostOperation;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) { if (!_closing) ShowHostFailure(error); }
        finally
        {
            _hostOperation = Task.CompletedTask;
            _changingHost = false;
            if (!_closing)
            {
                RebuildPeers();
                UpdateActions();
                if (next is not null && !remove && !ReferenceEquals(next, _background.FirstOrDefault()) &&
                    _connection is null && _connectionLifetime is null)
                    RestoreRemainingHost();
            }
        }
    }

    private async Task ChangeHostCoreAsync(ParkedHost? next, bool remove)
    {
        RequireAccount();
        if (remove && next is not null)
        {
            await StopBackgroundAsync(next);
            return;
        }
        if (_connection is not null) await ParkCurrentAsync();
        if (next is null)
        {
            PeerSearch.Text = "";
            PeerPicker.SelectedItem = null;
            StatusText.Text = _text("RemoteViewerChoose");
            return;
        }
        RequireAccount();
        if (!_background.Remove(next)) throw new InvalidOperationException(_text("RemoteViewerDisconnected"));
        _connection = next.Connection;
        _connectionLifetime = next.Lifetime;
        _observation = next.Observation;
        _stopOperation = null;
        _lanHost = next.Choice;
        try
        {
            var token = next.Lifetime.Token;
            await next.Connection.SetFocusedAsync(true, token);
            token.ThrowIfCancellationRequested();
            RequireAccount();
            if (_connection != next.Connection) throw new InvalidOperationException(_text("RemoteViewerDisconnected"));
            AttachForeground(next.Connection, token);
            PeerPicker.SelectedItem = _peers.OfType<LanChoice>().FirstOrDefault(item =>
                SameEndpoint(item.Candidate, next.Choice.Candidate));
            await PresentForegroundAsync(next.Connection, token);
        }
        catch (Exception failure)
        {
            try { if (_connection == next.Connection) await StopConnectionAsync(); }
            catch (Exception cleanup) { throw new AggregateException("Restoring and retiring the desktop failed.", failure, cleanup); }
            throw;
        }
    }

    private async Task ParkCurrentAsync()
    {
        if (_connection is not { } current || _connectionLifetime is not { } lifetime ||
            _lanHost is not { } selected || !_presenting || _background.Count >= 2)
            throw new InvalidOperationException(_text("RemoteHostBusy"));
        var token = lifetime.Token;
        try
        {
            ReleaseInput();
            _presenting = false;
            InputSurface.IsEnabled = false;
            PresentationButton.Visibility = Visibility.Collapsed;
            _inputs?.Writer.TryComplete();
            await _inputPump.WaitAsync(TimeSpan.FromSeconds(3), token);
            if (_inputFailure is { } error) throw error;
            token.ThrowIfCancellationRequested();
            RequireAccount();
            VideoElement.SetMediaPlayer(null);
            await current.SetFocusedAsync(false, token);
            token.ThrowIfCancellationRequested();
            RequireAccount();
            if (_connection != current || current.Completion.IsCompleted)
                throw new InvalidOperationException(_text("RemoteViewerDisconnected"));
            SetFullScreen(false);
            DetachForeground(current);
            _background.Insert(0, new(selected, current, lifetime, _observation));
            _observation = Task.CompletedTask;
            _inputs = null;
            _connection = null;
            _connectionLifetime = null;
            _lanHost = null;
            _stopOperation = null;
        }
        catch (Exception failure)
        {
            try { if (_connection == current) await StopConnectionAsync(); }
            catch (Exception cleanup) { throw new AggregateException("Suspending and retiring the desktop failed.", failure, cleanup); }
            throw;
        }
    }

    private void AttachForeground(WindowsRemoteControlViewer connection, CancellationToken token)
    {
        StartInput(connection, token);
        _accessHandler = access => OnAccessChanged(connection, access);
        connection.AccessChanged += _accessHandler;
        _audioHandler = () => OnAudioChanged(connection);
        connection.AudioActivityChanged += _audioHandler;
    }

    private void DetachForeground(WindowsRemoteControlViewer connection)
    {
        connection.AccessChanged -= _accessHandler;
        connection.AudioActivityChanged -= _audioHandler;
        _audioHandler = null;
        _accessHandler = null;
    }

    private async Task PresentForegroundAsync(WindowsRemoteControlViewer connection, CancellationToken token)
    {
        var player = await connection.Player.WaitAsync(token);
        if (_closing || token.IsCancellationRequested || _connection != connection) return;
        RequireAccount();
        VideoElement.SetMediaPlayer(player);
        player.Play();
        _presenting = true;
        PresentationButton.Visibility = Visibility.Visible;
        SetFullScreen(connection.Preferences.FullScreen);
        InputSurface.IsEnabled = true;
        OnAccessChanged(connection, connection.Access ?? throw new InvalidOperationException(_text("RemoteViewerDisconnected")));
        DisconnectButton.IsEnabled = true;
    }

    private async Task StopBackgroundAsync(ParkedHost item)
    {
        if (!_background.Remove(item)) return;
        item.Lifetime.Cancel();
        try { await item.Connection.DisposeAsync(); }
        finally
        {
            item.Lifetime.Dispose();
            await item.Observation;
        }
    }

    private void RetainHostNotice(string notice)
    {
        HostNotice.Text = notice;
        HostNotice.Visibility = Visibility.Visible;
    }

    private void ShowHostFailure(Exception failure)
    {
        StatusText.Text = failure.Message;
        if (_background.Count != 0) RetainHostNotice(failure.Message);
    }

    private void RestoreRemainingHost()
    {
        if (_closing || _changingHost || _accountOwner?.IsCurrent != true ||
            _background.FirstOrDefault() is not { } next) return;
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            // Another action may have retired or replaced the host before
            // this callback. Never resume a different account or connection.
            if (!_closing && !_changingHost && _accountOwner.IsCurrent && _connectionLifetime is null &&
                _connection is null && !Sharing && _connectOperation is not { IsCompleted: false } &&
                ReferenceEquals(next, _background.FirstOrDefault()) && !next.Connection.Completion.IsCompleted &&
                !next.Lifetime.IsCancellationRequested)
                await ChangeHostAsync(next);
        }) && !_closing)
            StatusText.Text = _text("RemoteViewerDisconnected");
    }
}
