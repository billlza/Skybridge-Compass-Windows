using System.Runtime.ExceptionServices;
using System.Security.Cryptography;

namespace Skybridge.WinClient.Services.RemoteControl;

/// Both WebRTC roles hold the exact room, one stream transaction, and a
/// separately authorized clipboard. Ending a stream keeps the room usable.
internal abstract class WebRtcDesktopSession : IDisposable
{
    protected readonly WebRtcDesktopLink Link;
    protected readonly RemoteClipboardSession Clipboard;
    protected readonly object Gate = new();
    private readonly TaskCompletionSource<RemoteControlAccess> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RemoteControlAccess? _access;
    private CancellationToken _active;
    private int _started;
    private bool _disposed;
    protected bool SentOrReceivedConfiguration;
    protected bool PeerStopped;

    protected WebRtcDesktopSession(WebRtcDesktopLink link)
    {
        Link = link;
        Clipboard = new RemoteClipboardSession(link, WithAuthority);
    }

    public Task<RemoteControlAccess> Ready => _ready.Task;
    public RemoteControlAccess? Access
    {
        get { lock (Gate) return Current ? _access : null; }
    }
    public string? EndReason { get; private set; }
    private bool Current => !_disposed && !Link.RoomClosed.IsCancellationRequested && !_active.IsCancellationRequested;

    private bool WithAuthority(Guid lease, Action? apply)
    {
        lock (Gate)
        {
            if (!Current || _access is not { AllowsInput: true } access || access.Lease != lease) return false;
            Link.RequireCurrent();
            apply?.Invoke();
            return true;
        }
    }

    protected void Commit(RemoteControlAccess access, bool shareClipboard)
    {
        access.Validate();
        Link.RequireCurrent();
        lock (Gate)
        {
            _active.ThrowIfCancellationRequested();
            if (!Current || _access is not null) throw new InvalidOperationException("This desktop is not awaiting a grant.");
            _access = access;
        }
        if (shareClipboard && access is { AllowsInput: true, Lease: { } lease }) Clipboard.Activate(lease);
        _ready.SetResult(access);
    }

    protected async Task PasteAsync(byte[] body, CancellationToken token)
    {
        if (Access is not { AllowsInput: true, Lease: { } lease } || !Clipboard.Active)
            throw new InvalidDataException("The room has no authorized clipboard.");
        await Clipboard.ReceiveAsync(body, lease, token).ConfigureAwait(false);
    }

    protected bool TryStop(RemoteControlMessage message, RemoteStreamTransaction active)
    {
        if (message.Type != "streamConfiguration") return false;
        var config = RemoteControlWire.Decode<RemoteStreamConfiguration>(message.Payload);
        WebRtcDesktopWire.Validate(config, Link.Peer.DeviceId);
        if (!config.IsStop) return false;
        if (config.StreamConfigurationTransaction == active)
            throw new InvalidDataException("A screen stop must use a new transaction.");
        PeerStopped = true;
        EndReason = RemoteStreamTermination.UserStopped;
        return true;
    }

    protected void ReportStartupFailure(Exception error) => _ready.TrySetException(error);
    protected abstract Task ExchangeAsync(CancellationToken token);

