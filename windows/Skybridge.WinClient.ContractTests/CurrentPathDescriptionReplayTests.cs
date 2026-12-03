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

    private static async Task CheckAsync(CurrentPathWebRtcSignalingMessageType accepted, CurrentPathWebRtcSignalingMessageType replay,
        string replaySdp, string from, string to, string room, bool allow)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var path = Directory.CreateTempSubdirectory("skybridge-sdp-replay-");
        try
        {
            var remote = Path.Combine(path.FullName, "remote.json");
            var kind = CurrentPathWebRtcSignalingMessageTypes.ToWireName(accepted);
            WebRtcSignalDocument.Write(remote, kind, Sdp, []);
            var transport = new OrderedFrames();
            transport.Add(JsonSerializer.Serialize(new { type = "bound", sessionId = Room, role = "initiator", clientId = "fixture" }));
            await using var ws = new CurrentPathWebSocketSignalingClient(transport, new(
                "https://signaling.example", "/ws", Room, "fixture", Local, "1.0.2", "1"));
            await ws.ConnectAndBindAsync(deadline.Token);
            transport.Add(CurrentPathSignalingFrameCodec.EncodeEnvelope(new(room, from, to, replay, new(sdp: replaySdp))));
            transport.Add(CurrentPathSignalingFrameCodec.EncodeEnvelope(new(Room, Peer, Local,
                CurrentPathWebRtcSignalingMessageType.IceCandidate, new(candidate: Candidate, sdpMid: "0", sdpMLineIndex: 0))));
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var relay = new CurrentPathWebRtcHelperSignalingBridge().RelayRemoteIceCandidatesUntilAsync(ws,
                new(Room, Local, Peer, Path.Combine(path.FullName, "local.json"), remote), kind, ready.Task, deadline.Token);
            await Task.WhenAny(relay, transport.WaitingForNextFrame.Task).WaitAsync(deadline.Token);
            ready.SetResult();
            try
            {
                var relayed = await relay;
                if (!allow || relayed != 1) throw new Exception("A changed description was accepted or its following ICE was lost.");
            }
            catch (Exception ex) when (!allow && ex is InvalidDataException or CurrentPathWebSocketSignalingException)
            {
                // The unchanged signal file below proves the rejected message did not replace the binding.
            }
            var doc = WebRtcSignalDocument.Read(remote, kind);
            if (doc.Sdp != Sdp || doc.Candidates.Length != (allow ? 1 : 0) || (allow && doc.Candidates[0].Candidate != Candidate))
                throw new Exception("An unexpected SDP or ICE candidate reached the native helper.");
        }
        finally { path.Delete(recursive: true); }
    }

    private sealed class OrderedFrames : ICurrentPathWebSocketTransport
    {
        private readonly Channel<CurrentPathWebSocketReceiveResult> _frames = Channel.CreateUnbounded<CurrentPathWebSocketReceiveResult>();
        internal TaskCompletionSource WaitingForNextFrame { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Add(string text)
        {
            if (!_frames.Writer.TryWrite(CurrentPathWebSocketReceiveResult.TextMessage(text))) throw new InvalidOperationException();
        }
        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken token) => Task.CompletedTask;
        public Task SendTextAsync(string text, CancellationToken token) => Task.CompletedTask;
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
