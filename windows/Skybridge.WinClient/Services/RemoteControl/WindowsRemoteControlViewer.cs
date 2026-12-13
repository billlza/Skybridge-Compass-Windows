using System.Net;
using System.Net.Sockets;
using Windows.Media.Playback;

namespace Skybridge.WinClient.Services.RemoteControl;

internal sealed record RemoteControlViewerOutcome(Exception? Failure, IReadOnlyList<Exception> CleanupFailures, string? EndReason);

/// <summary>Owns one authenticated desktop subscription and its Windows media source.</summary>
internal sealed class WindowsRemoteControlViewer : IAsyncDisposable
{
    private readonly TcpProductControlTransport? _transport;
    private WindowsRemoteVideoPlayer _video;
    private readonly TaskCompletionSource<Exception> _videoFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal DesktopStreamPreferences Preferences { get; }
    internal bool ReceivesAudio { get; }
    internal bool ReceivingAudio => _session is RemoteControlViewerSession { ReceivingAudio: true }
        or WebRtcDesktopViewer { ReceivingAudio: true };
    internal event Action? AudioActivityChanged;
    private readonly IRemoteDesktopViewer _session;
    private readonly CancellationTokenSource _lifetime;
    private readonly object _lifetimeGate = new();
    private bool _lifetimeDisposed;

