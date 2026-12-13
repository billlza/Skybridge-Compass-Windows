using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace Skybridge.WinClient.Services.RemoteControl;

/// One authenticated media UUID, socket and sample clock per screen invitation.
/// The relay address and credential come from this device's signaling role.
/// Only the local lease is renewed. The peer never chooses a UDP destination.
internal sealed class WebRtcDesktopAudio : IDisposable
{
    private readonly WebRtcDesktopLink _link;
    private readonly Func<CancellationToken, Task<DesktopMediaLease>> _request;
    private readonly BlockingCollection<byte[]>? _packets;
    private readonly RealtimeMediaPacketSender? _sender;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed record Pending(DesktopMediaLease Lease, TaskCompletionSource Confirmed);
    private Pending? _pending;
    private DesktopMediaLease? _active;
    private Socket? _socket;
    private ulong _nextSample;
    private int _running;
    internal RealtimeMediaPacketKeys Keys { get; }
    internal string MediaId { get; }
    internal CancellationToken Permission { get; }
    internal RemoteMediaEndpoint Signal => Current().Signal;
    internal long Rejected => Interlocked.Read(ref _rejected);
    private long _rejected;

    internal WebRtcDesktopAudio(WebRtcDesktopLink link, string id, bool sending, CancellationToken permission,
        RealtimeMediaPacketKeys keys, Func<CancellationToken, Task<DesktopMediaLease>> request)
    {
        _link = link;
        MediaId = id;
        Permission = permission;
        Keys = keys;
        _request = request;
        if (sending) _sender = new(keys);
        else _packets = new(32);
    }

    private DesktopMediaLease Current()
    {
        _link.RoomClosed.ThrowIfCancellationRequested();
        Permission.ThrowIfCancellationRequested();
        var lease = Volatile.Read(ref _active);
        if (lease is null || lease.Remaining <= TimeSpan.Zero)
            throw new InvalidOperationException("The desktop audio relay is not bound to a current lease.");
        return lease;
    }

