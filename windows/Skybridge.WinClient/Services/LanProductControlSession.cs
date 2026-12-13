using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Skybridge.WinClient.Services;

internal sealed record LanFileRecipient(Guid RouteGeneration, string DeviceId, string SignerFingerprint,
    ushort Port, string DisplayName, bool SupportsResume = false, bool SupportsApproval = false, bool IsUsb = false);

internal sealed class FileServiceUnavailableException(Exception cause)
    : IOException("The authenticated peer did not offer a file service.", cause);

/// <summary>One authenticated compatible-LAN control session shared by native feature operations.</summary>
internal sealed partial class LanProductControlSession : IAsyncDisposable
{
    private readonly TcpProductControlTransport _transport;
    private readonly ProductSessionKeys _keys;
    private readonly WebRtcAppSecureSessionKeys _appKeys;
    private readonly ProductHandshakePeerContext _peer;
    private readonly LanProductIdentity _localIdentity;
    private readonly byte[] _initiatorExtensions;
    // Incoming TCP identifies its actual remote address, not a discovered listening
    // endpoint. It cannot authorize a selected outbound file route by implication.
    private readonly DiscoveryPeerEndpoint? _controlEndpoint;
    private readonly CancellationTokenSource _lifetime;
    private readonly Audio.LanAudioReceiver _audio;
    private readonly TaskCompletionSource _admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _initialFileOffer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _readyForHeartbeat = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _stateGate = new();
    private readonly ulong _admissionPing = BinaryPrimitives.ReadUInt64BigEndian(RandomNumberGenerator.GetBytes(8));
    private readonly Task _receiver;
    private readonly Task _heartbeat;
    private readonly Task<Exception?> _completion;
    private readonly SemaphoreSlim _disposal = new(1, 1);
    private int _disposed;
    private int _admissionStarted;
    private bool _ready;
    private bool _transportInterrupted;
    internal bool TransportInterrupted => Volatile.Read(ref _transportInterrupted);
    private bool _receivedAdmissionPong;
    private LanProductIdentity? _remoteIdentity;
    private Guid _fileRouteGeneration = Guid.NewGuid();
    private CancellationTokenSource _fileRouteLifetime = new();
    private long _unavailableAudioFrames;
    private long _audioQueueOverflows;
    private volatile bool _captureReceiverEnabled;
    private volatile bool _originalFileReceiverEnabled;
    private volatile bool _flacFileReceiverEnabled;
    private volatile bool _alacFileReceiverEnabled;
    private volatile bool _fileProgressReporter;
    internal bool CanReportFileOutputProgress => _fileProgressReporter && _originalFileReceiverEnabled &&
        IsReady && (!IsUsb || SupportsUsbAudioReturn) &&
        Volatile.Read(ref _remoteIdentity)?.Capabilities?.Contains(
            Audio.AudioStreamingWire.FileOutputProgressReceiveCapability, StringComparer.Ordinal) == true;

    internal bool StartFileOutput(Audio.ILanAudioStreamInbox inbox, long frames) =>
        _audio.StartFileOutput(inbox, frames);
    internal const string CaptureReceiveCapability = "audio_capture_receive_v1";
    internal const string UsbFileSendCapability = "audio_file_usb_return_send_v1";
    internal const string UsbFileReceiveCapability = "audio_file_usb_return_receive_v1";
    internal const string OriginalFileReceiveCapability = "audio_file_receive_v1";
    internal const string AlacFileReceiveCapability = "audio_alac_file_receive_v1";
    internal const string FlacFileReceiveCapability = "audio_flac_file_receive_v1";
    internal ushort? LocalFileTransferPort => _localIdentity.FileTransferPort;

