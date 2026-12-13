using System.Security.Cryptography;
using System.Threading.Channels;

namespace Skybridge.WinClient.Services.RemoteControl;

/// One explicitly selected direction on an authenticated, ordered WebRTC room.
/// Does not own the room's keys, replay window, file transfer or heartbeat.
internal sealed class WebRtcDesktopLink : IDisposable
{
    private const int MaximumQueuedBytes = 16 * 1024 * 1024;
    private readonly Channel<Packet> _packets = Channel.CreateBounded<Packet>(16);
    private readonly Action<WebRtcDesktopLink> _release;
    private readonly Func<WebRtcAppSecurePacketType, byte[], CancellationToken, Action, Task> _send;
    private readonly Action _requireCurrent;
    private readonly Func<WebRtcDesktopLink, string, bool, WebRtcDesktopAudio>? _openAudio;
    private readonly object _gate = new();
    private int _queuedBytes;
    private ulong _lastControl, _lastVideo;
    private bool _disposed;
    private Exception? _fault;
    internal CancellationToken RoomClosed { get; }
    internal WindowsWebRtcFileRecipient Peer { get; }
    internal RemoteControlPairingMaterial Local { get; }

    internal sealed record Packet(WebRtcAppSecurePacketType Type, byte[] Payload) : IDisposable
    {
        public void Dispose() => CryptographicOperations.ZeroMemory(Payload);
    }

    internal WebRtcDesktopLink(WindowsWebRtcFileRecipient peer, RemoteControlPairingMaterial local,
        CancellationToken roomClosed, Action requireCurrent, Action<WebRtcDesktopLink> release,
        Func<WebRtcAppSecurePacketType, byte[], CancellationToken, Action, Task> send,
        Func<WebRtcDesktopLink, string, bool, WebRtcDesktopAudio>? openAudio = null)
    {
        _openAudio = openAudio;
        Peer = peer;
        Local = local;
        RoomClosed = roomClosed;
        _requireCurrent = requireCurrent;
        _release = release;
        _send = send;
    }

    // The authenticated room reader must never block on display or native
    // clipboard I/O. An overrun retires this stream, never an arbitrary frame.
    internal void Deliver(WebRtcAppSecureOpenedPayload packet)
    {
        lock (_gate)
        {
            if (_disposed || RoomClosed.IsCancellationRequested || _fault is not null) return;
            ref var last = ref (packet.PacketType == WebRtcAppSecurePacketType.RemoteControl ? ref _lastControl : ref _lastVideo);
            if (packet.PacketType is not (WebRtcAppSecurePacketType.RemoteControl or WebRtcAppSecurePacketType.RemoteDesktop) ||
                packet.Payload.Length is 0 or > WebRtcProductFramedPlane.MaximumPayload || last >= packet.Counter)
            {
                Fail(new InvalidDataException("The desktop stream changed lanes or moved backwards."));
                return;
            }
            last = packet.Counter;
            if (packet.Payload.Length <= MaximumQueuedBytes - _queuedBytes)
            {
                var copy = new Packet(packet.PacketType, packet.Payload.ToArray());
                if (_packets.Writer.TryWrite(copy))
                {
                    _queuedBytes += copy.Payload.Length;
                    return;
                }
                copy.Dispose();
            }
            Fail(new IOException("The WebRTC desktop consumer fell behind."));
        }
    }

    private void Fail(Exception error)
    {
        _fault = error;
        _packets.Writer.TryComplete(error);
        Drain();
    }

    private void Drain()
    {
        while (_packets.Reader.TryRead(out var queued))
        {
            _queuedBytes -= queued.Payload.Length;
            queued.Dispose();
        }
    }

    internal WebRtcDesktopAudio OpenAudio(string id, bool sending)
    {
        RequireCurrent();
        return _openAudio?.Invoke(this, id, sending)
            ?? throw new NotSupportedException("This room has no local media service.");
    }

    private void RequireRoom()
    {
        RoomClosed.ThrowIfCancellationRequested();
        _requireCurrent();
        lock (_gate) ObjectDisposedException.ThrowIf(_disposed, this);
    }

    internal void RequireCurrent()
    {
        RequireRoom();
        lock (_gate)
            if (_fault is not null) throw new IOException("The WebRTC desktop stopped.", _fault);
    }

    // Even when the presentation queue is full, release the peer's capture.
    // This operation can only send a stop to the original authorized room.
    internal Task StopScreenAsync() => SendAsync(WebRtcAppSecurePacketType.RemoteControl,
        RemoteControlWire.EncodeMessage("streamConfiguration", WebRtcDesktopWire.Stop()), RoomClosed, null, RequireRoom);

    internal Task<bool> WaitForPacketAsync(CancellationToken token) =>
        _packets.Reader.WaitToReadAsync(token).AsTask();

    internal int PendingMessages => _packets.Reader.Count;

    internal void RequireQuiet()
    {
        RequireCurrent();
        if (PendingMessages != 0)
            throw new InvalidDataException("The viewer sent data before screen approval.");
    }

    internal async Task<Packet> ReadAsync(CancellationToken token)
    {
        RequireCurrent();
        var packet = await _packets.Reader.ReadAsync(token).ConfigureAwait(false);
        lock (_gate) _queuedBytes -= packet.Payload.Length;
        try
        {
            RequireCurrent();
            return packet;
        }
        catch
        {
            packet.Dispose();
            throw;
        }
    }

    internal Task SendControlAsync<T>(string type, T message, CancellationToken token, Action? admit = null)
    {
        RequireCurrent();
        return SendAsync(WebRtcAppSecurePacketType.RemoteControl, RemoteControlWire.EncodeMessage(type, message), token, admit, RequireCurrent);
    }

    internal Task SendPictureAsync(byte[] message, CancellationToken token, Action admit) =>
        SendAsync(WebRtcAppSecurePacketType.RemoteDesktop, message, token, admit, RequireCurrent);

    private async Task SendAsync(WebRtcAppSecurePacketType type, byte[] message, CancellationToken token, Action? admit, Action requireAccess)
    {
        try
        {
            requireAccess();
            if (message.Length is 0 or > WebRtcProductFramedPlane.MaximumPayload - 128)
                throw new InvalidDataException("WebRTC desktop message is outside the carrier budget.");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(RoomClosed, token);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await _send(type, message, limit.Token, () =>
                {
                    limit.Token.ThrowIfCancellationRequested();
                    requireAccess();
                    admit?.Invoke();
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested && !RoomClosed.IsCancellationRequested)
            {
                throw new TimeoutException("Desktop data was not admitted to the room in time.", error);
            }
        }
        finally { CryptographicOperations.ZeroMemory(message); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _packets.Writer.TryComplete();
            Drain();
        }
        _release(this);
    }
}