    private async Task<DesktopMediaLease> LeaseAsync(CancellationToken token)
    {
        _link.RequireCurrent();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var lease = await _request(deadline.Token).ConfigureAwait(false);
            _link.RequireCurrent();
            deadline.Token.ThrowIfCancellationRequested();
            return lease;
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new TimeoutException("The local media service did not respond in time.", error); }
    }

    private static async Task<Socket> ConnectAsync(DesktopMediaLease lease, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            IPAddress[] candidates = IPAddress.TryParse(lease.Host, out var ip) ? [ip] :
                await Dns.GetHostAddressesAsync(lease.Host, deadline.Token).ConfigureAwait(false);
            var address = candidates.OrderBy(a => a.AddressFamily != AddressFamily.InterNetwork)
                .FirstOrDefault(a => DesktopMediaLease.ValidHost(a.ToString()))
                ?? throw new IOException("The local media service had no usable UDP address.");
            var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, lease.Port), deadline.Token).ConfigureAwait(false);
                return socket;
            }
            catch { socket.Dispose(); throw; }
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new TimeoutException("The audio relay route did not open in time.", error); }
    }

    internal async Task RunAsync(Func<CancellationToken, Task> exchange, CancellationToken token)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            throw new InvalidOperationException("Audio must be negotiated again for a new screen.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, Permission, _link.RoomClosed);
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            var first = await LeaseAsync(stop.Token).ConfigureAwait(false);
            using var socket = await ConnectAsync(first, stop.Token).ConfigureAwait(false);
            _socket = socket;
            async Task Present()
            {
                await _ready.Task.WaitAsync(stop.Token).ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                await exchange(stop.Token).ConfigureAwait(false);
            }
            var reader = ReadAsync(socket, stop.Token);
            var binding = MaintainAsync(socket, first, stop.Token);
            var operation = Present();
            await Task.WhenAny(reader, binding, operation).ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);
            var joined = Task.WhenAll(reader, binding, operation);
            try { await joined.ConfigureAwait(false); }
            catch (Exception) when (joined.Exception is { InnerExceptions.Count: > 1 } errors)
            { throw new AggregateException("The audio relay and desktop both failed.", errors.InnerExceptions); }
            catch (OperationCanceledException) when (operation.IsCompletedSuccessfully && joined.IsCanceled)
            {
                // The exchange ended normally. Both relay workers were cancelled by this owner.
            }
        }
        catch (OperationCanceledException) when (Permission.IsCancellationRequested &&
            !token.IsCancellationRequested && !_link.RoomClosed.IsCancellationRequested)
        { throw new InvalidOperationException("Desktop audio permission was withdrawn."); }
        finally
        {
            _socket = null;
            Volatile.Write(ref _active, null);
            Volatile.Write(ref _running, 2);
        }
    }

    private async Task MaintainAsync(Socket socket, DesktopMediaLease lease, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            _link.RequireCurrent();
            if (lease.Remaining <= TimeSpan.Zero) throw new IOException("The desktop audio lease expired.");
            var pending = new Pending(lease, new(TaskCreationOptions.RunContinuationsAsynchronously));
            Volatile.Write(ref _pending, pending);
            var frame = lease.BindMessage();
            try
            {
                using var bind = CancellationTokenSource.CreateLinkedTokenSource(token);
                bind.CancelAfter(TimeSpan.FromSeconds(2));
                if (await socket.SendAsync(frame, bind.Token).ConfigureAwait(false) != frame.Length)
                    throw new IOException("Incomplete relay binding.");
                await pending.Confirmed.Task.WaitAsync(bind.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            { throw new TimeoutException("The relay did not acknowledge this binding.", error); }
            finally
            {
                CryptographicOperations.ZeroMemory(frame);
                Volatile.Write(ref _pending, null);
            }
            var previous = Volatile.Read(ref _active);
            if (previous is not null && previous.Remaining <= TimeSpan.Zero)
                throw new IOException("The previous media lease expired during renewal.");
            Volatile.Write(ref _active, lease);
            _ready.TrySetResult();
            var untilRenewal = lease.Remaining - lease.RenewalMargin;
            if (untilRenewal > TimeSpan.Zero)
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, untilRenewal.TotalSeconds)), token).ConfigureAwait(false);
            if (lease.Remaining > lease.RenewalMargin + TimeSpan.FromMilliseconds(2)) continue;
            var remaining = lease.Remaining;
            if (remaining <= TimeSpan.Zero) throw new IOException("The desktop audio lease expired before renewal.");
            using var renewal = CancellationTokenSource.CreateLinkedTokenSource(token);
            renewal.CancelAfter(remaining);
            DesktopMediaLease next;
            try { next = await LeaseAsync(renewal.Token).ConfigureAwait(false); }
            catch (OperationCanceledException error) when (renewal.IsCancellationRequested && !token.IsCancellationRequested)
            { throw new TimeoutException("The previous audio lease expired during renewal.", error); }
            next.RequireRenewalOf(lease);
            lease = next;
        }
    }

    // The socket is connected to the locally issued relay. Keep one reader
    // throughout renewal so an acknowledgement cannot consume an Opus packet.
    private async Task ReadAsync(Socket socket, CancellationToken token)
    {
        var data = new byte[4097];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var n = await socket.ReceiveAsync(data, token).ConfigureAwait(false);
            if (n > 0 && data[0] == (byte)'{')
            {
                var pending = Volatile.Read(ref _pending);
                if (pending is null) { Interlocked.Increment(ref _rejected); continue; }
                if (n == data.Length) throw new InvalidDataException("Oversized relay receipt.");
                using var result = JsonDocument.Parse(data.AsMemory(0, n));
                pending.Lease.Confirm(result.RootElement);
                pending.Confirmed.TrySetResult();
                continue;
            }
            if (_packets is null || Volatile.Read(ref _active) is null ||
                n <= RealtimeMediaPacketCodec.HeaderLength + RealtimeMediaPacketCodec.TagLength ||
                n > DesktopMediaLease.PacketLimit)
            {
                Interlocked.Increment(ref _rejected);
                continue;
            }
            if (!_packets.TryAdd(data.AsSpan(0, n).ToArray()))
                throw new IOException("The desktop audio consumer fell behind the relay.");
        }
    }

    internal int ReadPacket(byte[] packet, int timeoutMs, CancellationToken token)
    {
        var packets = _packets ?? throw new InvalidOperationException("The sending direction cannot render media.");
        Current();
        if (!packets.TryTake(out var next, timeoutMs, token)) return 0;
        Current();
        next.CopyTo(packet, 0);
        return next.Length;
    }

    internal async ValueTask SendAsync(WindowsOpusAudioFrame frame, string mode, CancellationToken token)
    {
        var output = _sender ?? throw new InvalidOperationException("The viewing direction cannot publish media.");
        token.ThrowIfCancellationRequested();
        _link.RequireCurrent();
        Current();
        WindowsOpusAudioEncoder.ValidateMode(mode);
        var socket = _socket ?? throw new InvalidOperationException("The relay has closed.");
        if (frame.SamplesPerChannel != WindowsOpusAudioEncoder.SamplesPerChannel ||
            frame.TimestampSamples < _nextSample || frame.TimestampSamples > ulong.MaxValue - WindowsOpusAudioEncoder.SamplesPerChannel)
            throw new InvalidDataException("Invalid desktop audio sample clock.");
        var packet = output.SealNext(frame.Payload, frame.TimestampSamples, mode == "high-fidelity" ? (ushort)2 : (ushort)1);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, Permission, _link.RoomClosed);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            if (await socket.SendAsync(packet, deadline.Token).ConfigureAwait(false) != packet.Length)
                throw new IOException("The relay did not receive a complete datagram.");
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested &&
            !Permission.IsCancellationRequested && !_link.RoomClosed.IsCancellationRequested)
        { throw new TimeoutException("Desktop audio delivery timed out.", error); }
        _nextSample = frame.TimestampSamples + (ulong)frame.SamplesPerChannel;
    }

    public void Dispose()
    {
        int previous;
        do
        {
            previous = Volatile.Read(ref _running);
            if (previous == 3) return;
            if (previous == 1) throw new InvalidOperationException("Join the relay before releasing the desktop media keys.");
        } while (Interlocked.CompareExchange(ref _running, 3, previous) != previous);
        _packets?.Dispose();
        _sender?.Dispose();
        Keys.Dispose();
    }
}