    protected void Revoke()
    {
        lock (Gate) _access = null;
        Clipboard.Suspend();
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("A desktop session cannot be reused.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Link.RoomClosed);
        Exception? failure = null;
        try
        {
            await Clipboard.RunAsync(async ct =>
            {
                lock (Gate) _active = ct;
                await ExchangeAsync(ct).ConfigureAwait(false);
            }, lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception error) { failure = error; }
        finally
        {
            Revoke();
            if (failure is OperationCanceledException && lifetime.IsCancellationRequested)
                _ready.TrySetCanceled(lifetime.Token);
            else if (failure is not null)
                _ready.TrySetException(failure);
            else if (!_ready.Task.IsCompleted)
                _ready.TrySetException(new InvalidOperationException("The other device did not approve the screen request."));
        }
        if (SentOrReceivedConfiguration && !PeerStopped && !Link.RoomClosed.IsCancellationRequested)
        {
            try
            {
                await Link.StopScreenAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (Link.RoomClosed.IsCancellationRequested) { }
            catch (Exception delivery)
            {
                if (failure is not null)
                    throw new AggregateException("The desktop and its stop notification both failed.", failure, delivery);
                throw;
            }
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    public void Dispose()
    {
        lock (Gate) _disposed = true;
        Revoke();
        Link.Dispose();
    }
}

internal sealed class WebRtcDesktopViewer : WebRtcDesktopSession, IRemoteDesktopViewer
{
    private readonly Func<RemoteH264ScreenFrame, CancellationToken, Task> _receive;
    private readonly Action<RemoteControlAccess> _changed;
    private readonly RemoteClipboardRequest? _clipboard;
    private RemoteStreamConfiguration _config;
    private readonly DesktopAudioChoice? _sound;
    private DesktopAudioReceiver? _receiver;
    internal bool ReceivingAudio => Volatile.Read(ref _receiver)?.Receiving == true;
    internal event Action? AudioActivityChanged;
    private readonly RemotePictureHistory _order = new();
    private (int Width, int Height) _size;

    internal WebRtcDesktopViewer(WebRtcDesktopLink link, RemoteControlSecurityIdentity identity,
        Func<RemoteH264ScreenFrame, CancellationToken, Task> receive, Action<RemoteControlAccess> changed,
        RemoteClipboardRequest? clipboard, DesktopStreamPreferences? preferences = null,
        DesktopAudioChoice? sound = null) : base(link)
    {
        if (identity.DeviceId != link.Local.DeviceId) throw new InvalidDataException("The viewer no longer owns this WebRTC session.");
        _receive = receive;
        _changed = changed;
        _clipboard = clipboard;
        _sound = sound;
        _config = WebRtcDesktopWire.Request(identity, clipboard is not null, preferences);
    }

    protected override async Task ExchangeAsync(CancellationToken token)
    {
        if (_sound is null)
        {
            await ViewAsync(token).ConfigureAwait(false);
            return;
        }
        _sound.Permission.ThrowIfCancellationRequested();
        using var relay = Link.OpenAudio(Guid.NewGuid().ToString("D").ToUpperInvariant(), sending: false);
        if (_sound.Permission != relay.Permission)
            throw new InvalidOperationException("The selected output belongs to a retired desktop audio permission.");
        await relay.RunAsync(async active =>
        {
            using var output = new DesktopAudioReceiver(relay, _sound);
            _config = output.Attach(_config);
            output.ActivityChanged += () => AudioActivityChanged?.Invoke();
            Volatile.Write(ref _receiver, output);
            try { await output.RunAsync(ViewAsync, active, ReportStartupFailure).ConfigureAwait(false); }
            finally { Volatile.Write(ref _receiver, null); }
        }, token).ConfigureAwait(false);
    }

    private async Task ViewAsync(CancellationToken token)
    {
        if (_clipboard is not null) Clipboard.Request(_clipboard);
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(token);
        setup.CancelAfter(RemoteControlViewerSession.StartupTimeout);
        RemoteStreamAcknowledgement? approved = null;
        bool hasPicture = false;
        try
        {
            await Link.SendControlAsync("streamConfiguration", _config, setup.Token).ConfigureAwait(false);
            SentOrReceivedConfiguration = true;
            while (true)
            {
                using var packet = await Link.ReadAsync(hasPicture ? token : setup.Token).ConfigureAwait(false);
                if (packet.Type == WebRtcAppSecurePacketType.RemoteDesktop)
                {
                    if (approved is null) throw new InvalidDataException("Video preceded approval of the WebRTC desktop.");
                    var picture = WebRtcDesktopWire.DecodePicture(packet);
                    _order.Accept(picture);
                    lock (Gate) _size = (picture.Width, picture.Height);
                    await _receive(picture, hasPicture ? token : setup.Token).ConfigureAwait(false);
                    if (!hasPicture) setup.CancelAfter(Timeout.InfiniteTimeSpan);
                    hasPicture = true;
                    continue;
                }
                var message = WebRtcDesktopWire.DecodeMessage(packet);
                try
                {
                    if (TryStop(message, _config.StreamConfigurationTransaction)) return;
                    if (message.Type == "clipboard")
                    {
                        await PasteAsync(message.Payload, token).ConfigureAwait(false);
                        continue;
                    }
                    if (message.Type != "streamConfigurationAck")
                        throw new InvalidDataException("Unexpected WebRTC host operation.");
                    var ack = RemoteControlWire.Decode<RemoteStreamAcknowledgement>(message.Payload);
                    var access = WebRtcDesktopWire.ValidateReceipt(_config, ack);
                    if (approved is not null)
                    {
                        if (ack != approved) throw new InvalidDataException("The approved screen grant changed without a new request.");
                        continue;
                    }
                    approved = ack;
                    _receiver?.Activate();
                    Commit(access, _clipboard is not null);
                    _changed(access);
                    setup.CancelAfter(TimeSpan.FromSeconds(15));
                }
                finally { CryptographicOperations.ZeroMemory(message.Payload); }
            }
        }
        catch (OperationCanceledException error) when (setup.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException(approved is null ? "The screen request expired." : "No complete WebRTC picture arrived.", error);
        }
    }

    public Task SendInputAsync<T>(string type, T payload, RemoteControlAccess expectedAccess, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        (int Width, int Height) size;
        lock (Gate) size = _size;
        void Validate()
        {
            lock (Gate)
            {
                if (Access != expectedAccess || expectedAccess is not { AllowsInput: true } || _size != size || size.Width < 2)
                    throw new RemoteControlViewerInputAuthorityChangedException();
            }
        }
        Validate();
        return (type, payload) switch
        {
            ("mouseEvent", RemotePointerEvent pointer) => Link.SendControlAsync(type,
                WebRtcDesktopWire.Normalize(pointer, size.Width, size.Height), cancellationToken, Validate),
            ("keyboardEvent", RemoteKeyEvent key) => Link.SendControlAsync(type, WebRtcDesktopWire.ToWire(key), cancellationToken, Validate),
            _ => throw new InvalidDataException("Unsupported WebRTC input operation.")
        };
    }
}
