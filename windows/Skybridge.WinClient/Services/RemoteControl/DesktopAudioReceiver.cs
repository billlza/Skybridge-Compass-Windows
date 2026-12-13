using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Skybridge.WinClient.Services.Audio;

namespace Skybridge.WinClient.Services.RemoteControl;

internal interface IDesktopAudioOutput : IDisposable
{
    void Render(byte[] pcm, bool moreBuffered, CancellationToken token);
}

/// The output is selected explicitly and opened on the same thread that
/// submits, stops and disposes WASAPI. Never change the shared mix format.
internal sealed class WindowsDesktopAudioOutput : IDesktopAudioOutput
{
    private const int FrameBytes = sizeof(float) * WindowsOpusAudioEncoder.Channels;
    private readonly ExactPcmOutput _output;
    private bool _started;

    [SupportedOSPlatform("windows")]
    internal WindowsDesktopAudioOutput(AudioOutputEndpoint selected)
        : this(WindowsPcmDevice.Open(selected.EndpointId)) { }

    internal WindowsDesktopAudioOutput(IExactPcmDevice device)
    {
        var format = new ExactPcmFormat(48_000, 2, 32, 32, true, 3);
        _output = ExactPcmOutput.Open(device, format,
            3 * WindowsOpusAudioEncoder.SamplesPerChannel, mode: AudioPcmMode.SystemMixer);
    }

    public void Render(byte[] pcm, bool moreBuffered, CancellationToken token)
    {
        if (pcm.Length != FrameBytes * WindowsOpusAudioEncoder.SamplesPerChannel)
            throw new InvalidDataException("Incomplete desktop output packet.");
        int offset = 0;
        while (offset < pcm.Length)
        {
            token.ThrowIfCancellationRequested();
            var available = _started ? _output.WaitForBuffer(TimeSpan.FromSeconds(1), token) :
                checked((uint)(_output.BufferFrames - _output.SubmittedFrames));
            if (available == 0) throw new IOException("The desktop output could not be primed.");
            var length = Math.Min(checked((int)available * FrameBytes), pcm.Length - offset);
            _output.Submit(pcm, offset, length);
            offset += length;
            // A notification can consist of one short packet. Never wait
            // for unrelated future audio to release a complete sample block.
            if (!_started && (!moreBuffered || _output.SubmittedFrames >= WindowsOpusAudioEncoder.SamplesPerChannel * 2))
            {
                _output.Start();
                _started = true;
            }
        }
    }

    public void Dispose() => _output.Dispose();
}

internal sealed record DesktopAudioChoice(
    string Mode, CancellationToken Permission, Func<IDesktopAudioOutput> OpenOutput);

internal sealed record DesktopAudioRoute(IPAddress Local, IPAddress Peer, DesktopAudioChoice Choice);

/// One selected output per authenticated stream. A direct socket accepts only
/// the control peer. A room uses the connected local-role relay instead.
internal sealed class DesktopAudioReceiver : IDisposable
{
    private readonly DesktopAudioChoice _choice;
    private readonly Socket? _socket;
    private readonly IPAddress? _peer;
    private readonly WebRtcDesktopAudio? _relay;
    private readonly RealtimeMediaPacketKeys _keys;
    private readonly string _session;
    private readonly ManualResetEventSlim _activated = new();
    private readonly TaskCompletionSource _prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _state;
    private sealed record OutputChange(bool Audible, TaskCompletionSource Completion);
    private OutputChange? _change;

