using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Skybridge.WinClient.Services.FileTransfer;
using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.Services;

internal sealed record WindowsWebRtcFileRecipient(WebRtcProductSessionIncarnation Owner, string DeviceId, string Name, string SignerFingerprint);
internal sealed class WindowsWebRtcFileSession : IAsyncDisposable
{
    private readonly IWebRtcProductControlPlane _plane;
    private readonly WebRtcAppSecureSessionKeys _keys;
    private readonly RemoteControlPairingMaterial _local, _peer;
    private readonly WebRtcAppSecureReplayWindow _replay = new();
    private readonly Channel<byte[]> _input = Channel.CreateBounded<byte[]>(16);
    private readonly SemaphoreSlim _write = new(1, 1), _file = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _gate = new();
    private readonly CancellationToken _token;
    private Pending? _waiting;
    private WebRtcDesktopLink? _desktop;
    private readonly HashSet<Guid> _consumedMedia = [];
    private readonly Func<CancellationToken, Task<DesktopMediaLease>>? _mediaLease;
    private readonly SettingsService _settings;
    internal bool HasFilePeer => !_token.IsCancellationRequested && _plane.IsConnected &&
        PairingApproved.IsCompletedSuccessfully && !_settings.RemoteFilePermission.IsCancellationRequested;
    internal bool HasDesktopPeer => !_token.IsCancellationRequested && _plane.IsConnected && _pairing.HasApprovedDesktopIdentity;

    internal WebRtcDesktopLink OpenDesktop(WindowsWebRtcFileRecipient selected, Action requireCurrent)
    {
        requireCurrent();
        lock (_gate)
        {
            if (!HasDesktopPeer || selected != Recipient || _desktop is not null)
                throw new InvalidOperationException("Select an idle, verified WebRTC desktop in the current room.");
            _desktop = new(selected, _local, _token, requireCurrent, ReleaseDesktop, SendAsync, OpenAudio);
            return _desktop;
        }
    }

    private WebRtcDesktopAudio OpenAudio(WebRtcDesktopLink link, string id, bool sending)
    {
        var permission = _settings.RemoteAudioPermission;
        if (!permission.CanBeCanceled || permission.IsCancellationRequested || _mediaLease is null)
            throw new InvalidOperationException("Remote sound requires UDP, local audio permission and an active media service.");
        lock (_gate)
        {
            _token.ThrowIfCancellationRequested();
            if (_disposed || !HasDesktopPeer || !ReferenceEquals(_desktop, link))
                throw new InvalidOperationException("The paired room no longer owns this screen.");
            if (!Guid.TryParseExact(id, "D", out var uuid) || uuid == Guid.Empty ||
                _consumedMedia.Count >= 128 || !_consumedMedia.Add(uuid))
                throw new InvalidDataException("A room can use up to 128 distinct desktop audio invitations.");
            return new WebRtcDesktopAudio(link, id, sending, permission,
                RealtimeMediaPacketCodec.DeriveRoomKeys(_keys, id, sending), _mediaLease);
        }
    }

    private void ReleaseDesktop(WebRtcDesktopLink link)
    {
        lock (_gate) { if (ReferenceEquals(_desktop, link)) _desktop = null; }
    }

    private readonly MacCloudDirectory _directory = new();
    internal bool SharesMacDirectory => !_token.IsCancellationRequested && _pairing.CanReadMacDirectory;
    internal async Task<MacCloudDirectoryReply> ReadMacDirectoryAsync(Action requireCurrent, CancellationToken token)
    {
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(_token, token);
        void Check()
        {
            scope.Token.ThrowIfCancellationRequested();
            if (!SharesMacDirectory) throw new InvalidOperationException("A remembered Mac is required.");
            requireCurrent();
        }
        return await _directory.RequestAsync((data, ct) => SendAsync(WebRtcAppSecurePacketType.AppControl, data, ct),
            Check, scope.Token).ConfigureAwait(false);
    }
    private ulong _counter;
    private long _lastHeartbeat = Stopwatch.GetTimestamp();
    private long _lastVerifiedAck;
    private long _lastAuthenticatedFrame;
    private int _receivedHeartbeats, _receivedFileFrames;
    private readonly WindowsWebRtcIncomingFiles? _incoming;
    private readonly WindowsWebRtcPairing _pairing;
    private readonly LanKemPublicKey[] _localJoinKeys;
    internal Task<RemoteControlPairingMaterial> PairingApproved => _pairing.Approved;
    private bool _disposed;
    private sealed record Pending(string Id, string Op, int? Index,
        TaskCompletionSource<JsonElement> Result);

