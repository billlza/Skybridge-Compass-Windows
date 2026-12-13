using System.Security.Cryptography;

namespace Skybridge.WinClient.Services.RemoteControl;

internal interface IRemoteDesktopViewer : IDisposable
{
    string? EndReason { get; }
    Task<RemoteControlAccess> Ready { get; }
    RemoteControlAccess? Access { get; }
    Task RunAsync(CancellationToken cancellationToken);
    Task SendInputAsync<T>(string type, T payload, RemoteControlAccess expectedAccess, CancellationToken cancellationToken);
}

internal sealed class RemotePictureHistory
{
    private bool _receivedSyncFrame;
    private ulong _lastSequence;
    private ulong _lastTimestamp;

    internal void Accept(RemoteH264ScreenFrame frame)
    {
        if (frame.Sequence <= _lastSequence || frame.TimestampMicroseconds < _lastTimestamp)
            throw new InvalidDataException("The ordered desktop stream moved backwards.");
        if (!_receivedSyncFrame && !frame.IsKeyFrame)
            throw new InvalidDataException("The desktop stream must begin with an H.264 decoder refresh frame.");
        if (frame.IsKeyFrame)
            _ = WindowsH264AccessUnit.Prepare(frame.Bytes, ReadOnlySpan<byte>.Empty, out _);
        _receivedSyncFrame = true;
        _lastSequence = frame.Sequence;
        _lastTimestamp = frame.TimestampMicroseconds;
    }
}

/// <summary>Viewer role on the existing authenticated remote-control channel.</summary>
internal sealed class RemoteControlViewerSession : IRemoteDesktopViewer
{
    // Match RemoteControlStartupTiming: identity (2s), host approval (45s), configuration (30s).
    internal static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(77);
    private readonly IProductHandshakeTransport _transport;
    private readonly RemoteControlSecureSession _secure;
    private readonly RemoteClipboardSession _clipboard;
    private readonly RemoteClipboardRequest? _request;
    private readonly Func<RemoteH264ScreenFrame, CancellationToken, Task> _receiveFrame;
    private readonly Action<RemoteControlAccess> _accessChanged;
    private readonly object _accessGate = new();
    private readonly TaskCompletionSource<RemoteControlAccess> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RemoteStreamConfiguration _configuration;
    private readonly DesktopAudioReceiver? _audio;
    private RemoteControlAccess? _access;
    private bool _acknowledged;
    private int? _terminationVersion;
    public string? EndReason { get; private set; }
    private readonly RemotePictureHistory _pictures = new();
    private ulong _lastClipboardBoundary;
    private int _running;
    private bool _stopped;
    private bool _disposed;

    private readonly RemoteStreamConfiguration _foreground;
    private readonly CancellationTokenSource _focusFailed = new();
    private FocusChange? _change;
    private bool _focused = true;

    private sealed class FocusChange(RemoteStreamConfiguration request, bool foreground)
    {
        internal readonly RemoteStreamConfiguration Request = request;
        internal readonly bool Foreground = foreground;
        internal readonly TaskCompletionSource Applied = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Confirmed;
    }

    // Use the original approved profile on every promotion. Unselected hosts
    // remain authenticated and send a bounded preview without an audio route.
    internal static RemoteStreamConfiguration FocusRequest(RemoteStreamConfiguration original, bool foreground)
    {
        var next = original with
        {
            StreamConfigurationTransaction = new(Guid.NewGuid()),
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d
        };
        return foreground ? next : next.BackgroundBudget();
    }

