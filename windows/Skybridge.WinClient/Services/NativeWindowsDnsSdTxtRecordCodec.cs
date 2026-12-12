using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Text;

namespace Skybridge.WinClient.Services;

internal static class NativeWindowsDnsSdTxtRecordCodec
{
    internal const int MaxTxtRecordBytes = 4096;
    internal const int MaxTxtKeyBytes = 64;
    internal const int MaxTxtValueBytes = 1024;
    internal const int MaxTxtProperties = 64;

    public static bool TrySerialize(
        IReadOnlyList<KeyValuePair<string, string>> properties,
        out string txtRecord,
        out string error)
    {
        ArgumentNullException.ThrowIfNull(properties);

        txtRecord = "";
        error = "";
        if (properties.Count == 0)
        {
            return true;
        }

        if (properties.Count > MaxTxtProperties)
        {
            error = $"DNS-SD TXT property count exceeds {MaxTxtProperties}.";
            return false;
        }

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var parts = new List<string>(properties.Count);
        foreach (var property in properties)
        {
            var key = property.Key ?? "";
            var trimmedKey = key.Trim();
            if (key.Length == 0)
            {
                error = "DNS-SD TXT key is empty.";
                return false;
            }

            if (!StringComparer.Ordinal.Equals(key, trimmedKey))
            {
                error = $"DNS-SD TXT key '{trimmedKey}' contains leading or trailing whitespace.";
                return false;
            }

            if (Encoding.UTF8.GetByteCount(key) > MaxTxtKeyBytes)
            {
                error = $"DNS-SD TXT key '{key}' exceeds {MaxTxtKeyBytes} bytes.";
                return false;
            }

            if (ContainsTxtKeySeparatorOrControl(key))
            {
                error = $"DNS-SD TXT key '{key}' contains a separator or control character.";
                return false;
            }

            if (!seenKeys.Add(key))
            {
                error = $"DNS-SD TXT key '{key}' is duplicated.";
                return false;
            }

            var value = property.Value ?? "";
            if (Encoding.UTF8.GetByteCount(value) > MaxTxtValueBytes)
            {
                error = $"DNS-SD TXT value for '{key}' exceeds {MaxTxtValueBytes} bytes.";
                return false;
            }

            if (ContainsTxtValueSeparatorOrControl(value))
            {
                error = $"DNS-SD TXT value for '{key}' contains a separator or control character.";
                return false;
            }

            parts.Add($"{key}={value}");
        }

        var serialized = string.Join(";", parts);
        if (Encoding.UTF8.GetByteCount(serialized) > MaxTxtRecordBytes)
        {
            error = $"DNS-SD TXT record exceeds {MaxTxtRecordBytes} bytes.";
            return false;
        }

        txtRecord = serialized;
        return true;
    }

    private static bool ContainsTxtKeySeparatorOrControl(string value) =>
        value.Any(character => (character is ';' or '=') || char.IsControl(character));

    private static bool ContainsTxtValueSeparatorOrControl(string value) =>
        value.Any(character => character == ';' || char.IsControl(character));
}

/// Display-only measurements advertised by the peer. They do not affect its
/// identity, authorization, chosen transport, or the local radio status.
internal readonly record struct AdvertisedSignal(double Percent, int? RssiDbm)
{
    internal static AdvertisedSignal? Read(string validatedTxt)
    {
        string? rssi = null, strength = null, unit = null;
        foreach (var pair in validatedTxt.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = pair.IndexOf('=');
            if (separator <= 0) continue;
            var value = pair[(separator + 1)..].Trim();
            if (value.Length == 0) continue;
            switch (pair[..separator].Trim().ToLowerInvariant())
            {
                case "rssi" or "wifirssi" or "wifi_rssi":
                    if (rssi is not null && !StringComparer.OrdinalIgnoreCase.Equals(rssi, value)) return null;
                    rssi = value;
                    break;
                case "signalstrength" or "signal_strength" or "signal" or "signalpercent" or
                     "signal_percent" or "signalfraction" or "signal_fraction":
                    if (strength is not null && !StringComparer.Ordinal.Equals(strength, value)) return null;
                    strength = value;
                    break;
                case "signalunit" or "signal_unit":
                    if (unit is not null && !StringComparer.OrdinalIgnoreCase.Equals(unit, value)) return null;
                    unit = value;
                    break;
            }
        }
        static bool Number(string? raw, out double value) =>
            double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
        if (rssi?.EndsWith("dBm", StringComparison.OrdinalIgnoreCase) == true) rssi = rssi[..^3].Trim();
        int? dbm = Number(rssi, out var raw) && raw is >= -127 and <= -1
            ? (int)Math.Round(raw, MidpointRounding.AwayFromZero) : null;
        if (strength?.EndsWith('%') == true) strength = strength[..^1].Trim();
        if (!string.Equals(unit, "dbm", StringComparison.OrdinalIgnoreCase) &&
            Number(strength, out var signal) && signal is >= 0 and <= 100)
            return new(signal <= 1 ? signal * 100 : signal, dbm);
        return dbm is { } sample ? new((Math.Clamp(sample, -100, -30) + 100) * 100.0 / 70.0, sample) : null;
    }
}
