namespace Skybridge.WinClient.Services.RemoteControl;

/// <summary>Monotonic pacing of encoded video. Input, consent, clipboard and
/// other traffic never wait behind a video budget.</summary>
internal sealed class DesktopFrameDelivery
{
    private readonly DesktopStreamPreferences _preferences;
    private readonly TimeSpan _frameInterval;
    private readonly int _ceiling;
    private TimeSpan _next, _window, _busy;
    private int _samples;
    internal int Bitrate { get; private set; }

    internal DesktopFrameDelivery(DesktopStreamPreferences preferences, int framesPerSecond, int target)
    {
        if (framesPerSecond is < 1 or > 120) throw new ArgumentOutOfRangeException(nameof(framesPerSecond));
        if (target is < 64_000 or > 150_000_000) throw new ArgumentOutOfRangeException(nameof(target));
        _preferences = preferences;
        _ceiling = preferences.BandwidthBitsPerSecond == 0 ? target : Math.Min(target, preferences.BandwidthBitsPerSecond);
        Bitrate = _ceiling;
        _frameInterval = TimeSpan.FromSeconds(1d / framesPerSecond);
    }

    internal TimeSpan Delay(TimeSpan now) => now < _next ? _next - now : TimeSpan.Zero;

    internal void Delivered(TimeSpan started, TimeSpan ended, int videoBytes)
    {
        if (started < _window || ended < started || videoBytes <= 0)
            throw new InvalidDataException("Invalid desktop delivery measurement.");
        var elapsed = ended - started;
        var limit = _preferences.BandwidthBitsPerSecond;
        // Charge a complete frame, with no accumulated credit across idle time.
        _next = limit == 0 ? started :
            started + TimeSpan.FromTicks((videoBytes * 8L * TimeSpan.TicksPerSecond + limit - 1) / limit);
        if (_preferences.AdaptiveDelivery && elapsed > _frameInterval)
        {
            var after = ended + TimeSpan.FromTicks(Math.Min(elapsed.Ticks, TimeSpan.TicksPerMillisecond * 250));
            if (after > _next) _next = after;
        }
        if (!_preferences.AdaptiveBitrate) return;
        _samples++;
        _busy += elapsed;
        var length = ended - _window;
        if (length < TimeSpan.FromSeconds(2) || _samples < 3) return;

        var fraction = _busy.TotalSeconds / length.TotalSeconds;
        if (fraction > 0.7) Bitrate = Math.Max((Bitrate * 3 + 3) / 4, Math.Min(250_000, _ceiling));
        else if (fraction < 0.25) Bitrate = Math.Min(Bitrate + _ceiling / 8, _ceiling);
        _window = ended;
        _busy = TimeSpan.Zero;
        _samples = 0;
    }
}
