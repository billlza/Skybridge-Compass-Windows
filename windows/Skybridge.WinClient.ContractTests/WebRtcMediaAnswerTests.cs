using SIPSorcery.Net;
using Skybridge.WebRtcHelper;

internal static class WebRtcMediaAnswerTests
{
    internal static Task AnswerRole()
    {
        const RTCPeerConnectionState connected = RTCPeerConnectionState.connected;
        const RTCSctpTransportState idle = RTCSctpTransportState.Closed;
        const SctpAssociationState fresh = SctpAssociationState.Closed;
        foreach (var transport in Enum.GetValues<RTCSctpTransportState>())
        foreach (var association in Enum.GetValues<SctpAssociationState>())
        foreach (var state in Enum.GetValues<RTCPeerConnectionState>())
        foreach (bool dtlsClient in new[] { false, true })
        foreach (int channels in new[] { 0, 1 })
        {
            bool requested = ProductControlTransport.AnswerAssociation.NeedsLocalStart(
                state, dtlsClient, transport, association, channels);
            if (requested != ((state, dtlsClient, transport, association, channels) == (connected, true, idle, fresh, 0)))
                throw new InvalidOperationException("An answer tried to replace an existing channel or association.");
        }

        using var peer = new RTCPeerConnection(new RTCConfiguration());
        using var listener = new ProductControlTransport.AnswerAssociation(peer);
        if (listener.StartIfIdle() || peer.sctp.state != idle || peer.DataChannels.Count != 0)
            throw new InvalidOperationException("SCTP started before a real DTLS transport.");
        return Task.CompletedTask;
    }

    internal static async Task InactiveBundledVideo()
    {
        using var offerer = new RTCPeerConnection(new RTCConfiguration());
        await offerer.createDataChannel("skybridge-control");
        string original = offerer.createOffer(null).sdp;
        int start = original.IndexOf("m=application ", StringComparison.Ordinal);
        if (start < 0) throw new InvalidOperationException("Native data channel offer is missing.");
        string session = original[..start];
        string application = original[start..];
        var lines = (session + application).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        string mid = lines.Single(l => l.StartsWith("a=mid:", StringComparison.Ordinal))[6..];
        string transport = string.Join("\r\n", lines.Where(l =>
            l.StartsWith("a=ice-ufrag:", StringComparison.Ordinal) || l.StartsWith("a=ice-pwd:", StringComparison.Ordinal) ||
            l.StartsWith("a=fingerprint:", StringComparison.Ordinal) || l.StartsWith("a=setup:", StringComparison.Ordinal)).Distinct());
        session = session.Replace("a=group:BUNDLE " + mid + "\r\n", "a=group:BUNDLE video " + mid + "\r\n", StringComparison.Ordinal);
        string video = string.Join("\r\n",
            "m=video 9 UDP/TLS/RTP/SAVPF 96 97 100 101 102", "c=IN IP4 0.0.0.0", transport,
            "a=mid:video", "a=sendonly", "a=rtcp-mux", "a=rtpmap:96 H264/90000",
            "a=fmtp:96 packetization-mode=1;profile-level-id=42e01f", "a=rtpmap:97 rtx/90000",
            "a=fmtp:97 apt=96", "a=rtpmap:100 red/90000", "a=rtpmap:101 rtx/90000",
            "a=fmtp:101 apt=100", "a=rtpmap:102 ulpfec/90000", "");
        using var responder = new RTCPeerConnection(new RTCConfiguration());
        var offer = new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = session + video + application };
        if (responder.setRemoteDescription(offer) != SetDescriptionResultEnum.OK)
            throw new InvalidOperationException("The native video/data offer was rejected.");

        var answer = WebRtcMediaAnswer.Create(responder);
        await responder.setLocalDescription(answer);
        var negotiated = SDP.ParseSDPDescription(answer.sdp);
        var formats = negotiated.Media.Single(m => m.Media == SDPMediaTypesEnum.video).MediaFormats;
        if (!formats.ContainsKey(96) || !formats.TryGetValue(97, out var rtx) || rtx.Fmtp != "apt=96" ||
            formats.ContainsKey(100) || formats.ContainsKey(101) ||
            negotiated.Media.Single(m => m.Media == SDPMediaTypesEnum.application).MediaID != mid ||
            !answer.sdp.Contains("a=fingerprint:", StringComparison.Ordinal))
            throw new InvalidDataException("Answer lost negotiated H264/RTX, retained RTX for removed RED, or lost the secure data transport.");
    }
}
