using System.Globalization;
using SIPSorcery.Net;

namespace Skybridge.WebRtcHelper;

internal static class WebRtcMediaAnswer
{
    internal static RTCSessionDescriptionInit Create(RTCPeerConnection peer)
    {
        // SIPSorcery can filter RED out of an inactive video track while retaining
        // its RTX format. Resolve apt within each negotiated m-line before the
        // library builds either the local description or the answer sent to the peer.
        foreach (var stream in peer.VideoStreamList)
        {
            if (stream.LocalTrack is not { Capabilities: { } formats }) continue;
            var basePayloads = formats.Where(f => !IsRtx(f)).Select(f => f.ID).ToHashSet();
            formats.RemoveAll(f => IsRtx(f) && !HasNegotiatedBase(f, basePayloads));
        }
        return peer.createAnswer(null);
    }

    private static bool IsRtx(SDPAudioVideoMediaFormat format) =>
        string.Equals(format.Name(), "rtx", StringComparison.OrdinalIgnoreCase);

    private static bool HasNegotiatedBase(SDPAudioVideoMediaFormat format, HashSet<int> basePayloads)
    {
        int? payload = null;
        foreach (var parameter in (format.Fmtp ?? "").Split(';', StringSplitOptions.TrimEntries))
        {
            var pair = parameter.Split('=', 2, StringSplitOptions.TrimEntries);
            if (!string.Equals(pair[0], "apt", StringComparison.OrdinalIgnoreCase)) continue;
            if (payload.HasValue || pair.Length != 2 ||
                !int.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                return false;
            payload = value;
        }
        return payload is int id && basePayloads.Contains(id);
    }
}
