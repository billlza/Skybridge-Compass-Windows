using System;

namespace Skybridge.WinClient.Services;

/// The Mac setting is the weight of the previous observation. Carry history
/// only between consecutive live snapshots of the same service and signer.
public static class WindowsSignalSmoother
{
    private static volatile float _alpha = 0.6f; // matches SkyBridgeSettings.SignalStrengthAlpha default

    public static double Alpha
    {
        get => _alpha;
        set
        {
            if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
            _alpha = (float)Math.Clamp(value, 0.1, 0.95);
        }
    }

    internal static double Update(double? previous, double sample) =>
        Update(previous, sample, Alpha);

    private static double Update(double? previous, double sample, double alpha)
    {
        if (!double.IsFinite(sample)) throw new ArgumentOutOfRangeException(nameof(sample));
        return previous is { } value ? alpha * value + (1.0 - alpha) * sample : sample;
    }

    /// <summary>An EMA accumulator that reads the live <see cref="Alpha"/> on every push.</summary>
    public sealed class Channel
    {
        private double? _value;

        /// <summary>Feed one raw sample; returns the smoothed output. The first sample seeds the EMA.</summary>
        public double Push(double sample)
        {
            _value = Update(_value, sample);
            return _value.Value;
        }

        /// <summary>The current smoothed value (null until the first Push).</summary>
        public double? Current => _value;

        /// <summary>Reset the accumulator (next Push re-seeds).</summary>
        public void Reset() => _value = null;
    }
}