    internal async Task SetFocusedAsync(bool foreground, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FocusChange change;
        lock (_accessGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_acknowledged || _stopped || _access is null || _change is not null)
                throw new InvalidOperationException("A live, settled desktop is required to change focus.");
            if (foreground == _focused) return;
            _focused = false;
            _change = change = new(FocusRequest(_foreground, foreground), foreground);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            _clipboard.Suspend();
            if (!foreground && _audio is not null)
                await _audio.SetAudibleAsync(false, deadline.Token).ConfigureAwait(false);
            await SendControlAsync(RemoteControlWire.EncodeMessage("streamConfiguration", change.Request),
                deadline.Token).ConfigureAwait(false);
            // Promotion also waits for a fresh decoder refresh frame. A matching
            // grant alone is insufficient to route input to an old picture.
            await change.Applied.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            if (foreground && _audio is not null)
                await _audio.SetAudibleAsync(true, deadline.Token).ConfigureAwait(false);
            RemoteControlAccess current;
            lock (_accessGate)
            {
                if (_stopped || _disposed || _access is null || _change != change || !change.Confirmed)
                    throw new InvalidOperationException("The host ended the desktop during the focus change.");
                current = _access;
                _focused = foreground;
                _change = null;
            }
            if (foreground)
            {
                UpdateClipboard(current);
                _accessChanged(current);
            }
        }
        catch (Exception error)
        {
            // A partially applied transaction cannot be rolled back locally.
            // Retire just this connection, including its input and audio owners.
            Task stop;
            lock (_accessGate)
            {
                _focused = false;
                stop = _disposed ? Task.CompletedTask : _focusFailed.CancelAsync();
            }
            await stop.ConfigureAwait(false);
            if (error is OperationCanceledException && deadline.IsCancellationRequested && !token.IsCancellationRequested)
                throw new TimeoutException("The host did not complete the stream change in time.", error);
            throw;
        }
    }

    private async Task PresentFocusedFrameAsync(RemoteH264ScreenFrame frame, CancellationToken token)
    {
        FocusChange? change;
        lock (_accessGate)
        {
            change = _change;
            if (!_focused && change is not { Foreground: true, Confirmed: true }) return;
            if (change is not null && !change.Applied.Task.IsCompleted && !frame.IsKeyFrame)
                throw new InvalidDataException("The resumed desktop did not start with a decoder refresh frame.");
        }
        await _receiveFrame(frame, token).ConfigureAwait(false);
        change?.Applied.TrySetResult();
    }

    internal RemoteControlViewerSession(IProductHandshakeTransport transport, ProductSessionKeys keys,
        RemoteControlSecurityIdentity localIdentity, Func<RemoteH264ScreenFrame, CancellationToken, Task> receiveFrame,
        Action<RemoteControlAccess> accessChanged, RemoteClipboardRequest? clipboard = null,
        DesktopStreamPreferences? preferences = null, DesktopAudioRoute? audio = null)
    {
        ArgumentNullException.ThrowIfNull(localIdentity);
        localIdentity.Validate();
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _receiveFrame = receiveFrame ?? throw new ArgumentNullException(nameof(receiveFrame));
        _accessChanged = accessChanged ?? throw new ArgumentNullException(nameof(accessChanged));
        ArgumentNullException.ThrowIfNull(keys);
        _secure = new RemoteControlSecureSession(keys);
        _request = clipboard;
        _clipboard = new(transport, _secure, WithClipboardAuthority);
        _configuration = (preferences ?? DesktopStreamPreferences.Default).VideoRequest() with
        {
            ClipboardSyncEnabled = clipboard is not null,
            ScreenFrameTransport = "sbrf-v1",
            RemoteControlAccessVersion = RemoteControlAccess.CurrentVersion,
            SessionTerminationVersion = RemoteStreamTermination.CurrentVersion,
            RemoteControlSecurityIdentity = localIdentity
        };
        if (audio is not null)
        {
            try
            {
                _audio = new DesktopAudioReceiver(keys, audio.Local, audio.Peer, audio.Choice);
                _configuration = _audio.Attach(_configuration);
                _audio.ActivityChanged += () => AudioActivityChanged?.Invoke();
            }
            catch
            {
                _audio?.Dispose();
                _secure.Dispose();
                throw;
            }
        }
        _foreground = _configuration;
    }

    internal bool ReceivingAudio => _audio?.Receiving == true;
    internal event Action? AudioActivityChanged;
    public Task<RemoteControlAccess> Ready => _ready.Task;
    public RemoteControlAccess? Access { get { lock (_accessGate) return _acknowledged && _focused && !_stopped ? _access : null; } }

    private bool WithClipboardAuthority(Guid lease, Action? apply)
    {
        lock (_accessGate)
        {
            if (!_acknowledged || !_focused || _disposed || _stopped || _access is not { AllowsInput: true } access ||
                access.Lease != lease) return false;
            apply?.Invoke();
            return true;
        }
    }

    public Task RunAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Interlocked.Exchange(ref _running, 1) != 0) throw new InvalidOperationException("A viewer session can only be run once.");
        return RunAndJoinAsync(cancellationToken);
    }

    private async Task RunAndJoinAsync(CancellationToken cancellationToken)
    {
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _focusFailed.Token);
        cancellationToken = owner.Token;
        Task Control(CancellationToken token) => _clipboard.RunAsync(ReceiveAsync, token);
        try
        {
            if (_audio is null) await Control(cancellationToken).ConfigureAwait(false);
            else await _audio.RunAsync(Control, cancellationToken, error => _ready.TrySetException(error)).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _ready.TrySetException(error);
            throw;
        }
        finally
        {
            lock (_accessGate)
            {
                _access = null;
                Volatile.Write(ref _stopped, true);
                _change?.Applied.TrySetException(new IOException("Desktop closed during the stream change."));
            }
        }
    }

    private async Task ReceiveAsync(CancellationToken cancellationToken)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startup.CancelAfter(StartupTimeout);
        try
        {
            if (_request is not null) _clipboard.Request(_request);
            await SendControlAsync(RemoteControlWire.EncodeMessage("streamConfiguration", _configuration), startup.Token).ConfigureAwait(false);
            while (true)
            {
                var token = _acknowledged ? cancellationToken : startup.Token;
                var packet = await _transport.ReadAsync(token).ConfigureAwait(false);
                var opened = _secure.Open(packet.Span, [RemoteControlSecurePacketType.Control, RemoteControlSecurePacketType.Screen]);
                try
                {
                    if (opened.PacketType == RemoteControlSecurePacketType.Control)
                    {
                        var message = RemoteControlWire.Decode<RemoteControlMessage>(opened.Payload);
                        try
                        {
                            if (message.Type == "clipboard")
                                await ReceiveHostClipboardAsync(message, opened.Counter, token).ConfigureAwait(false);
                            else
                            {
                                if (message.InputControlLease.HasValue)
                                    throw new InvalidDataException("Host status messages cannot contain an input lease.");
                                if (message.Type == "sessionEnded")
                                {
                                    if (!_acknowledged || opened.Counter <= _lastClipboardBoundary)
                                        throw new InvalidDataException("Desktop termination arrived outside the acknowledged control stream.");
                                    var end = RemoteControlWire.Decode<RemoteStreamTermination>(message.Payload);
                                    end.Validate(_terminationVersion, _configuration.StreamConfigurationTransaction);
                                    lock (_accessGate)
                                    {
                                        _access = null;
                                        EndReason = end.Reason;
                                    }
                                    if (end.Reason == RemoteStreamTermination.CaptureFailed) throw new RemoteCaptureEndedException();
                                    return;
                                }
                                HandleControl(message);
                                _lastClipboardBoundary = Math.Max(_lastClipboardBoundary, opened.Counter);
                            }
                        }
                        finally { CryptographicOperations.ZeroMemory(message.Payload); }
                    }
                    else
                    {
                        if (!_acknowledged) throw new InvalidDataException("The host sent video before approving the requested stream.");
                        var frame = RemoteControlWire.DecodeH264Frame(opened.Payload);
                        _pictures.Accept(frame);
                        // The live media adapter owns bounded, keyframe-aware buffering.
                        // It must keep slow decoding from holding up host control messages.
                        await PresentFocusedFrameAsync(frame, cancellationToken).ConfigureAwait(false);
                    }
                }
                finally { CryptographicOperations.ZeroMemory(opened.Payload); }
            }
        }
        catch (OperationCanceledException error) when (startup.IsCancellationRequested && !cancellationToken.IsCancellationRequested && !_acknowledged)
        {
            var timeout = new TimeoutException("The host did not finish approval and stream preparation within 77 seconds.", error);
            _ready.TrySetException(timeout);
            throw timeout;
        }
        catch (Exception failure)
        {
            _ready.TrySetException(failure);
            throw;
        }
    }

    private Task ReceiveHostClipboardAsync(RemoteControlMessage message, ulong counter, CancellationToken token)
    {
        // Mac's authenticated host sends a control notification without an input
        // lease. Only controllers sending to a host must supply that field. Bind
        // host notifications to the local, acknowledged grant and to a control
        // counter newer than the last grant or delivery, including after handoff.
        if (counter <= _lastClipboardBoundary || Access is not { AllowsInput: true, Lease: { } lease } ||
            (message.InputControlLease is { } claimed && claimed != lease)) return Task.CompletedTask;
        _lastClipboardBoundary = counter;
        return _clipboard.ReceiveAsync(message.Payload, lease, token);
    }

    private void HandleControl(RemoteControlMessage message)
    {
        switch (message.Type)
        {
            case "streamConfigurationAck":
                var acknowledgement = RemoteControlWire.Decode<RemoteStreamAcknowledgement>(message.Payload);
                FocusChange? pending;
                lock (_accessGate) pending = _change;
                var expected = pending?.Request ?? _configuration;
                if (acknowledgement.Transaction != expected.StreamConfigurationTransaction ||
                    acknowledgement.StreamRefreshToken is not null || acknowledgement.ScreenFrameTransport != "sbrf-v1" ||
                    acknowledgement.AudioEndpointPresent != (expected.MediaAudioEndpoint is not null) || acknowledgement.FramePresentationAckVersion is not null ||
                    acknowledgement.KeyboardCodeNamespace is not null ||
                    !double.IsFinite(acknowledgement.AcceptedAt) || acknowledgement.AcceptedAt <= 0 ||
                    acknowledgement.ControlAccess is null ||
                    (acknowledgement.SessionTerminationVersion.HasValue &&
                        acknowledgement.SessionTerminationVersion != _configuration.SessionTerminationVersion) ||
                    (_acknowledged && _terminationVersion != acknowledgement.SessionTerminationVersion))
                    throw new InvalidDataException("The host acknowledgement does not match this viewer's stream transaction and capabilities.");
                ApplyAccess(acknowledgement.ControlAccess);
                if (pending is not null)
                {
                    lock (_accessGate)
                    {
                        if (_change != pending || pending.Confirmed)
                            throw new InvalidDataException("The stream change was already retired.");
                        _configuration = pending.Request;
                        pending.Confirmed = true;
                    }
                    if (!pending.Foreground) pending.Applied.TrySetResult();
                    break;
                }
                if (!_acknowledged)
                {
                    _audio?.Activate();
                    _terminationVersion = acknowledgement.SessionTerminationVersion;
                    lock (_accessGate) _acknowledged = true;
                    UpdateClipboard(acknowledgement.ControlAccess);
                    _accessChanged(acknowledgement.ControlAccess);
                    _ready.TrySetResult(acknowledgement.ControlAccess);
                }
                break;
            case "controlAccess":
                ApplyAccess(RemoteControlWire.Decode<RemoteControlAccess>(message.Payload));
                break;
            case "streamConfigurationRejected":
                var rejection = RemoteControlWire.Decode<RemoteStreamRejection>(message.Payload);
                RemoteStreamTransaction transaction;
                lock (_accessGate) transaction = (_change?.Request ?? _configuration).StreamConfigurationTransaction;
                if (rejection.Transaction != transaction)
                    throw new InvalidDataException("The host rejected an unknown stream transaction.");
                throw new InvalidOperationException($"The host rejected remote viewing ({rejection.Code}): {rejection.Message}");
            default:
                throw new InvalidDataException($"Unsupported host control message: {message.Type}.");
        }
    }

    private void ApplyAccess(RemoteControlAccess access)
    {
        access.Validate();
        lock (_accessGate)
        {
            if (_access is { } previous && (access.Revision < previous.Revision ||
                (access.Revision == previous.Revision && access != previous)))
                throw new InvalidDataException("The host changed or replayed an earlier input grant.");
            if (access == _access) return;
            _access = access;
        }
        if (Access is null) return;
        UpdateClipboard(access);
        _accessChanged(access);
    }

    private void UpdateClipboard(RemoteControlAccess access)
    {
        if (access is { AllowsInput: true, Lease: { } lease }) _clipboard.Activate(lease);
        else _clipboard.Suspend();
    }

    public Task SendInputAsync<T>(string type, T payload, RemoteControlAccess expectedAccess, CancellationToken cancellationToken)
    {
        if (type is not ("mouseEvent" or "keyboardEvent")) throw new ArgumentOutOfRangeException(nameof(type));
        ReadOnlyMemory<byte> Prepare()
        {
            lock (_accessGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_focused || _stopped || !_acknowledged || _access != expectedAccess || !expectedAccess.AllowsInput)
                    throw new RemoteControlViewerInputAuthorityChangedException();
                var bytes = RemoteControlWire.EncodeMessage(type, payload, expectedAccess.Lease);
                try { return _secure.Seal(bytes, RemoteControlSecurePacketType.Control); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
        }
        // An input request may have waited behind an image transfer. Recheck
        // the exact grant when the sole TCP writer can commit this event.
        return _transport is TcpProductControlTransport tcp
            ? tcp.SendAdmittedAsync(Prepare, cancellationToken)
            : _transport.SendAsync(Prepare(), cancellationToken);
    }

    private async Task SendControlAsync(byte[] plaintext, CancellationToken cancellationToken)
    {
        try
        {
            var packet = _secure.Seal(plaintext, RemoteControlSecurePacketType.Control);
            await _transport.SendAsync(packet, cancellationToken).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public void Dispose()
    {
        lock (_accessGate)
        {
            if (_disposed) return;
            if (Volatile.Read(ref _running) != 0 && !Volatile.Read(ref _stopped))
                throw new InvalidOperationException("Cancel and await the viewer receive loop before retiring its session keys.");
            _disposed = true;
            _access = null;
            _focusFailed.Dispose();
            _secure.Dispose();
            _audio?.Dispose();
        }
    }
}

// Track the physical press order, including pointer buttons. Autorepeat
// must not add another release or change the order of existing modifiers.
internal sealed class DesktopHeldInput
{
    internal readonly record struct Release(ushort? Key, string? Button);
    private readonly List<Release> _held = [];

    internal bool Key(ushort code, bool down) => Update(new(code, null), down);
    internal void Pointer(string type)
    {
        if (type is "leftMouseDown" or "leftMouseUp") Update(new(null, "leftMouseUp"), type == "leftMouseDown");
        if (type is "rightMouseDown" or "rightMouseUp") Update(new(null, "rightMouseUp"), type == "rightMouseDown");
    }

    private bool Update(Release release, bool pressed)
    {
        if (!pressed) return _held.Remove(release);
        if (_held.Contains(release)) return false;
        _held.Add(release);
        return true;
    }

    internal Release[] TakeReleases()
    {
        _held.Reverse();
        var releases = _held.ToArray();
        Clear();
        return releases;
    }

    internal void Clear() => _held.Clear();
}

internal sealed class RemoteControlViewerInputAuthorityChangedException : InvalidOperationException
{
    internal RemoteControlViewerInputAuthorityChangedException() : base("The host changed input ownership before this event could be sent.") { }
}