    private WindowsRemoteControlViewer(TcpProductControlTransport transport, ProductSessionKeys keys,
        RemoteControlSecurityIdentity localIdentity, RemoteClipboardRequest? clipboard, DesktopStreamPreferences preferences,
        DesktopAudioRoute? audio, CancellationToken cancellationToken, CancellationToken retirement)
    {
        ReceivesAudio = audio is not null;
        Preferences = preferences;
        _video = new(preferences.FramesPerSecond, _videoFailure);
        _transport = transport;
        SharesClipboard = clipboard is not null;
        var direct = new RemoteControlViewerSession(transport, keys, localIdentity,
            (frame, token) => Volatile.Read(ref _video).ReceiveAsync(frame, token),
            access => AccessChanged?.Invoke(access), clipboard, preferences, audio);
        direct.AudioActivityChanged += () => AudioActivityChanged?.Invoke();
        _session = direct;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, retirement);
        Completion = ObserveAsync(_session.RunAsync(_lifetime.Token));
    }

    internal WindowsRemoteControlViewer(WebRtcDesktopLink link, RemoteControlViewerAccount account,
        RemoteClipboardRequest? clipboard, DesktopStreamPreferences preferences, DesktopAudioChoice? sound, CancellationToken token)
    {
        try
        {
            Preferences = preferences;
            _video = new(preferences.FramesPerSecond, _videoFailure);
            var identity = new RemoteControlSecurityIdentity(account.AccountDisplayName, account.NebulaId,
                link.Local.DeviceId, link.Local.DeviceName);
            ReceivesAudio = sound is not null;
            var room = new WebRtcDesktopViewer(link, identity, _video.ReceiveAsync,
                access => AccessChanged?.Invoke(access), clipboard, preferences, sound);
            room.AudioActivityChanged += () => AudioActivityChanged?.Invoke();
            _session = room;
            SharesClipboard = clipboard is not null;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, link.RoomClosed);
            Completion = ObserveAsync(_session.RunAsync(_lifetime.Token));
        }
        catch { link.Dispose(); throw; }
    }

    internal bool CanSendKey(ushort key) => _transport is not null || WebRtcDesktopWire.SupportsKey(key);
    internal bool SharesClipboard { get; }
    internal event Action<RemoteControlAccess>? AccessChanged;
    internal RemoteControlAccess? Access => _session.Access;
    internal Task<MediaPlayer> Player => _video.Available;
    internal Task<RemoteControlAccess> Ready => _session.Ready;
    internal (int Width, int Height) VideoDimensions => _video.Dimensions;
    internal Task<RemoteControlViewerOutcome> Completion { get; }

    internal static async Task<WindowsRemoteControlViewer> ConnectAsync(ProductPeerAuthentication authentication, RemoteClipboardRequest? clipboard,
        DesktopStreamPreferences preferences, DesktopAudioChoice? sound, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authentication);
        using var authority = authentication;
        var endpoint = authority.Endpoint;
        if (endpoint.Service != SkyBridgeProtocolConstants.RemoteDesktopDnsSdService || string.IsNullOrWhiteSpace(endpoint.HostName) || endpoint.Port == 0)
            throw new InvalidDataException("Remote viewing requires a resolved remote-desktop service endpoint.");
        using var connectDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, authority.Retirement);
        connectDeadline.CancelAfter(preferences.ConnectionTimeout);
        var client = new TcpClient();
        TcpProductControlTransport? transport = null;
        try
        {
            client.ReceiveBufferSize = preferences.SocketBufferBytes;
            try { await client.ConnectAsync(endpoint.HostName, endpoint.Port, connectDeadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException failure) when (connectDeadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            { throw new TimeoutException($"The selected host did not accept a TCP connection within {preferences.ConnectionTimeout.TotalSeconds:F0} seconds.", failure); }
            transport = new(client, RemoteControlWire.MaximumOutboundFrameBytes, RemoteControlWire.MaximumOutboundFrameBytes);
            using var authenticated = await new ProductHandshakeCore(authority.Crypto).StartInitiatorAsync(transport, authority.Peer, cancellationToken).ConfigureAwait(false);
            DesktopAudioRoute? audio = null;
            if (sound is not null)
            {
                if (client.Client.LocalEndPoint is not IPEndPoint local || client.Client.RemoteEndPoint is not IPEndPoint host)
                    throw new IOException("The authenticated desktop connection has no direct audio path.");
                audio = new(local.Address, host.Address, sound);
            }
            var viewer = new WindowsRemoteControlViewer(transport, authenticated.Keys, authority.LocalIdentity, clipboard,
                preferences, audio, cancellationToken, authority.Retirement);
            transport = null;
            return viewer;
        }
        catch (Exception failure)
        {
            if (transport is not null)
            {
                try { await transport.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup) { throw new AggregateException("Viewer connection and carrier cleanup failed.", failure, cleanup); }
            }
            else { client.Dispose(); }
            throw;
        }
    }

    // The presentation owner detaches the old player before calling this.
    // The session acknowledges every change and fences all old video first.
    internal async Task SetFocusedAsync(bool focused, CancellationToken token)
    {
        if (_session is not RemoteControlViewerSession direct)
            throw new InvalidOperationException("Only a paired LAN desktop supports background viewing.");
        await direct.SetFocusedAsync(focused, token);
        if (focused) return;
        var old = Interlocked.Exchange(ref _video, new(Preferences.FramesPerSecond, _videoFailure));
        await old.DisposeAsync();
    }

    internal Task SendInputAsync<T>(string type, T payload, RemoteControlAccess access, CancellationToken cancellationToken) =>
        _session.SendInputAsync(type, payload, access, cancellationToken);

    private async Task<RemoteControlViewerOutcome> ObserveAsync(Task receiver)
    {
        Exception? failure = null;
        var cleanupFailures = new List<Exception>();
        try
        {
            if (await Task.WhenAny(receiver, _videoFailure.Task).ConfigureAwait(false) == _videoFailure.Task)
                throw await _videoFailure.Task.ConfigureAwait(false);
            await receiver.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) { failure = error; }
        try { RequestStop(); } catch (Exception error) { cleanupFailures.Add(error); }
        try { _transport?.Close(); } catch (Exception error) { cleanupFailures.Add(error); }
        try { await receiver.ConfigureAwait(false); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!ReferenceEquals(error, failure))
                failure = failure is null ? error : new AggregateException("Video playback and its carrier both failed.", failure, error);
        }
        try { _session.Dispose(); } catch (Exception error) { cleanupFailures.Add(error); }
        try { if (_transport is not null) await _transport.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { cleanupFailures.Add(error); }
        lock (_lifetimeGate) { _lifetime.Dispose(); _lifetimeDisposed = true; }
        return new(failure, cleanupFailures, _session.EndReason);
    }

    public async ValueTask DisposeAsync()
    {
        // Cancellation and TCP close are idempotent; every caller joins the same cleanup result.
        var failures = new List<Exception>();
        try { RequestStop(); } catch (Exception error) { failures.Add(error); }
        try { _transport?.Close(); } catch (Exception error) { failures.Add(error); }
        var outcome = await Completion.ConfigureAwait(false);
        failures.AddRange(outcome.CleanupFailures);
        // The presentation owner detaches MediaPlayerElement before retiring this player.
        try { await _video.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
        if (failures.Count > 0)
            throw new AggregateException("Viewer resources could not be fully released.", failures);
    }

    private void RequestStop()
    {
        lock (_lifetimeGate) { if (!_lifetimeDisposed) _lifetime.Cancel(); }
    }
}