    internal Task SetAudibleAsync(bool audible, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _choice.Permission.ThrowIfCancellationRequested();
        if (_relay is not null || !_activated.IsSet || Volatile.Read(ref _state) != 1)
            throw new InvalidOperationException("Only an approved direct audio session can change focus.");
        var next = new OutputChange(audible, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (Interlocked.CompareExchange(ref _change, next, null) is not null)
            throw new InvalidOperationException("An output transition is already in progress.");
        if (Volatile.Read(ref _state) != 1 && ReferenceEquals(Interlocked.CompareExchange(ref _change, null, next), next))
            next.Completion.TrySetCanceled();
        return next.Completion.Task.WaitAsync(token);
    }

    // Only the output thread opens and releases the selected endpoint. It keeps
    // the same socket and playout history while the host runs in the background.
    private void ApplyOutputChange(ref IDesktopAudioOutput? sink, DesktopAudioPlayout queue, CancellationToken token)
    {
        var change = Volatile.Read(ref _change);
        if (change is null) return;
        try
        {
            if (change.Audible == (sink is not null))
                throw new InvalidOperationException("The output is already in the requested state.");
            SetReceiving(false);
            if (change.Audible)
            {
                token.ThrowIfCancellationRequested();
                _choice.Permission.ThrowIfCancellationRequested();
                sink = _choice.OpenOutput();
            }
            else
            {
                var current = sink ?? throw new InvalidOperationException("Missing active output.");
                sink = null;
                current.Dispose();
            }
            queue.DiscardBuffered();
            Interlocked.Exchange(ref _change, null);
            change.Completion.TrySetResult();
        }
        catch (Exception error)
        {
            change.Completion.TrySetException(error);
            throw;
        }
    }
    private long _rejected, _delivered;
    private bool _receiving;
    internal bool Receiving => Volatile.Read(ref _receiving);
    internal event Action? ActivityChanged;

    private void SetReceiving(bool value)
    {
        if (Receiving == value) return;
        Volatile.Write(ref _receiving, value);
        ActivityChanged?.Invoke();
    }

    internal long Rejected => Interlocked.Read(ref _rejected);
    internal long Delivered => Interlocked.Read(ref _delivered);
    internal RemoteMediaEndpoint Endpoint { get; }

    private static void RequireOutput(DesktopAudioChoice choice)
    {
        ArgumentNullException.ThrowIfNull(choice.OpenOutput);
        WindowsOpusAudioEncoder.ValidateMode(choice.Mode);
        if (!choice.Permission.CanBeCanceled || choice.Permission.IsCancellationRequested)
            throw new InvalidOperationException("Enable desktop audio and UDP before requesting sound.");
    }

    internal DesktopAudioReceiver(WebRtcDesktopAudio relay, DesktopAudioChoice choice)
    {
        RequireOutput(choice);
        if (choice.Permission != relay.Permission)
            throw new InvalidOperationException("The audio setting changed after the device was selected.");
        _choice = choice;
        _relay = relay;
        _session = relay.MediaId;
        _keys = relay.Keys;
        Endpoint = relay.Signal;
    }

    internal DesktopAudioReceiver(ProductSessionKeys keys, IPAddress local, IPAddress peer, DesktopAudioChoice choice)
    {
        RequireOutput(choice);
        if (local.AddressFamily != peer.AddressFamily || local.Equals(IPAddress.Any) || local.Equals(IPAddress.IPv6Any) ||
            peer.Equals(IPAddress.Any) || peer.Equals(IPAddress.IPv6Any) || local.IsIPv6Multicast || peer.IsIPv6Multicast)
            throw new InvalidDataException("Desktop audio requires a direct control interface and an authenticated IP peer.");
        _choice = choice;
        _peer = peer;
        _session = keys.SessionId;
        _socket = new Socket(local.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            _socket.ExclusiveAddressUse = true;
            _socket.Blocking = false;
            _socket.Bind(new IPEndPoint(local, 0));
            var bound = _socket.LocalEndPoint as IPEndPoint ?? throw new IOException("No desktop audio address was bound.");
            Endpoint = new(bound.Address.ToString(), bound.Port);
            _keys = RealtimeMediaPacketCodec.DeriveReceiveKeys(keys);
        }
        catch { _socket.Dispose(); throw; }
    }

    internal RemoteStreamConfiguration Attach(RemoteStreamConfiguration request)
    {
        _choice.Permission.ThrowIfCancellationRequested();
        if (request.ScreenFrameTransport != (_relay is null ? "sbrf-v1" : WebRtcDesktopWire.Transport) || request.IsStop)
            throw new InvalidDataException("Desktop audio belongs to another session.");
        return request with
        {
            AudioRedirectionEnabled = true, AudioTransport = "pqc-media-v1", MediaSessionId = _session,
            MediaAudioEndpoint = Endpoint, AudioSampleRate = 48_000, AudioChannelCount = 2,
            AudioMode = _choice.Mode, MediaFallbackPolicy = "fail-fast", CompatibilityAudioFallbackEnabled = false,
            NativeAudioTrackEnabled = false
        };
    }

    internal void Activate()
    {
        _choice.Permission.ThrowIfCancellationRequested();
        if (!_prepared.Task.IsCompletedSuccessfully || Volatile.Read(ref _state) != 1)
            throw new InvalidOperationException("The desktop audio output is not prepared.");
        _activated.Set();
    }

    internal async Task RunAsync(Func<CancellationToken, Task> control, CancellationToken token,
        Action<Exception> reportStartupFailure)
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            throw new InvalidOperationException("A desktop audio receiver can only be used once.");
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(token, _choice.Permission);
        try
        {
            var worker = Task.Factory.StartNew(() => RunOutput(owner.Token), CancellationToken.None,
                TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
            async Task View()
            {
                try { await _prepared.Task.WaitAsync(TimeSpan.FromSeconds(7), owner.Token).ConfigureAwait(false); }
                catch (TimeoutException error)
                {
                    // Surface the deadline before joining the thread that owns the
                    // device. A late native open must still close on that thread.
                    var failure = new TimeoutException("The desktop output did not open in time.", error);
                    reportStartupFailure(failure);
                    throw failure;
                }
                await control(owner.Token).ConfigureAwait(false);
            }
            var viewing = View();
            await Task.WhenAny(worker, viewing).ConfigureAwait(false);
            await owner.CancelAsync().ConfigureAwait(false);
            var both = Task.WhenAll(viewing, worker);
            try { await both.ConfigureAwait(false); }
            catch (Exception) when (both.Exception is { InnerExceptions.Count: > 1 } failures)
            { throw new AggregateException("The desktop and audio workers failed.", failures.InnerExceptions); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && _choice.Permission.IsCancellationRequested)
            { throw new InvalidOperationException("Desktop audio permission was withdrawn."); }
        }
        finally
        {
            Volatile.Write(ref _receiving, false);
            Volatile.Write(ref _state, 2);
            Interlocked.Exchange(ref _change, null)?.Completion.TrySetCanceled();
        }
    }

    private void RunOutput(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var queue = new DesktopAudioPlayout(_choice.Mode);
        IDesktopAudioOutput? sink = _choice.OpenOutput();
        Exception? failure = null;
        try
        {
            token.ThrowIfCancellationRequested();
            _prepared.TrySetResult();
            _activated.Wait(token);
            Pump(ref sink, queue, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            try { sink?.Dispose(); }
            catch (Exception close) when (failure is not null)
            { throw new AggregateException("Audio delivery and release both failed.", failure, close); }
        }
    }

    private void Pump(ref IDesktopAudioOutput? sink, DesktopAudioPlayout queue, CancellationToken token)
    {
        const int limit = RealtimeMediaPacketCodec.HeaderLength + RealtimeMediaPacketCodec.MaximumPayloadBytes +
            RealtimeMediaPacketCodec.TagLength;
        var packet = new byte[limit + 1];
        var pcm = new byte[WindowsOpusAudioEncoder.InterleavedSamples * sizeof(float)];
        var clock = Stopwatch.StartNew();
        var lastAudio = TimeSpan.Zero;
        EndPoint? source = _peer is null ? null : new IPEndPoint(_peer, 0);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                ApplyOutputChange(ref sink, queue, token);
                var now = clock.Elapsed;
                // WASAPI may produce no packets while the host is quiet. The
                // control channel owns the desktop lifetime, not an idle UDP path.
                if (Receiving && now - lastAudio >= TimeSpan.FromSeconds(6)) SetReceiving(false);
                if (sink is not null && queue.TryRead(now, pcm))
                {
                    token.ThrowIfCancellationRequested();
                    sink.Render(pcm, queue.Buffered > 0, token);
                    Interlocked.Increment(ref _delivered);
                    continue;
                }
                var waitMs = queue.Buffered == 0 ? 50 : 5;
                int n;
                if (_relay is not null)
                {
                    n = _relay.ReadPacket(packet, waitMs, token);
                    if (n == 0) continue;
                }
                else
                {
                    if (_socket is null || source is null) throw new InvalidOperationException("Missing direct audio path.");
                    if (!_socket.Poll(waitMs * 1000, SelectMode.SelectRead)) continue;
                    try { n = _socket.ReceiveFrom(packet, SocketFlags.None, ref source); }
                    catch (SocketException error) when (error.SocketErrorCode == SocketError.WouldBlock) { continue; }
                    catch (SocketException error) when (error.SocketErrorCode == SocketError.MessageSize)
                    { Interlocked.Increment(ref _rejected); continue; }
                    if (n > limit || source is not IPEndPoint remote || !remote.Address.Equals(_peer))
                    { Interlocked.Increment(ref _rejected); continue; }
                }
                RealtimeMediaOpenedPacket opened;
                try { opened = RealtimeMediaPacketCodec.Open(packet.AsSpan(0, n), _keys); }
                catch (ProductSecureEnvelopeException) { Interlocked.Increment(ref _rejected); continue; }
                now = clock.Elapsed;
                if (queue.Enqueue(opened, now))
                {
                    if (sink is null)
                    {
                        queue.DiscardBuffered();
                        continue;
                    }
                    lastAudio = now;
                    SetReceiving(true);
                }
                else Interlocked.Increment(ref _rejected);
            }
        }
        finally { CryptographicOperations.ZeroMemory(pcm); }
    }

    public void Dispose()
    {
        while (true)
        {
            int state = Volatile.Read(ref _state);
            if (state == 1) throw new InvalidOperationException("Await the desktop audio owner before releasing its keys.");
            if (state == 3) return;
            if (Interlocked.CompareExchange(ref _state, 3, state) == state) break;
        }
        if (_relay is null) _keys.Dispose();
        _activated.Dispose();
        _socket?.Dispose();
    }
}