    internal LanProductControlSession(TcpProductControlTransport transport, ProductSessionKeys keys,
        ProductHandshakePeerContext peer, LanProductIdentity localIdentity, DiscoveryPeerEndpoint? controlEndpoint,
        IPAddress? remoteAddress, CancellationToken cancellationToken,
        ProductHandshakeProtocolIdentity localHandshakeIdentity, ProductHandshakeProtocolIdentity peerHandshakeIdentity,
        ReadOnlyMemory<byte> initiatorExtensions, IUsbSessionLink? cable = null,
        ushort negotiatedSuite = WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65, CancellationToken retirement = default)
    {
        ArgumentNullException.ThrowIfNull(localHandshakeIdentity);
        ArgumentNullException.ThrowIfNull(peerHandshakeIdentity);
        if (peerHandshakeIdentity.Fingerprint != peer.PeerPublicKeyFingerprint)
            throw new InvalidDataException("LAN handshake identity differs from the selected peer.");
        LanProductControlMessages.ValidateLocalIdentity(localIdentity, localHandshakeIdentity);
        LocalHandshakeIdentity = localHandshakeIdentity;
        PeerHandshakeIdentity = peerHandshakeIdentity;
        _initiatorExtensions = initiatorExtensions.ToArray();
        _transport = transport;
        _keys = keys.Clone();
        _appKeys = WebRtcProductHandshakeSessionKeys.ToWebRtcKeys(keys);
        _peer = peer;
        _localIdentity = localIdentity;
        _controlEndpoint = controlEndpoint;
        if ((remoteAddress is null) != (cable is not null) || (cable is not null && controlEndpoint is not null))
            throw new InvalidDataException("The authenticated session must have exactly one physical route.");
        _cable = cable;
        NegotiatedSuite = negotiatedSuite;
        RemoteAddress = remoteAddress;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, retirement);
        Lifetime = _lifetime.Token;
        _audio = new(() => IsReady, Lifetime);
        _receiver = ReceiveAsync();
        _heartbeat = HeartbeatAsync();
        _messageReceiver = ConsumeMessagesAsync();
        _messageDelivery = DeliverMessagesAsync();
        _completion = ObserveAsync();
    }

    internal Task<Exception?> Completion => _completion;
    internal CancellationToken Lifetime { get; }
    private readonly IUsbSessionLink? _cable;
    internal bool IsUsb => _cable is not null;
    internal ushort NegotiatedSuite { get; }
    // Only the committed, signer-bound identity can grant this role. A
    // heartbeat, nearby advertisement or an Android MAIN stream cannot.
    internal bool SupportsUsbAudioReturn => IsReady && _cable?.ApplePeer is { } apple &&
        NativeUsbCable.MatchesApple(apple, _peer.PeerDeviceId, PeerHandshakeIdentity.Fingerprint) &&
        Volatile.Read(ref _remoteIdentity) is { Capabilities: { } caps } &&
        caps.Contains(UsbFileSendCapability, StringComparer.Ordinal) &&
        caps.Contains(FileTransfer.ClassicFileTransferWire.ApprovalCapability, StringComparer.Ordinal);
    internal bool UsbAudioReturnReady => _originalFileReceiverEnabled && SupportsUsbAudioReturn;
    private IPAddress? RemoteAddress { get; }

    internal async Task<Stream> OpenFileChannelAsync(LanFileRecipient recipient, CancellationToken token)
    {
        RequireFileRecipient(recipient);
        if (_cable is not null) return await _cable.OpenAsync(recipient.Port, token).ConfigureAwait(false);
        var address = RemoteAddress ?? throw new InvalidDataException("Missing admitted file route.");
        return await DialFileChannelAsync(address, recipient.Port, token).ConfigureAwait(false);
    }

    internal static async Task<NetworkStream> DialFileChannelAsync(IPAddress address, ushort port, CancellationToken token)
    {
        // TcpClient may expose an IPv4 connection as ::ffff:x.y.z.w. The new
        // file socket is single-stack. Preserve the peer and native IPv6 scope.
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(address, port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }
    internal string SessionId => _keys.SessionId;
    internal string PeerDeviceId => _peer.PeerDeviceId;
    internal LanProductIdentity LocalIdentity => _localIdentity;
    // Historical handshake evidence; callers must also enforce this owner's current IsReady/Lifetime.
    internal ProductHandshakeProtocolIdentity LocalHandshakeIdentity { get; }
    internal ProductHandshakeProtocolIdentity PeerHandshakeIdentity { get; }
    internal bool IsReady => Volatile.Read(ref _ready) && !Lifetime.IsCancellationRequested && Volatile.Read(ref _disposed) == 0;
    internal long UnavailableAudioFrames => Interlocked.Read(ref _unavailableAudioFrames);
    internal long AudioQueueOverflows => Interlocked.Read(ref _audioQueueOverflows);
    internal string PeerDisplayName => Volatile.Read(ref _remoteIdentity)?.DeviceName ?? _peer.PeerDeviceId;

    internal static async Task<LanProductControlSession> ConnectAsync(ProductPeerAuthentication authentication,
        ushort? localFileTransferPort, CancellationToken cancellationToken)
    {
        using var authority = authentication;
        var endpoint = authority.Endpoint;
        if (endpoint.Service != SkyBridgeProtocolConstants.TcpControlDnsSdService || endpoint.Provenance != "resolved-dns-sd-endpoint" ||
            string.IsNullOrWhiteSpace(endpoint.HostName) || endpoint.Port == 0)
            throw new InvalidDataException("LAN control requires the selected resolved product-control endpoint.");
        var client = new TcpClient();
        TcpProductControlTransport? transport = null;
        LanProductControlSession? session = null;
        try
        {
            using (var connecting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connecting.CancelAfter(TimeSpan.FromSeconds(10));
                try { await client.ConnectAsync(endpoint.HostName, endpoint.Port, connecting.Token).ConfigureAwait(false); }
                catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested && connecting.IsCancellationRequested)
                { throw new TimeoutException("The selected peer did not accept the LAN control connection within 10 seconds.", error); }
            }
            transport = new(client, LanProductControlMessages.MaximumFrameBytes, LanProductControlMessages.MaximumFrameBytes);
            using var handshake = await new ProductHandshakeCore(authority.Crypto)
                .StartInitiatorAsync(transport, authority.Peer, cancellationToken).ConfigureAwait(false);
            var remoteAddress = (client.Client.RemoteEndPoint as IPEndPoint)?.Address
                ?? throw new IOException("The authenticated TCP connection has no IP endpoint.");
            session = new(transport, handshake.Keys, authority.Peer,
                LanProductControlMessages.LocalIdentity(authority, localFileTransferPort, DateTimeOffset.UtcNow),
                endpoint, remoteAddress, cancellationToken, handshake.LocalProtocolIdentity, handshake.PeerProtocolIdentity,
                handshake.ExportInitiatorExtensions(), negotiatedSuite: handshake.SuiteWireId, retirement: authority.Retirement);
            transport = null;
            await session.CompleteAdmissionAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch (Exception failure)
        {
            try
            {
                if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
                else if (transport is not null) await transport.DisposeAsync().ConfigureAwait(false);
                else client.Dispose();
            }
            catch (Exception cleanup) { throw new AggregateException("LAN connection and cleanup failed.", failure, cleanup); }
            throw;
        }
    }

    internal static async Task<LanProductControlSession> ConnectUsbAsync(NativeUsbCable cable,
        RemoteControl.RemoteControlIdentityStore identity, RemoteControl.RemoteControlIdentityStore.PairedHandshakePlan plan,
        RemoteControl.RemoteControlSecurityIdentity account, Action requireCurrent, CancellationToken token)
    {
        var peer = plan.Peer;
        var retirement = identity.Retirement(peer.DeviceId, peer.ProtocolPublicKeyFingerprint);
        using var crypto = identity.CreateFileInitiator(plan);
        var expected = new ProductHandshakePeerContext(peer.DeviceId, peer.ProtocolPublicKeyFingerprint);
        var transport = new TcpProductControlTransport(await cable.OpenAsync(null, token).ConfigureAwait(false));
        LanProductControlSession? session = null;
        try
        {
            requireCurrent();
            using var handshake = await new ProductHandshakeCore(crypto).StartInitiatorAsync(transport, expected, token).ConfigureAwait(false);
            if (handshake.SuiteWireId != plan.SuiteWireId)
                throw new InvalidDataException("USB negotiated a different suite from the approved plan.");
            _ = NativeUsbCable.SuiteLabel(handshake.SuiteWireId);
            requireCurrent();
            identity.RequirePairedCablePeer(peer.DeviceId, peer.ProtocolPublicKeyFingerprint);
            var local = LanProductControlMessages.LocalIdentity(account, identity.PublicMaterial, null, DateTimeOffset.UtcNow);
            session = new(transport, handshake.Keys, expected, local, null, null, token,
                handshake.LocalProtocolIdentity, handshake.PeerProtocolIdentity, handshake.ExportInitiatorExtensions(), cable, handshake.SuiteWireId, retirement);
            await session.CompleteAdmissionAsync(token).ConfigureAwait(false);
            requireCurrent();
            identity.RequirePairedCablePeer(session.PeerDeviceId, session.PeerHandshakeIdentity.Fingerprint);
            if (!session.IsReady) throw new IOException("The USB peer disconnected during admission.");
            return session;
        }
        catch (Exception failure)
        {
            try
            {
                if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
                else await transport.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanup) { throw new AggregateException("USB handshake and cleanup failed.", failure, cleanup); }
            throw;
        }
    }

    internal async Task CompleteAdmissionAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _admissionStarted, 1) != 0)
            throw new InvalidOperationException("This control session has already started peer admission.");
        await SendAsync(LanControlMessageKind.Identity, _localIdentity, cancellationToken).ConfigureAwait(false);
        await SendAsync(LanControlMessageKind.Ping, new LanProductPing(_admissionPing), cancellationToken).ConfigureAwait(false);
        // This ordered pong follows the peer's identity/approval commit and its
        // admission of the exact control-session keys for classic transfers.
        var admission = await Task.WhenAny(_admitted.Task, _completion)
            .WaitAsync(TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
        if (admission == _completion)
            throw new IOException("The peer did not complete authenticated LAN admission.", await _completion.ConfigureAwait(false));
        await _admitted.Task.ConfigureAwait(false);
        if (Lifetime.IsCancellationRequested) throw new IOException("The LAN session ended during peer admission.");
        Volatile.Write(ref _ready, true);
        _readyForHeartbeat.TrySetResult();
    }

    internal Audio.AudioSessionIdentityBinding RequireAudioIdentityBinding()
    {
        lock (_stateGate)
        {
            if (!IsReady) throw new InvalidOperationException("Audio requires a live admitted MAIN session.");
            _audio.RequireLiveOwner();
            var remote = Volatile.Read(ref _remoteIdentity) ?? throw new InvalidOperationException("Peer identity is not established.");
            return Audio.AudioSessionIdentityBinding.Capture(_keys, _localIdentity.DeviceId, remote.DeviceId,
                LocalHandshakeIdentity, PeerHandshakeIdentity, _initiatorExtensions);
        }
    }

    internal Task<Audio.ILanAudioStreamInbox> AcceptAudioOfferAsync(CancellationToken cancellationToken) =>
        _audio.AcceptOfferAsync(RequireAudioIdentityBinding(), cancellationToken);

    internal void RequireOwnedAudioInbox(Audio.ILanAudioStreamInbox inbox) => _audio.RequireOwnedInbox(inbox);

    internal Task SetCaptureReceiverEnabledAsync(bool enabled, CancellationToken cancellationToken) =>
        SetAudioReceiverCapabilitiesAsync(enabled, false, cancellationToken);

    internal Task SetAudioReceiverCapabilitiesAsync(bool capture, bool originalFile, CancellationToken cancellationToken) =>
        SetAudioReceiverCapabilitiesAsync(capture, originalFile ? Audio.AudioOriginalFileReceiveSupport.Wave :
            Audio.AudioOriginalFileReceiveSupport.Unavailable, cancellationToken);

    internal async Task SetAudioReceiverCapabilitiesAsync(bool capture, Audio.AudioOriginalFileReceiveSupport fileSupport,
        CancellationToken cancellationToken, bool reportFileOutputProgress = false)
    {
        if (!Enum.IsDefined(fileSupport)) throw new ArgumentOutOfRangeException(nameof(fileSupport));
        bool originalFile = fileSupport != Audio.AudioOriginalFileReceiveSupport.Unavailable;
        lock (_stateGate)
        {
            if (originalFile && (IsUsb ? !SupportsUsbAudioReturn : _localIdentity.FileTransferPort is null or 0))
                throw new InvalidOperationException("Original-file reception requires its authenticated return path.");
            _audio.SetConsumerAdvertisement(capture || originalFile, systemPcm: capture, usbFileReturn: originalFile && IsUsb);
            _captureReceiverEnabled = capture; _originalFileReceiverEnabled = originalFile;
            _fileProgressReporter = originalFile && reportFileOutputProgress;
            if (!_fileProgressReporter) _audio.WithdrawFileProgress();
            _flacFileReceiverEnabled = fileSupport is Audio.AudioOriginalFileReceiveSupport.WaveAndFlac
                or Audio.AudioOriginalFileReceiveSupport.WaveFlacAndAlac;
            _alacFileReceiverEnabled = fileSupport is Audio.AudioOriginalFileReceiveSupport.WaveAndAlac
                or Audio.AudioOriginalFileReceiveSupport.WaveFlacAndAlac;
        }
        // A retired session has no peer to notify; disabling is still immediate.
        if (!IsReady && !capture && !originalFile) return;
        await PublishCurrentCapabilitiesAsync(identity: true, cancellationToken).ConfigureAwait(false);
    }
    private async Task PublishCurrentCapabilitiesAsync(bool identity, CancellationToken cancellationToken)
    {
        await _transport.SendAdmittedAsync(() =>
        {
            lock (_stateGate)
            {
                if (!IsReady) throw new InvalidOperationException("Audio capability publication requires an admitted MAIN session.");
                // Resolve the newest state only after acquiring the shared writer.
                // A queued enable cannot restore capability after local disabling.
                double now = LanProductControlMessages.Timestamp(DateTimeOffset.UtcNow);
                var plaintext = identity
                    ? LanProductControlMessages.Encode(LanControlMessageKind.Identity, _localIdentity with { Capabilities = CurrentCapabilities(), SentAt = now })
                    : LanProductControlMessages.Encode(LanControlMessageKind.Heartbeat,
                        new LanProductHeartbeat(now, _localIdentity.DeviceId, CurrentCapabilities(), _localIdentity.FileTransferPort));
                try { return ProductControlTrafficPadding.Wrap(WebRtcControlChannelCodec.EncryptAppleLegacyAppPayload(plaintext, _appKeys)); }
                finally { CryptographicOperations.ZeroMemory(plaintext); }
            }
        }, cancellationToken).ConfigureAwait(false);
    }
    private string[] CurrentCapabilities()
    {
        bool files = _originalFileReceiverEnabled && (!IsUsb || SupportsUsbAudioReturn);
        return (_localIdentity.Capabilities ?? [])
            .Where(value => value is not (CaptureReceiveCapability or Audio.AudioStreamingWire.SystemPcmReceiveCapability
                or OriginalFileReceiveCapability or FlacFileReceiveCapability or AlacFileReceiveCapability or UsbFileReceiveCapability
                or Audio.AudioStreamingWire.FileOutputProgressReportCapability or Audio.AudioStreamingWire.FileOutputProgressReceiveCapability))
            .Concat(_captureReceiverEnabled ? [CaptureReceiveCapability, Audio.AudioStreamingWire.SystemPcmReceiveCapability] : Array.Empty<string>())
            .Concat(files ? [OriginalFileReceiveCapability] : Array.Empty<string>())
            .Concat(files && _fileProgressReporter ? [Audio.AudioStreamingWire.FileOutputProgressReportCapability] : Array.Empty<string>())
            .Concat(files && _alacFileReceiverEnabled ? [AlacFileReceiveCapability] : Array.Empty<string>())
            .Concat(files && _flacFileReceiverEnabled ? [FlacFileReceiveCapability] : Array.Empty<string>())
            // iOS admits a USB return only with receiver approval as well
            // as the dedicated return role. No general service is published.
            .Concat(files && IsUsb ? [UsbFileReceiveCapability, FileTransfer.ClassicFileTransferWire.ApprovalCapability]
                : Array.Empty<string>()).Distinct(StringComparer.Ordinal).ToArray();
    }

    internal Task<Stream> OpenUsbAudioReturnAsync(Audio.ILanAudioStreamInbox inbox, ushort port, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_stateGate)
        {
            if (_cable is null || !UsbAudioReturnReady)
                throw new InvalidOperationException("The approved USB return channel has ended.");
            _audio.ClaimUsbFileRoute(inbox, port);
            // File open is bounded to five seconds by UsbLink::open. Cancelling
            // the bootstrap primitive would also destroy MAIN. The ticket takes
            // ownership of the returned stream and rechecks scope before any I/O.
            return _cable.OpenAsync(port, CancellationToken.None);
        }
    }

    internal byte[] AuthorizeUsbAudioMetadata(Audio.ILanAudioStreamInbox inbox, FileTransfer.ClassicFileMetadata metadata)
    {
        lock (_stateGate)
        {
            _audio.RequireClaimedUsbFileRoute(inbox);
            if (!UsbAudioReturnReady || inbox.Source is not Audio.AudioPlaybackSource.OriginalFile ||
                metadata.ApprovalProtocol != FileTransfer.ClassicFileTransferWire.ApprovalProtocol ||
                metadata.SenderDeviceId is null || RemoteControlHandshakeBinding.CanonicalDeviceId(metadata.SenderDeviceId) != _peer.PeerDeviceId)
                throw new InvalidDataException("Missing metadata approval or a different USB audio owner.");
            return VerifyTransferKey(metadata.TransferId, key => FileTransfer.ClassicFileTransferWire.Verify(metadata, key));
        }
    }

    private async Task DeclineUnattendedAudioOfferAsync(Guid streamId)
    {
        // Only a validated offer retired atomically by this MAIN reader reaches
        // here. This is a negative reply; it grants neither a stream nor playback.
        var bytes = Audio.AudioStreamingLanEnvelope.Encode(new(streamId,
            new Audio.AudioStreamingBody.Stop(Audio.AudioStreamingStopReason.ReceiverDeclined)));
        try
        {
            await _transport.SendAdmittedAsync(() =>
            {
                if (!IsReady) throw new InvalidOperationException("The MAIN owner ended before declining audio.");
                return ProductControlTrafficPadding.Wrap(WebRtcControlChannelCodec.EncryptAppleLegacyAppPayload(bytes, _appKeys));
            }, Lifetime).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    // The service must supply a bounded, synchronous account-lease and playback-permission check.
    // It runs under the exact owner locks after the shared TCP writer is acquired; no I/O or re-entry.
    internal Task SendAudioReplyAsync(Audio.ILanAudioStreamInbox inbox, Audio.AudioStreamingMessage message,
        Action requireEffectAuthorization, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requireEffectAuthorization);
        ArgumentNullException.ThrowIfNull(message);
        if (message.Body is not (Audio.AudioStreamingBody.Accept or Audio.AudioStreamingBody.Credit or
            Audio.AudioStreamingBody.ContentVerified or Audio.AudioStreamingBody.OutputReady or Audio.AudioStreamingBody.SystemOutputReady or
            Audio.AudioStreamingBody.PlaybackComplete or Audio.AudioStreamingBody.FileOutputProgress))
            throw new InvalidDataException("This interface accepts only authorized audio receiver replies.");
        return SendAudioAsync(inbox, message, requireEffectAuthorization, cancellationToken);
    }

    // A rejection/stop may be sent after playback permission was revoked, but never on a stale owner.
    internal Task SendAudioStopAsync(Audio.ILanAudioStreamInbox inbox, Audio.AudioStreamingStopReason reason,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inbox);
        return SendAudioAsync(inbox, new(inbox.StreamId, new Audio.AudioStreamingBody.Stop(reason)), null, cancellationToken);
    }

    private async Task SendAudioAsync(Audio.ILanAudioStreamInbox inbox, Audio.AudioStreamingMessage message,
        Action? requireEffectAuthorization, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var send = _audio.BeginSend(inbox, message.StreamId);
        var plaintext = Audio.AudioStreamingLanEnvelope.Encode(message);
        try
        {
            await _transport.SendAdmittedAsync(() =>
            {
                lock (_stateGate)
                {
                    if (!IsReady) throw new InvalidOperationException("Audio reply requires its live MAIN owner.");
                    return send.Admit<ReadOnlyMemory<byte>>(() =>
                    {
                        requireEffectAuthorization?.Invoke();
                        if (message.Body is Audio.AudioStreamingBody.FileOutputProgress && !CanReportFileOutputProgress)
                            throw new InvalidOperationException("The peer no longer receives file output progress.");
                        _audio.AdmitReply(inbox, message.Body);
                        return ProductControlTrafficPadding.Wrap(
                            WebRtcControlChannelCodec.EncryptAppleLegacyAppPayload(plaintext, _appKeys));
                    });
                }
            }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            send.RequireCurrent();
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    // Both MAIN roles receive the peer's signed-key-bound identity and its encrypted service port.
    // No socket, key or address from a discovery record travels in the chooser's receipt.
    internal LanFileRecipient? CurrentFileRecipient()
    {
        lock (_stateGate)
        {
            var identity = _remoteIdentity;
            var port = GeneralFilePort(identity);
            // Android's current accessory listener admits MAIN only. An IP service
            // port is not permission to open an inbound file stream on that mux.
            if (!IsReady || port is null || _cable is { ApplePeer: null }) return null;
            return new(_fileRouteGeneration, _peer.PeerDeviceId, PeerHandshakeIdentity.Fingerprint,
                port.Value, string.IsNullOrWhiteSpace(identity?.DeviceName) ? _peer.PeerDeviceId : identity.DeviceName,
                HasFileCapability(identity, FileTransfer.ClassicFileTransferWire.ResumeCapability),
                HasFileCapability(identity, FileTransfer.ClassicFileTransferWire.ApprovalCapability), IsUsb);
        }
    }

    private static bool HasFileCapability(LanProductIdentity? identity, string capability) =>
        identity?.Capabilities?.Any(c => string.Equals(c.Trim(), capability, StringComparison.OrdinalIgnoreCase)) == true;

    private static bool FileProtocolChanged(LanProductIdentity? previous, LanProductIdentity current) =>
        HasFileCapability(previous, FileTransfer.ClassicFileTransferWire.ResumeCapability) != HasFileCapability(current, FileTransfer.ClassicFileTransferWire.ResumeCapability) ||
        HasFileCapability(previous, FileTransfer.ClassicFileTransferWire.ApprovalCapability) != HasFileCapability(current, FileTransfer.ClassicFileTransferWire.ApprovalCapability);

    private static ushort? GeneralFilePort(LanProductIdentity? identity) =>
        identity?.FileTransferPort is > 0 && identity.Capabilities?.Contains("file_transfer", StringComparer.Ordinal) == true
            ? identity.FileTransferPort : null;

    internal CancellationToken RequireFileRecipient(LanFileRecipient selected)
    {
        lock (_stateGate)
        {
            var current = CurrentFileRecipient();
            if (current is null || selected.RouteGeneration != current.RouteGeneration ||
                selected.DeviceId != current.DeviceId || selected.SignerFingerprint != current.SignerFingerprint ||
                selected.Port != current.Port || selected.SupportsResume != current.SupportsResume ||
                selected.SupportsApproval != current.SupportsApproval || selected.IsUsb != current.IsUsb)
                throw new InvalidOperationException("The selected file receiver or its authenticated connection has changed. Select the device again.");
            return _fileRouteLifetime.Token;
        }
    }

    internal byte[] AuthorizeFileTransfer(LanFileRecipient selected, string transferId)
    {
        lock (_stateGate)
        {
            RequireFileRecipient(selected);
            return FileTransfer.ClassicFileTransferWire.DeriveTransferKey(_keys, transferId);
        }
    }

    internal byte[] AuthorizeFileTransfer(DiscoveryBrowserPeerCandidate candidate, string transferId)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        lock (_stateGate)
        {
            RequireFileTransferRoute(candidate);
            return FileTransfer.ClassicFileTransferWire.DeriveTransferKey(_keys, transferId);
        }
    }

    private DiscoveryPeerEndpoint RequireSelectedControl(DiscoveryBrowserPeerCandidate candidate)
    {
        if (!IsReady) throw new InvalidOperationException("An established LAN control session is required for file transfer.");
        if (_controlEndpoint is null || IsUsb || RemoteAddress is null)
            throw new InvalidDataException("This MAIN session has no admitted outbound LAN discovery route.");
        var control = candidate.Routes.Control ?? throw new InvalidOperationException("The peer has no resolved control route.");
        if (RemoteControlHandshakeBinding.CanonicalDeviceId(candidate.Peer.DeviceId) != _peer.PeerDeviceId ||
            candidate.Peer.PublicKeyFingerprint != _peer.PeerPublicKeyFingerprint || control != _controlEndpoint)
            throw new InvalidDataException("The selected device does not match the authenticated control endpoint.");
        return control;
    }

    internal async Task<LanFileRecipient> ResolveFileRecipientAsync(DiscoveryBrowserPeerCandidate candidate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (candidate.IsLinuxFileControl)
        {
            lock (_stateGate) RequireSelectedControl(candidate);
            // The encrypted endpoint update can follow the initial identity and
            // heartbeat. Never reuse this signal as authority after a revocation.
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime);
            try { await _initialFileOffer.Task.WaitAsync(TimeSpan.FromSeconds(5), wait.Token).ConfigureAwait(false); }
            catch (TimeoutException timeout) { throw new FileServiceUnavailableException(timeout); }
        }
        token.ThrowIfCancellationRequested();
        return RequireFileTransferRoute(candidate);
    }

    internal LanFileRecipient RequireFileTransferRoute(DiscoveryBrowserPeerCandidate candidate)
    {
        lock (_stateGate)
        {
            var control = RequireSelectedControl(candidate);
            var recipient = CurrentFileRecipient()
                ?? throw new InvalidDataException("The peer has no active authenticated file service.");
            if (candidate.IsLinuxFileControl)
            {
                if (!recipient.SupportsApproval)
                    throw new InvalidDataException("A session-only file port requires authenticated file approval.");
                return recipient;
            }
            var route = candidate.Routes.FileTransfer ?? throw new InvalidOperationException("The peer has no resolved file-transfer route.");
            if (route.Service != SkyBridgeProtocolConstants.FileTransferDnsSdService || route.Provenance != "resolved-dns-sd-endpoint" ||
                !string.Equals(route.HostName.TrimEnd('.'), control.HostName.TrimEnd('.'), StringComparison.OrdinalIgnoreCase) ||
                route.Port != recipient.Port)
                throw new InvalidDataException("The authenticated control identity did not admit the selected file-transfer route.");
            return recipient;
        }
    }

    internal byte[] AuthorizeIncomingTransfer(FileTransfer.ClassicFileMetadata metadata, IPAddress remoteAddress) =>
        AuthorizeIncoming(metadata.SenderDeviceId, metadata.TransferId, remoteAddress, key => FileTransfer.ClassicFileTransferWire.Verify(metadata, key));

    internal byte[] AuthorizeIncomingResume(FileTransfer.ClassicResumeRequest request, IPAddress remoteAddress) =>
        AuthorizeIncoming(request.SenderDeviceId, request.TransferId, remoteAddress, key =>
        {
            if (!HasFileCapability(_localIdentity, FileTransfer.ClassicFileTransferWire.ResumeCapability))
                throw new InvalidDataException("No general-file resume permission was announced on this session.");
            FileTransfer.ClassicFileTransferWire.Verify(request, key);
        });

    private byte[] AuthorizeIncoming(string? senderDeviceId, string transferId, IPAddress remoteAddress, Action<byte[]> verify)
    {
        lock (_stateGate)
        {
            if (!IsReady || RemoteAddress is null || !RemoteAddress.MapToIPv6().Equals(remoteAddress.MapToIPv6()) || senderDeviceId is null ||
                RemoteControlHandshakeBinding.CanonicalDeviceId(senderDeviceId) != _peer.PeerDeviceId)
                throw new InvalidDataException("The incoming transfer has no matching live authenticated peer session.");
            return VerifyTransferKey(transferId, verify);
        }
    }

    private byte[] VerifyTransferKey(string transferId, Action<byte[]> verify)
    {
        var key = FileTransfer.ClassicFileTransferWire.DeriveTransferKey(_keys, transferId);
        try { verify(key); return key; }
        catch { CryptographicOperations.ZeroMemory(key); throw; }
    }

    private async Task SendAsync<T>(LanControlMessageKind kind, T message, CancellationToken cancellationToken)
    {
        var plaintext = LanProductControlMessages.Encode(kind, message);
        try
        {
            var encrypted = WebRtcControlChannelCodec.EncryptAppleLegacyAppPayload(plaintext, _appKeys);
            await _transport.SendAsync(ProductControlTrafficPadding.Wrap(encrypted), cancellationToken).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private async Task ReceiveAsync()
    {
        while (true)
        {
            var frame = await _transport.ReadAsync(_lifetime.Token).ConfigureAwait(false);
            var encrypted = ProductControlTrafficPadding.Unwrap(frame.ToArray());
            var plaintext = WebRtcControlChannelCodec.DecryptAppleLegacyAppPayload(encrypted, _appKeys);
            try
            {
                if (Audio.AudioStreamingLanEnvelope.DecodeIfPresent(plaintext) is { } audio)
                {
                    switch (_audio.Receive(audio, CanReportFileOutputProgress))
                    {
                        case Audio.LanAudioReceiveDisposition.DeclinedOffer:
                            await DeclineUnattendedAudioOfferAsync(audio.StreamId).ConfigureAwait(false);
                            break;
                        case Audio.LanAudioReceiveDisposition.Unavailable:
                            Interlocked.Increment(ref _unavailableAudioFrames);
                            break;
                        case Audio.LanAudioReceiveDisposition.QueueOverflow:
                            Interlocked.Increment(ref _audioQueueOverflows);
                            break;
                    }
                    continue;
                }
                var message = LanProductControlMessages.Decode(plaintext);
                switch (message.Kind)
                {
                    case LanControlMessageKind.Identity:
                        var identity = LanProductControlMessages.Payload<LanProductIdentity>(message);
                        LanProductControlMessages.ValidateIdentity(identity, _peer, NegotiatedSuite);
                        // A casing/prefix change can identify a different exact account registry row,
                        // even when the peer's canonical SOA hash and signer remain unchanged.
                        if (_remoteIdentity is { } previous && previous.DeviceId != identity.DeviceId)
                            _audio.InvalidateIdentity();
                        CancellationTokenSource? retiredRoute = null;
                        lock (_stateGate)
                        {
                            if (_remoteIdentity?.DeviceId != identity.DeviceId ||
                                GeneralFilePort(_remoteIdentity) != GeneralFilePort(identity) || FileProtocolChanged(_remoteIdentity, identity))
                            {
                                _fileRouteGeneration = Guid.NewGuid();
                                retiredRoute = _fileRouteLifetime;
                                _fileRouteLifetime = new();
                            }
                            Volatile.Write(ref _remoteIdentity, identity);
                            if (!CanReportFileOutputProgress) _audio.WithdrawFileProgress();
                            if (IsUsb && _originalFileReceiverEnabled && !SupportsUsbAudioReturn)
                            {
                                _originalFileReceiverEnabled = false;
                                _flacFileReceiverEnabled = false;
                                _alacFileReceiverEnabled = false;
                                _fileProgressReporter = false;
                                _audio.WithdrawUsbFileReturn();
                            }
                            if (GeneralFilePort(identity) is not null) _initialFileOffer.TrySetResult();
                        }
                        if (retiredRoute is not null)
                        {
                            retiredRoute.Cancel();
                            retiredRoute.Dispose();
                        }
                        if (_receivedAdmissionPong) _admitted.TrySetResult();
                        break;
                    case LanControlMessageKind.Heartbeat:
                        var heartbeat = LanProductControlMessages.Payload<LanProductHeartbeat>(message);
                        if (!double.IsFinite(heartbeat.SentAt) || (heartbeat.DeviceId is not null &&
                            RemoteControlHandshakeBinding.CanonicalDeviceId(heartbeat.DeviceId) != _peer.PeerDeviceId))
                            throw new InvalidDataException("Heartbeat identity conflicts with this authenticated peer.");
                        break;
                    case LanControlMessageKind.Ping:
                        await SendAsync(LanControlMessageKind.Pong, LanProductControlMessages.Payload<LanProductPing>(message), _lifetime.Token).ConfigureAwait(false);
                        break;
                    case LanControlMessageKind.Pong:
                        if (LanProductControlMessages.Payload<LanProductPing>(message).Id != _admissionPing)
                            throw new InvalidDataException("Peer admission pong does not match the current request.");
                        _receivedAdmissionPong = true;
                        if (_remoteIdentity is not null) _admitted.TrySetResult();
                        break;
                    case LanControlMessageKind.Clipboard:
                        Volatile.Read(ref _directClipboard)?.Offer(this, message);
                        break;
                    case LanControlMessageKind.DeviceText:
                    case LanControlMessageKind.TextReceipt:
                        OfferMessage(message, plaintext.Length);
                        break;
                    case LanControlMessageKind.Disconnecting:
                        throw new IOException("The peer ended its LAN control session.");
                    default: throw new InvalidDataException("Unsupported LAN control message.");
                }
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
    }

    private async Task HeartbeatAsync()
    {
        // Admission can await approval for 60 seconds. Start only after
        // the ordered identity and pong, then keep MAIN alive independently
        // of desktop/file traffic, which travels on separate sockets. An
        // Ubuntu peer retires MAIN after 12 s without authenticated input.
        await _readyForHeartbeat.Task.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(_lifetime.Token).ConfigureAwait(false))
            await PublishCurrentCapabilitiesAsync(identity: false, _lifetime.Token).ConfigureAwait(false);
    }

    private async Task<Exception?> ObserveAsync()
    {
        var first = await Task.WhenAny(_receiver, _heartbeat, _messageDelivery, _messageReceiver).ConfigureAwait(false);
        var failures = new List<Exception>();
        try { await first.ConfigureAwait(false); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            // Publish the transport cause before Lifetime wakes the file workers.
            // Local cancellation, protocol rejection and explicit departure grant
            // no permission to retain a partial file.
            if (!_lifetime.IsCancellationRequested && FileTransfer.ClassicFileTransferOperation.LostStream(error))
                Volatile.Write(ref _transportInterrupted, true);
            failures.Add(error);
        }
        Volatile.Write(ref _ready, false);
        _lifetime.Cancel();
        _transport.Close();
        _incomingMessages.Writer.TryComplete();
        foreach (var worker in new[] { _receiver, _heartbeat, _messageDelivery, _messageReceiver })
        {
            try { await worker.ConfigureAwait(false); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception error) { if (!failures.Contains(error)) failures.Add(error); }
        }
        var failure = failures.Count switch
        {
            0 => null,
            1 => failures[0],
            _ => new AggregateException("LAN session workers failed.", failures)
        };
        return failure;
    }

    public async ValueTask DisposeAsync()
    {
        await _disposal.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _lifetime.Cancel();
            _transport.Close();
            await _completion.ConfigureAwait(false);
            await _transport.DisposeAsync().ConfigureAwait(false);
            _audio.Dispose();
            _cable?.Dispose();
            lock (_stateGate)
            {
                _messageSignal.Dispose();
                _fileRouteLifetime.Dispose();
                _appKeys.Dispose();
                _keys.Dispose();
                _lifetime.Dispose();
                Volatile.Write(ref _disposed, 1);
            }
        }
        finally { _disposal.Release(); }
    }
}
