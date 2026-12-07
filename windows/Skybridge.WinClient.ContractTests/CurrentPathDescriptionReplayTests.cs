using System.Text.Json;
using System.Threading.Channels;
using Skybridge.WinClient.Services;

internal static class CurrentPathDescriptionReplayTests
{
    private const string Room = "bridge-replay-room";
    private const string Local = "windows-replay-test";
    private const string Peer = "mac-replay-test-peer";
    private const string Sdp = "v=0\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\na=fingerprint:sha-256 AA:BB:CC\r\na=ice-ufrag:original\r\na=mid:0\r\n";
    private const string Candidate = "candidate:1 1 udp 2122260223 192.0.2.8 5000 typ host";
    private const string NextCandidate = "candidate:2 1 udp 2122260222 192.0.2.9 5001 typ host";

    internal static async Task AnswererPublishesOneJoinPerBinding()
    {
        foreach (bool alreadyPublished in new[] { false, true })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var dir = Directory.CreateTempSubdirectory("skybridge-admitted-responder-");
            try
            {
                var frames = new OrderedFrames();
                frames.Add(JsonSerializer.Serialize(new { type = "bound", sessionId = Room, role = "responder", clientId = "fixture" }));
                await using var ws = new CurrentPathWebSocketSignalingClient(frames, new(
                    "https://signaling.example", "/ws", Room, "fixture", Local, "1.0.2", "1"));
                await ws.ConnectAndBindAsync(deadline.Token);
                var bootstrap = new CurrentPathWebRtcSignalingPayload(platform: "Windows", osVersion: "10.0.26300");
                if (alreadyPublished)
                    await ws.SendAsync(new(Room, Local, Peer, CurrentPathWebRtcSignalingMessageType.Join, bootstrap), deadline.Token);
                frames.Add(JsonSerializer.Serialize(new CurrentPathWebRtcSignalingEnvelope(
                    Room, Peer, Local, CurrentPathWebRtcSignalingMessageType.Offer, new(sdp: Sdp))));
                var options = new CurrentPathWebRtcHelperSignalingBridgeOptions(Room, Local, Peer,
                    Path.Combine(dir.FullName, "local.json"), Path.Combine(dir.FullName, "peer.json"));
                WebRtcSignalDocument.Write(options.LocalSignalPath, "answer", Sdp, []);
                var bridge = new CurrentPathWebRtcHelperSignalingBridge(bootstrap,
                    publishedAnswererBinding: alreadyPublished ? ws.BoundClientId : "previous-binding");
                await bridge.ExchangeAnswererAsync(ws, options, deadline.Token);
                if (!frames.Outbound.SequenceEqual(new[] { ("join", Peer), ("answer", Peer) }))
                    throw new InvalidDataException("The responder repeated its JOIN or failed to publish its answer to the admitted issuer.");
            }
            finally { dir.Delete(recursive: true); }
        }
    }

    internal static async Task RunAsync()
    {
        foreach (var type in new[] { CurrentPathWebRtcSignalingMessageType.Offer, CurrentPathWebRtcSignalingMessageType.Answer })
        {
            await CheckAsync(type, type, Sdp, Peer, Local, Room, allow: true);
            await CheckAsync(type, type, Sdp.Replace("AA:BB:CC", "FF:FF:FF"), Peer, Local, Room, allow: false);
            await CheckAsync(type, type, Sdp.Replace("original", "changed"), Peer, Local, Room, allow: false);
            await CheckAsync(type, type, Sdp, "unrelated-peer-device", Local, Room, allow: false);
            await CheckAsync(type, type, Sdp, Peer, "other-destination", Room, allow: false);
            await CheckAsync(type, type, Sdp, Peer, Local, "other-room", allow: false);
        }
        await CheckAsync(CurrentPathWebRtcSignalingMessageType.Offer, CurrentPathWebRtcSignalingMessageType.Answer,
            Sdp, Peer, Local, Room, allow: false);
    }

    internal static async Task EnrichedReplayAsync()
    {
        // Exact bytes produced by the Mac WebRTCSDPCandidateInjector when the input ends in CRLF.
        var replay = Sdp + "\r\na=" + Candidate + "\r\n";
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(replay)));
        if (digest != "e1f3a0fef715a402ccc834deeb66e6890bb43ecd6b79d8c6822e3b4cbba4ecd7")
            throw new Exception("The Swift-generated candidate replay fixture changed.");
        foreach (var type in new[] { CurrentPathWebRtcSignalingMessageType.Offer, CurrentPathWebRtcSignalingMessageType.Answer })
        {
            await CheckAsync(type, type, replay, Peer, Local, Room, true, following: NextCandidate, expected: [Candidate, NextCandidate]);
            await CheckAsync(type, type, replay, Peer, Local, Room, true); // followed by the same trickled candidate
            await CheckAsync(type, type, replay.Replace("original", "newgeneration"), Peer, Local, Room, false);
            await CheckAsync(type, type, replay.Replace("AA:BB:CC", "CC:DD:EE"), Peer, Local, Room, false);
            await CheckAsync(type, type, replay.Replace("a=mid:0", "a=mid:1"), Peer, Local, Room, false);
            await CheckAsync(type, type, replay.Replace(Candidate, Candidate + " ufrag other"), Peer, Local, Room, false);
            await CheckAsync(type, type, replay.Replace(Candidate, Candidate + "\r\na=setup:active"), Peer, Local, Room, false);
            await CheckAsync(type, type, replay, "different-peer-device", Local, Room, false);
            await CheckAsync(type, type, replay, Peer, Local, "different-room", false);
            await CheckAsync(type, type, replay, Peer, "different-local-device", Room, false);
            await CheckAsync(type, type, replay, Peer, Local, Room, false, limit: 0);
            await CheckAsync(type, type, Sdp, Peer, Local, Room, false, original: replay);
            var end = Sdp + "a=end-of-candidates\r\n";
            await CheckAsync(type, type, Sdp + "a=" + Candidate + "\r\na=end-of-candidates\r\n\r\n",
                Peer, Local, Room, true, original: end);
            var protectedMedia = Sdp + "a=ice-pwd:fixturepassword\r\na=setup:actpass\r\na=sctp-port:5000\r\n";
            var protectedReplay = protectedMedia + "\r\na=" + Candidate + "\r\n";
            foreach (var (oldValue, changed) in new[] { ("fixturepassword", "changedpassword"), ("actpass", "passive"),
                         ("sctp-port:5000", "sctp-port:6000"), ("UDP/DTLS/SCTP", "TCP/DTLS/SCTP") })
                await CheckAsync(type, type, protectedReplay.Replace(oldValue, changed), Peer, Local, Room, false, original: protectedMedia);

            var multi = end + "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=mid:audio\r\na=ice-ufrag:audioGeneration\r\n";
            var audioCandidate = Candidate + " ufrag audioGeneration";
            var audioReplay = multi + "\r\na=" + audioCandidate + "\r\n";
            await CheckAsync(type, type, audioReplay, Peer, Local, Room, true, original: multi, following: NextCandidate,
                expected: [audioCandidate, NextCandidate], firstMedia: 1, firstMid: "audio");
            await CheckAsync(type, type, audioReplay.Replace("ufrag audioGeneration", "ufrag original"),
                Peer, Local, Room, false, original: multi);
            await CheckAsync(type, type, replay + "a=" + NextCandidate + "\r\n", Peer, Local, Room, false, limit: 1);
        }
    }

    private static async Task CheckAsync(CurrentPathWebRtcSignalingMessageType accepted, CurrentPathWebRtcSignalingMessageType replay,
        string replaySdp, string from, string to, string room, bool allow, string original = Sdp,
        string following = Candidate, string[]? expected = null, int limit = 128, ushort firstMedia = 0, string firstMid = "0")
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var path = Directory.CreateTempSubdirectory("skybridge-sdp-replay-");
        try
        {
            var remote = Path.Combine(path.FullName, "remote.json");
            var kind = CurrentPathWebRtcSignalingMessageTypes.ToWireName(accepted);
            WebRtcSignalDocument.Write(remote, kind, original, []);
            var transport = new OrderedFrames();
            transport.Add(JsonSerializer.Serialize(new { type = "bound", sessionId = Room, role = "initiator", clientId = "fixture" }));
            await using var ws = new CurrentPathWebSocketSignalingClient(transport, new(
                "https://signaling.example", "/ws", Room, "fixture", Local, "1.0.2", "1"));
            await ws.ConnectAndBindAsync(deadline.Token);
            transport.Add(CurrentPathSignalingFrameCodec.EncodeEnvelope(new(room, from, to, replay, new(sdp: replaySdp))));
            transport.Add(CurrentPathSignalingFrameCodec.EncodeEnvelope(new(Room, Peer, Local,
                CurrentPathWebRtcSignalingMessageType.IceCandidate, new(candidate: following, sdpMid: "0", sdpMLineIndex: 0))));
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var relay = new CurrentPathWebRtcHelperSignalingBridge().RelayRemoteIceCandidatesUntilAsync(ws,
                new(Room, Local, Peer, Path.Combine(path.FullName, "local.json"), remote, maxRemoteIceCandidates: limit), kind, ready.Task, deadline.Token);
            await Task.WhenAny(relay, transport.WaitingForNextFrame.Task).WaitAsync(deadline.Token);
            ready.SetResult();
            expected ??= allow ? [following] : [];
            try
            {
                var relayed = await relay;
                if (!allow || relayed != expected.Length) throw new Exception("A changed description was accepted or its following ICE was lost.");
            }
            catch (Exception ex) when (!allow && ex is InvalidDataException or CurrentPathWebSocketSignalingException)
            {
                // The unchanged signal file below proves the rejected message did not replace the binding.
            }
            var doc = WebRtcSignalDocument.Read(remote, kind);
            if (doc.Sdp != original || !doc.Candidates.Select(c => c.Candidate).SequenceEqual(expected))
                throw new Exception("An unexpected SDP or ICE candidate reached the native helper.");
            if (allow && (doc.Candidates[0].SdpMLineIndex != firstMedia || doc.Candidates[0].SdpMid != firstMid))
                throw new Exception("The replayed candidate was delivered to the wrong media section.");
        }
        finally { path.Delete(recursive: true); }
    }

    private sealed class OrderedFrames : ICurrentPathWebSocketTransport
    {
        private readonly Channel<CurrentPathWebSocketReceiveResult> _frames = Channel.CreateUnbounded<CurrentPathWebSocketReceiveResult>();
        internal TaskCompletionSource WaitingForNextFrame { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<(string, string)> Outbound { get; } = [];
        internal void Add(string text)
        {
            if (!_frames.Writer.TryWrite(CurrentPathWebSocketReceiveResult.TextMessage(text))) throw new InvalidOperationException();
        }
        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken token) => Task.CompletedTask;
        public Task SendTextAsync(string text, CancellationToken token)
        {
            using var data = JsonDocument.Parse(text);
            var message = data.RootElement;
            if (message.TryGetProperty("to", out var to))
                Outbound.Add((message.GetProperty("type").GetString() ?? throw new InvalidDataException("Missing signal type."),
                    to.GetString() ?? throw new InvalidDataException("Missing signal destination.")));
            return Task.CompletedTask;
        }
        public Task<CurrentPathWebSocketReceiveResult> ReceiveAsync(int limit, CancellationToken token)
        {
            if (_frames.Reader.TryRead(out var message)) return Task.FromResult(message);
            WaitingForNextFrame.TrySetResult();
            return _frames.Reader.ReadAsync(token).AsTask();
        }
        public Task CloseAsync(CancellationToken token) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
