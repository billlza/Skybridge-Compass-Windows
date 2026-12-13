using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Concentus;

namespace Skybridge.WinClient.Services.RemoteControl;

/// One authenticated 48 kHz stereo Opus stream. The sender can transmit
/// redundant copies, but a consumed sequence must never reach the device twice.
internal sealed class DesktopAudioPlayout : IDisposable
{
    private readonly IOpusDecoder _decoder;
    private readonly SortedDictionary<ulong, RealtimeMediaOpenedPacket> _pending = [];
    private readonly ushort _mode;
    private readonly TimeSpan _delay;
    private readonly int _capacity;
    private static readonly TimeSpan PacketTime = TimeSpan.FromMilliseconds(20);
    private ulong? _next;
    private ulong? _lastTimestamp;
    private TimeSpan _due;
    private bool _primeAfterFocus;
    internal int Buffered => _pending.Count;
    internal long LateOrDuplicate { get; private set; }
    internal long Concealed { get; private set; }
    internal long Discarded { get; private set; }

    internal DesktopAudioPlayout(string mode)
    {
        WindowsOpusAudioEncoder.ValidateMode(mode);
        // The same 40/100 ms and 140/360 ms target/maximum profiles as the desktop peers.
        (_mode, _delay, _capacity) = mode == "low-latency"
            ? ((ushort)1, TimeSpan.FromMilliseconds(40), 5)
            : ((ushort)2, TimeSpan.FromMilliseconds(140), 18);
        _decoder = OpusCodecFactory.CreateDecoder(WindowsOpusAudioEncoder.SampleRate, WindowsOpusAudioEncoder.Channels);
    }

    // Takes ownership of the decrypted payload, including on rejection.
    internal bool Enqueue(RealtimeMediaOpenedPacket packet, TimeSpan now)
    {
        bool retained = false;
        try
        {
            if (packet.Flags != _mode || packet.Payload.Length is < 1 or > WindowsOpusAudioEncoder.MaxPacketBytes ||
                packet.Sequence == ulong.MaxValue || packet.TimestampSamples > ulong.MaxValue - WindowsOpusAudioEncoder.SamplesPerChannel)
                throw new InvalidDataException("Authenticated system audio differs from the negotiated profile.");
            if (packet.Sequence < _next || _pending.ContainsKey(packet.Sequence))
            {
                LateOrDuplicate++;
                return false;
            }
            if (_pending.Count == _capacity)
            {
                var oldest = _pending.First();
                if (packet.Sequence < oldest.Key) { LateOrDuplicate++; return false; }
                _pending.Remove(oldest.Key);
                CryptographicOperations.ZeroMemory(oldest.Value.Payload);
                _next = oldest.Key + 1;
                Discarded++;
                _decoder.ResetState();
            }
            if (_pending.Count == 0 && (_primeAfterFocus || _next is null || now - _due > PacketTime * _capacity))
            {
                _due = now + _delay;
                _primeAfterFocus = false;
            }
            _pending.Add(packet.Sequence, packet);
            retained = true;
            return true;
        }
        finally { if (!retained) CryptographicOperations.ZeroMemory(packet.Payload); }
    }

    internal bool TryRead(TimeSpan now, Span<byte> pcm)
    {
        if (pcm.Length != WindowsOpusAudioEncoder.InterleavedSamples * sizeof(float))
            throw new ArgumentException("Audio output requires one complete stereo packet.", nameof(pcm));
        if (_pending.Count == 0 || now < _due) return false;
        var first = _pending.First();
        var expected = _next ?? first.Key;
        if (first.Key < expected) throw new InvalidDataException("Out-of-order desktop playout queue.");
        if (first.Key - expected > (ulong)_capacity)
        {
            // A long interruption must not create unbounded concealment work.
            _decoder.ResetState();
            expected = first.Key;
            Discarded++;
        }
        var missing = first.Key != expected;
        byte[] data;
        if (missing)
        {
            // Only conceal a confirmed hole. Never invent a silent tail.
            data = [];
            Concealed++;
        }
        else
        {
            _pending.Remove(first.Key);
            data = first.Value.Payload;
        }
        try
        {
            if (!missing)
            {
                if (_lastTimestamp is ulong last && first.Value.TimestampSamples < last + WindowsOpusAudioEncoder.SamplesPerChannel)
                    throw new InvalidDataException("The system audio sample clock regressed.");
                _lastTimestamp = first.Value.TimestampSamples;
            }
            var samples = MemoryMarshal.Cast<byte, float>(pcm);
            int written = _decoder.Decode(data.AsSpan(), samples, WindowsOpusAudioEncoder.SamplesPerChannel, false);
            if (written != WindowsOpusAudioEncoder.SamplesPerChannel)
                throw new InvalidDataException("The desktop Opus frame did not contain 20 ms of audio.");
            foreach (var sample in samples)
                if (!float.IsFinite(sample)) throw new InvalidDataException("Opus decoder returned a nonfinite sample.");
            _next = expected + 1;
            _due += PacketTime;
            if (now - _due > PacketTime * _capacity) _due = now + PacketTime;
            return true;
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    // Release native playback without resetting this session's media counters.
    // Already authenticated packets must not sound when the host regains focus.
    internal void DiscardBuffered()
    {
        if (_pending.Count != 0)
        {
            var last = _pending.Last();
            _next = last.Key + 1;
            _lastTimestamp = Math.Max(_lastTimestamp ?? 0UL, last.Value.TimestampSamples);
            Discarded += _pending.Count;
            ClearPending();
        }
        _primeAfterFocus = true;
        _decoder.ResetState();
    }

    private void ClearPending()
    {
        foreach (var queued in _pending.Values) CryptographicOperations.ZeroMemory(queued.Payload);
        _pending.Clear();
    }

    public void Dispose()
    {
        ClearPending();
        _decoder.Dispose();
    }
}
