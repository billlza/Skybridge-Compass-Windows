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
    private readonly RemoteStreamConfiguration _configuration;
    private RemoteControlAccess? _access;
    private bool _acknowledged;
    private int? _terminationVersion;
    public string? EndReason { get; private set; }
    private readonly RemotePictureHistory _pictures = new();
    private ulong _lastClipboardBoundary;
    private int _running;
    private bool _stopped;
    private bool _disposed;

    internal RemoteControlViewerSession(IProductHandshakeTransport transport, ProductSessionKeys keys,
        RemoteControlSecurityIdentity localIdentity, Func<RemoteH264ScreenFrame, CancellationToken, Task> receiveFrame,
        Action<RemoteControlAccess> accessChanged, RemoteClipboardRequest? clipboard = null)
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
        _configuration = new RemoteStreamConfiguration
        {
            Width = 1280, Height = 720, TargetFrameRate = 30, KeyFrameInterval = 30,
            PreferredCodec = "h264", SupportedVideoFormats = ["h264"], LowLatencyMode = true,
            EnableHardwareAcceleration = true, EnableAppleSiliconOptimization = true, ClipboardSyncEnabled = clipboard is not null,
            // MediaPlayer presents complete decoded frames, so the host must not enable its optional damage-report channel.
            DamageTrackingEnabled = false,
            SeparateCursorChannelEnabled = false, InteractionOverlayChannelEnabled = false,
            ScreenFrameTransport = "sbrf-v1", AudioRedirectionEnabled = false, AudioTransport = "disabled",
            RemoteControlAccessVersion = RemoteControlAccess.CurrentVersion,
            SessionTerminationVersion = RemoteStreamTermination.CurrentVersion,
            RemoteControlSecurityIdentity = localIdentity,
            StreamConfigurationTransaction = new(Guid.NewGuid()), SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d
        };
    }

    public Task<RemoteControlAccess> Ready => _ready.Task;
    public RemoteControlAccess? Access { get { lock (_accessGate) return _acknowledged && !_stopped ? _access : null; } }

    private bool WithClipboardAuthority(Guid lease, Action? apply)
    {
        lock (_accessGate)
        {
            if (!_acknowledged || _disposed || _stopped || _access is not { AllowsInput: true } access ||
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
        try { await _clipboard.RunAsync(ReceiveAsync, cancellationToken).ConfigureAwait(false); }
        finally
        {
            lock (_accessGate)
            {
                _access = null;
                Volatile.Write(ref _stopped, true);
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
                        await _receiveFrame(frame, cancellationToken).ConfigureAwait(false);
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
                if (acknowledgement.Transaction != _configuration.StreamConfigurationTransaction ||
                    acknowledgement.StreamRefreshToken is not null || acknowledgement.ScreenFrameTransport != "sbrf-v1" ||
                    acknowledgement.AudioEndpointPresent || acknowledgement.FramePresentationAckVersion is not null ||
                    acknowledgement.KeyboardCodeNamespace is not null ||
                    !double.IsFinite(acknowledgement.AcceptedAt) || acknowledgement.AcceptedAt <= 0 ||
                    acknowledgement.ControlAccess is null ||
                    (acknowledgement.SessionTerminationVersion.HasValue &&
                        acknowledgement.SessionTerminationVersion != _configuration.SessionTerminationVersion) ||
                    (_acknowledged && _terminationVersion != acknowledgement.SessionTerminationVersion))
                    throw new InvalidDataException("The host acknowledgement does not match this viewer's stream transaction and capabilities.");
                ApplyAccess(acknowledgement.ControlAccess);
                if (!_acknowledged)
                {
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
                if (rejection.Transaction != _configuration.StreamConfigurationTransaction)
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
        if (!_acknowledged) return;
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
                if (_stopped || !_acknowledged || _access != expectedAccess || !expectedAccess.AllowsInput)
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
            _secure.Dispose();
        }
    }
}

internal sealed class RemoteControlViewerInputAuthorityChangedException : InvalidOperationException
{
    internal RemoteControlViewerInputAuthorityChangedException() : base("The host changed input ownership before this event could be sent.") { }
}