    internal WindowsWebRtcFileSession(LiveWebRtcProductControlContext context, WebRtcAppSecureSessionKeys keys,
        RemoteControlPairingMaterial local, RemoteControlPairingMaterial paired, WebRtcPairingPolicy policy, ushort establishedSuite,
        CurrentPathWebRtcSignalingPayload localJoin, SettingsService settings, WindowsWebRtcReceiveOptions? receive = null, Action<Action>? authorizeCommit = null,
        WebRtcRoomIdentity? room = null, Func<CancellationToken, Task<DesktopMediaLease>>? mediaLease = null)
    {
        _mediaLease = mediaLease;
        if (context.SecureSessionState != WebRtcProductControlSecureSessionState.Established ||
            context.SessionIncarnation is not { } owner || context.PeerPublicKeyFingerprint != paired.ProtocolPublicKeyFingerprint ||
            RemoteControlHandshakeBinding.CanonicalDeviceId(context.PeerDeviceId) != paired.DeviceId)
            throw new InvalidDataException("A current authenticated peer is required.");
        owner.RequireValid();
        _owner = owner;
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _local = local; _peer = paired; _keys = keys; _plane = context.ControlPlane; _token = _lifetime.Token;
        _localJoinKeys = WindowsWebRtcPairing.PairingKeysFromJoin(local, localJoin);
        _pairing = new(paired, keys.TranscriptHash, policy, establishedSuite, room);
        _incoming = receive is null ? null : new(PairingApproved, receive, settings,
            (response, token) => SendAsync(WebRtcAppSecurePacketType.FileTransfer, JsonSerializer.SerializeToUtf8Bytes(response), token),
            authorizeCommit ?? (effect => { _token.ThrowIfCancellationRequested(); effect(); }), keys.ReceiveKey);
        _plane.MessageReceived += Inbound;
    }
    private readonly WebRtcProductSessionIncarnation _owner;
    internal WindowsWebRtcFileRecipient Recipient
    {
        get
        {
            if (!PairingApproved.IsCompletedSuccessfully) throw new InvalidOperationException("Confirm the six digits on both devices first.");
            var peer = PairingApproved.GetAwaiter().GetResult();
            return new(_owner, peer.DeviceId, peer.DeviceName, peer.ProtocolPublicKeyFingerprint);
        }
    }
    private void Inbound(byte[] payload)
    {
        if (!_input.Writer.TryWrite(payload))
            _input.Writer.TryComplete(new IOException("The secure message queue is full."));
    }
    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_token, cancellationToken);
        var control = ControlAsync(stop.Token);
        var heartbeat = HeartbeatAsync(stop.Token);
        var workers = _incoming is null ? new[] { control, heartbeat } : new[] { control, heartbeat, _incoming.RunAsync(stop.Token) };
        var pairing = _pairing.RunAsync((message, ct) => SendAsync(WebRtcAppSecurePacketType.AppControl, message, ct), stop.Token);
        try
        {
            var first = await Task.WhenAny(workers.Append(pairing)).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            if (first == pairing) await await Task.WhenAny(workers).ConfigureAwait(false);
        }
        finally
        {
            stop.Cancel();
            _lifetime.Cancel();
            try { await Task.WhenAll(workers.Append(pairing)).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
    private async Task HeartbeatAsync(CancellationToken token)
    {
        var identity = new LanProductIdentity(_local.DeviceId, _localJoinKeys,
            LanProductControlMessages.Timestamp(DateTimeOffset.UtcNow), [new(_local.ProtocolSigningAlgorithm, _local.ProtocolPublicKey.ToArray())],
            DeviceName: _local.DeviceName, Platform: "Windows", OsVersion: QPeriaptPeerPlatform.WindowsAppVersion(Environment.OSVersion.Version),
            Capabilities: _incoming is null || _settings.RemoteFilePermission.IsCancellationRequested
                ? [WindowsWebRtcPairing.Capability] : [WindowsWebRtcPairing.Capability, "file_transfer"]);
        await SendAsync(WebRtcAppSecurePacketType.AppControl, LanProductControlMessages.Encode(LanControlMessageKind.Identity, identity), token).ConfigureAwait(false);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            token.ThrowIfCancellationRequested();
            if (!_plane.IsConnected) throw new EndOfStreamException("The authenticated WebRTC data channel closed.");
            // File chunks and heartbeats share an ordered channel. A verified advance on this
            // owner's file proves peer activity even when its next heartbeat is behind other data.
            if (PairingApproved.IsCompletedSuccessfully)
            {
                long fileProgress = Math.Max(Interlocked.Read(ref _lastVerifiedAck), _incoming?.LastVerifiedProgress ?? 0);
                long lastActivity = Math.Max(_pairing.ApprovedAt, Math.Max(fileProgress, Interlocked.Read(ref _lastHeartbeat)));
                if (Stopwatch.GetElapsedTime(lastActivity) > TimeSpan.FromSeconds(12))
                {
                    LogHeartbeatExpiry();
                    throw new IOException("The remote authenticated heartbeat timed out.");
                }
            }
            var heartbeat = new LanProductHeartbeat(LanProductControlMessages.Timestamp(DateTimeOffset.UtcNow), _local.DeviceId);
            await SendAsync(WebRtcAppSecurePacketType.AppControl, LanProductControlMessages.Encode(LanControlMessageKind.Heartbeat, heartbeat), token).ConfigureAwait(false);
        } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
    }

    private void LogHeartbeatExpiry()
    {
        static long Age(long timestamp) => timestamp == 0 ? -1 : (long)Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
        var progress = (_plane as WebRtcProductFramedPlane)?.ReceiveProgress();
        WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "WebRTC",
            $"event=peer-heartbeat-expired heartbeatCount={Volatile.Read(ref _receivedHeartbeats)} fileFrames={Volatile.Read(ref _receivedFileFrames)} " +
            $"heartbeatAgeMs={Age(Interlocked.Read(ref _lastHeartbeat))} authenticatedAgeMs={Age(Interlocked.Read(ref _lastAuthenticatedFrame))} " +
            $"chunkAgeMs={Age(progress?.LastChunkAt ?? 0)} bufferedBytes={progress?.Buffered ?? -1} expectedBytes={progress?.Expected ?? -1}");
    }

    private async Task ControlAsync(CancellationToken token)
    {
        bool heldFirstOffer = false;
        await foreach (var frame in _input.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            var clear = WebRtcControlChannelCodec.DecryptAppPayload(frame, _keys, Enum.GetValues<WebRtcAppSecurePacketType>());
            try
            {
                _replay.ValidateAndRecord(clear);
                Interlocked.Exchange(ref _lastAuthenticatedFrame, Stopwatch.GetTimestamp());
                if (clear.PacketType is WebRtcAppSecurePacketType.RemoteControl or WebRtcAppSecurePacketType.RemoteDesktop)
                {
                    // Unsolicited packets cannot create a desktop, request OS
                    // access or publish anything to an unrelated pairing.
                    WebRtcDesktopLink? active;
                    lock (_gate) active = _desktop;
                    if (active is not null && HasDesktopPeer) active.Deliver(clear);
                    else if (active is null && PairingApproved.IsCompletedSuccessfully &&
                        clear.PacketType == WebRtcAppSecurePacketType.RemoteControl && WebRtcDesktopWire.IsNewRequest(clear.Payload))
                    {
                        // No host invitation exists. End just this request using
                        // the existing WebRTC stop, without echoing a peer stop.
                        await SendAsync(WebRtcAppSecurePacketType.RemoteControl,
                            RemoteControlWire.EncodeMessage("streamConfiguration", WebRtcDesktopWire.Stop()), token)
                            .ConfigureAwait(false);
                    }
                    continue;
                }
                if (clear.PacketType is not (WebRtcAppSecurePacketType.AppControl or WebRtcAppSecurePacketType.FileTransfer)) continue;
                using var doc = JsonDocument.Parse(clear.Payload, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
                var root = doc.RootElement;
                if (clear.PacketType == WebRtcAppSecurePacketType.AppControl)
                {
                    if (root.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String
                        && kind.GetString() == MacCloudDirectory.ResponseKind)
                    {
                        if (SharesMacDirectory) _directory.Receive(root, clear.Payload.Length);
                    }
                    else if (root.TryGetProperty("pairingSASDecision", out _)) _pairing.ReceiveVote(root, clear.Payload.Length);
                    else if (root.TryGetProperty("heartbeat", out var beat))
                    {
                        string id = beat.GetProperty("deviceId").GetString() ?? throw new InvalidDataException("Heartbeat has no sender.");
                        if (RemoteControlHandshakeBinding.CanonicalDeviceId(id) != _peer.DeviceId)
                            throw new InvalidDataException("Heartbeat sender does not match the paired session.");
                        Interlocked.Increment(ref _receivedHeartbeats);
                        Interlocked.Exchange(ref _lastHeartbeat, Stopwatch.GetTimestamp());
                    }
                    else if (root.TryGetProperty("pairingIdentityExchange", out _))
                    {
                        var identity = LanProductControlMessages.Payload<LanProductIdentity>(LanProductControlMessages.Decode(clear.Payload));
                        _pairing.ReceiveIdentity(identity);
                    }
                    else if (root.TryGetProperty("peerDisconnecting", out _)) throw new IOException("The paired device disconnected.");
                    else if (root.TryGetProperty("ping", out var ping))
                        await SendAsync(WebRtcAppSecurePacketType.AppControl, JsonSerializer.SerializeToUtf8Bytes(new { pong = ping }), token).ConfigureAwait(false);
                    continue;
                }
                if (root.GetProperty("version").GetInt32() != 1) throw new InvalidDataException("Invalid file-transfer version.");
                var idText = root.GetProperty("transferId").GetString();
                if (!Guid.TryParseExact(idText, "D", out var identifier) || identifier.ToString("D") != idText)
                    throw new InvalidDataException("Invalid transfer identifier.");
                var op = root.GetProperty("op").GetString();
                Interlocked.Increment(ref _receivedFileFrames);
                if (op is "metadata" or "chunk" or "complete" or "cancel")
                {
                    if (_incoming is not null)
                    {
                        if (PairingApproved.IsCompletedSuccessfully)
                        {
                            if (_incoming.TryEnqueue(root)) continue;
                        }
                        else if (op == "metadata" && !heldFirstOffer && _pairing.BothComparisonsAccepted &&
                            _incoming.TryEnqueue(root))
                        {
                            // The peer may offer while our vote is being stored. The worker
                            // requires both a committed comparison and uninterrupted file permission.
                            heldFirstOffer = true;
                            continue;
                        }
                    }
                    await SendAsync(WebRtcAppSecurePacketType.FileTransfer, JsonSerializer.SerializeToUtf8Bytes(new {
                        version = 1, op = "error", transferId = idText, message = "This receiver does not accept incoming WebRTC files."
                    }), token).ConfigureAwait(false);
                    continue;
                }
                lock (_gate)
                {
                    if (_waiting is not { } expected || expected.Id != idText) continue;
                    if (op == "error") expected.Result.TrySetException(new ClassicFileTransferRejectedException("The peer rejected this file."));
                    else if (op == expected.Op && (expected.Index is null || (root.TryGetProperty("chunkIndex", out var index) && index.GetInt32() == expected.Index)))
                        expected.Result.TrySetResult(root.Clone());
                }
            }
            finally { CryptographicOperations.ZeroMemory(clear.Payload); }
        }
    }

    private async Task SendAsync(WebRtcAppSecurePacketType type, byte[] data, CancellationToken token, Action? beforeWrite = null)
    {
        bool locked = false;
        try
        {
            await _write.WaitAsync(token).ConfigureAwait(false);
            locked = true;
            _token.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            var frame = WebRtcControlChannelCodec.EncryptAppPayload(data, _keys, type, checked(++_counter));
            beforeWrite?.Invoke();
            if (type is WebRtcAppSecurePacketType.RemoteControl or WebRtcAppSecurePacketType.RemoteDesktop or WebRtcAppSecurePacketType.FileTransfer)
                await WriteAdmittedFrameAsync(frame).ConfigureAwait(false);
            else
                await _plane.SendAsync(frame, token).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            if (locked) _write.Release();
        }
    }

    private async Task WriteAdmittedFrameAsync(byte[] frame)
    {
        // A framed SCTP message may span many chunks. Once admitted finish
        // this frame or fail the room, never truncate it on a window close or settings change.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_token);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        try { await _plane.SendAsync(frame, deadline.Token).ConfigureAwait(false); }
        catch (Exception error)
        {
            _input.Writer.TryComplete(new IOException("The WebRTC carrier could not complete an admitted frame.", error));
            if (error is OperationCanceledException && !_token.IsCancellationRequested)
                throw new TimeoutException("The WebRTC frame write expired.", error);
            throw;
        }
    }

    private async Task<JsonElement> ExchangeAsync(string id, string expected, int? index, object message, CancellationToken token, Action? beforeWrite = null)
    {
        var pending = new Pending(id, expected, index, new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_gate) { if (_waiting is not null) throw new InvalidOperationException("A file operation is already pending."); _waiting = pending; }
        try
        {
            await SendAsync(WebRtcAppSecurePacketType.FileTransfer, JsonSerializer.SerializeToUtf8Bytes(message), token, beforeWrite).ConfigureAwait(false);
            return await pending.Result.Task.WaitAsync(TimeSpan.FromSeconds(expected == "metadataAck" ? 60 : 30), token).ConfigureAwait(false);
        }
        finally { lock (_gate) { if (ReferenceEquals(_waiting, pending)) _waiting = null; } }
    }

    internal async Task<ClassicFileTransferResult> SendFileAsync(string id, string path, IProgress<ClassicFileTransferProgress>? progress,
        CancellationToken token, FileSendSettings? settings = null)
    {
        var permission = _settings.RemoteFilePermission;
        if (permission.IsCancellationRequested)
            throw new InvalidOperationException("WebRTC file transfer is disabled in remote desktop settings.");
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, _token, permission);
        try { return await SendApprovedFileAsync(id, path, progress, operation.Token, settings).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (permission.IsCancellationRequested && !_token.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new ClassicFileTransferRejectedException("WebRTC file transfer permission was withdrawn.", error);
        }
    }

    private async Task<ClassicFileTransferResult> SendApprovedFileAsync(string id, string path, IProgress<ClassicFileTransferProgress>? progress,
        CancellationToken token, FileSendSettings? settings)
    {
        await PairingApproved.WaitAsync(token).ConfigureAwait(false);
        await _file.WaitAsync(token).ConfigureAwait(false);
        bool attemptedMetadata = false, attemptedCompletion = false;
        try
        {
            token.ThrowIfCancellationRequested();
            await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var size = source.Length;
            int chunkSize = settings?.ChunkBytes ?? 64 * 1024;
            if (size > ClassicFileTransferWire.MaximumFileBytes) throw new InvalidDataException("File exceeds the supported size.");
            var chunks = checked((int)((size + chunkSize - 1) / chunkSize));
            var name = Path.GetFileName(path);
            var hash = await SHA256.HashDataAsync(source, token).ConfigureAwait(false);
            source.Position = 0;
            await ExchangeAsync(id, "metadataAck", null, new { version = 1, op = "metadata", transferId = id, fileName = name,
                senderDeviceId = _local.DeviceId, senderDeviceName = _local.DeviceName, fileSize = size, chunkSize, totalChunks = chunks },
                token, () => attemptedMetadata = true).ConfigureAwait(false);
            Interlocked.Exchange(ref _lastVerifiedAck, Stopwatch.GetTimestamp());
            using var recheck = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var pacer = new FileSendSettings.Pacer(settings?.BytesPerSecond ?? 0);
            long sent = 0;
            for (var i = 0; i < chunks; i++)
            {
                var bytes = new byte[Math.Min(chunkSize, size - sent)];
                await pacer.WaitAsync(bytes.Length, token).ConfigureAwait(false);
                await source.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                recheck.AppendData(bytes);
                var ack = await ExchangeAsync(id, "chunkAck", i, new { version = 1, op = "chunk", transferId = id,
                    chunkIndex = i, rawSize = bytes.Length, chunkSha256 = SHA256.HashData(bytes), chunkData = bytes }, token).ConfigureAwait(false);
                sent += bytes.Length;
                if (ack.GetProperty("receivedBytes").GetInt64() != sent) throw new InvalidDataException("The peer acknowledged a different file offset.");
                Interlocked.Exchange(ref _lastVerifiedAck, Stopwatch.GetTimestamp());
                progress?.Report(new(id, name, sent, size, false));
            }
            if (source.Length != size || !recheck.GetHashAndReset().AsSpan().SequenceEqual(hash))
                throw new IOException("The selected file changed during transmission.");
            try
            {
                var ack = await ExchangeAsync(id, "completeAck", null, new { version = 1, op = "complete", transferId = id,
                    fileSha256 = hash, receivedBytes = sent }, token, () => attemptedCompletion = true).ConfigureAwait(false);
                if (ack.GetProperty("receivedBytes").GetInt64() != size || !ack.GetProperty("fileSha256").GetBytesFromBase64().AsSpan().SequenceEqual(hash))
                    throw new InvalidDataException("The saved-file receipt has the wrong length or SHA-256.");
                Interlocked.Exchange(ref _lastVerifiedAck, Stopwatch.GetTimestamp());
            }
            catch (Exception failure) when (attemptedCompletion && failure is not ClassicFileTransferRejectedException)
            { throw new FileDeliveryUnconfirmedException(failure); }
            return new(id, name, sent, Convert.ToHexStringLower(hash));
        }
        catch (Exception failure) when (attemptedMetadata && !attemptedCompletion && !_token.IsCancellationRequested &&
            failure is not ClassicFileTransferRejectedException)
        {
            // Only an admitted offer with no completion attempt can safely be
            // withdrawn. Never turn a missing disk receipt into a rejection.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_token);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await SendAsync(WebRtcAppSecurePacketType.FileTransfer, JsonSerializer.SerializeToUtf8Bytes(new
                {
                    version = 1, op = "cancel", transferId = id, message = "sender terminated before commit request"
                }), deadline.Token).ConfigureAwait(false);
            }
            catch (Exception notice) when (notice is OperationCanceledException or IOException or TimeoutException or InvalidOperationException)
            {
                throw new IOException("The WebRTC offer ended and its withdrawal could not be delivered.",
                    new AggregateException(failure, notice));
            }
            throw;
        }
        finally { _file.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _lifetime.Cancel(); _plane.MessageReceived -= Inbound; _input.Writer.TryComplete();
        await _file.WaitAsync().ConfigureAwait(false);
        _file.Release();
        // No writer can still reference the room keys on return.
        await _write.WaitAsync().ConfigureAwait(false);
        _write.Release();
        _lifetime.Dispose();
    }
}
