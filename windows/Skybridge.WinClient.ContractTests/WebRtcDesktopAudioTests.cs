using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.RemoteControl;

internal static partial class WindowsWebRtcFileSessionTests
{
    private static Task AudioWire()
    {
        var identity = new RemoteControlSecurityIdentity("Name", "account", "id:71111111-1111-4111-8111-111111111111", "Machine");
        var request = WebRtcDesktopWire.Request(identity, false) with
        {
            AudioRedirectionEnabled = true, AudioMode = "high-fidelity", AudioTransport = "pqc-media-v1",
            AudioSampleRate = 48_000, AudioChannelCount = 2, PreferredAudioEncoding = "opus",
            MediaSessionId = Guid.NewGuid().ToString("D"), MediaFallbackPolicy = "fail-fast",
            MediaAudioEndpoint = new("relay.example.com", 3210, "peer-only", 1_900_000_000)
        };
        WebRtcDesktopWire.Validate(request, identity.DeviceId);
        var receipt = WebRtcDesktopWire.Accept(request, false);
        Require(receipt.AudioEndpointPresent && !WebRtcDesktopWire.ValidateReceipt(request, receipt).AllowsInput &&
            !request.ToString().Contains("peer-only"), "The room leaked an endpoint or granted input.");
        void Denied(Action operation)
        {
            try { operation(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Invalid room audio was accepted.");
        }
        foreach (var bad in new[] { request with { AudioChannelCount = 1 }, request with { AudioSampleRate = 44100 },
            request with { AudioMode = "auto" }, request with { PreferredAudioEncoding = "aac" },
            request with { MediaFallbackPolicy = "best-effort" }, request with { AudioRedirectionEnabled = false },
            request with { MediaSessionId = Guid.Empty.ToString("D") }, request with { MediaSessionId = "stale" },
            request with { AudioTransport = "direct" }, request with { MediaAudioEndpoint = null },
            request with { MediaAudioEndpoint = new("https://wrong.example/path", 3210) } })
            Denied(() => WebRtcDesktopWire.Validate(bad, identity.DeviceId));
        Denied(() => WebRtcDesktopWire.ValidateReceipt(request, receipt with { AudioEndpointPresent = false }));
        foreach (var seconds in new[] { 60, 120 })
        {
            var admission = JsonSerializer.SerializeToElement(new
                { sessionId = "room", role = "initiator", mediaAdmissionToken = "test-value", expiresIn = seconds });
            Require(DesktopMediaLease.Admission(admission, "room", "initiator") == "test-value",
                "The local admission lifetime was confused with the shorter relay lease.");
            Denied(() => DesktopMediaLease.Admission(admission, "room", "responder"));
            Denied(() => DesktopMediaLease.Admission(admission, "other", "initiator"));
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var valid = new { sessionId = "room", role = "responder", mode = "skybridge-pqc-media-v1",
            endpoint = new { host = "relay.example", port = 8088 }, ttl = 60, expiresAt = now + 60,
            leaseToken = "local-secret", maxPacketBytes = 1200 };
        static DesktopMediaLease Parse(object body) =>
            DesktopMediaLease.Decode(JsonSerializer.SerializeToElement(body), "room", "responder");
        var lease = Parse(valid);
        Require(lease.Signal.RelayToken is null && !lease.ToString()!.Contains("local-secret"), "The local bind credential escaped.");
        foreach (var bad in new[] { valid with { role = "initiator" }, valid with { sessionId = "other" },
            valid with { expiresAt = now }, valid with { ttl = 0 }, valid with { leaseToken = "" },
            valid with { leaseToken = "x\ny" }, valid with { maxPacketBytes = 1024 },
            valid with { endpoint = new { host = "https://not.example", port = 80 } } })
            Denied(() => Parse(bad));
        Denied(() => lease.RequireRenewalOf(lease));
        Denied(() => Parse(valid with { endpoint = new { host = "other.example", port = 8088 },
            expiresAt = now + 90 }).RequireRenewalOf(lease));
        var result = new { type = "bind-result", ok = true, sessionId = "room", role = "responder", expiresAt = 1000 * valid.expiresAt };
        lease.Confirm(JsonSerializer.SerializeToElement(result));
        foreach (var bad in new[] { result with { type = "other" }, result with { ok = false }, result with { role = "initiator" },
            result with { sessionId = "other" }, result with { expiresAt = valid.expiresAt - 1 } })
            Denied(() => lease.Confirm(JsonSerializer.SerializeToElement(bad)));
        return Task.CompletedTask;
    }

    // Isolated signaling responses and an actual UDP relay. No public service,
    // physical output or external credentials are used by this contract test.
    private sealed class TestMediaService : HttpMessageHandler, IAsyncDisposable
    {
        private readonly UdpClient _socket = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<string, (string Role, long Expiry)> _issued = new();
        private readonly Dictionary<string, IPEndPoint> _bound = [];
        private readonly Dictionary<string, int> _bindCounts = [];
        internal readonly TaskCompletionSource Renewed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HttpClient _client;
        private readonly Task _forward;
        private int _issuedSender, _packets;
        internal int BindingsForHost => Volatile.Read(ref _issuedSender);
        internal int Forwarded => Volatile.Read(ref _packets);
        internal TestMediaService()
        {
            _client = new HttpClient(this, disposeHandler: false);
            _forward = ForwardAsync(_stop.Token);
        }

        internal Func<CancellationToken, Task<DesktopMediaLease>> Provider(string role)
        {
            var api = new CurrentPathSignalServerClient(_client, new(baseUrl: "https://media.example.com", apiKey: ""));
            return token => api.FetchDesktopMediaAsync("local-sound", role, "room-" + role, token);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri ?? throw new InvalidDataException("Missing request URL.");
            Require(uri.Host == "media.example.com" && request.Method == HttpMethod.Post && uri.Query == "" &&
                request.Headers.Authorization is null, "The local media request crossed its signaling boundary.");
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            if (uri.AbsolutePath == "/api/media/admission/refresh")
            {
                var owner = body.GetProperty("role").GetString();
                Require(owner is "initiator" or "responder" && body.GetProperty("sessionId").GetString() == "local-sound" &&
                    request.Headers.GetValues("X-SkyBridge-Session").Single() == "room-" + owner &&
                    !request.Headers.Contains("X-SkyBridge-Media-Admission"), "Wrong session binding.");
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
                    { role = owner, sessionId = "local-sound", expiresIn = 120, mediaAdmissionToken = "admission-" + owner }) };
            }
            Require(uri.AbsolutePath == "/api/media/lease" && !request.Headers.Contains("X-SkyBridge-Session") &&
                !body.EnumerateObject().Any(), "The lease request disclosed another credential.");
            var role = request.Headers.GetValues("X-SkyBridge-Media-Admission").Single() switch
            {
                "admission-initiator" => "initiator",
                "admission-responder" => "responder",
                _ => throw new InvalidDataException("Wrong media admission.")
            };
            if (role == "responder") Interlocked.Increment(ref _issuedSender);
            var ticket = Guid.NewGuid().ToString("N");
            var expires = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 6;
            _issued[ticket] = (role, expires);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
            {
                role, sessionId = "local-sound", mode = "skybridge-pqc-media-v1", expiresAt = expires, ttl = 6,
                endpoint = new { host = "127.0.0.1", port = ((IPEndPoint)_socket.Client.LocalEndPoint!).Port },
                maxPacketBytes = 1200, leaseToken = ticket
            }) };
        }

        private async Task ForwardAsync(CancellationToken token)
        {
            try
            {
                while (true)
                {
                    var message = await _socket.ReceiveAsync(token);
                    if (message.Buffer[0] == (byte)'{')
                    {
                        using var bind = JsonDocument.Parse(message.Buffer);
                        var ticket = bind.RootElement.GetProperty("leaseToken").GetString()!;
                        Require(bind.RootElement.GetProperty("type").GetString() == "bind", "Expected relay bind.");
                        var (role, expiry) = _issued[ticket];
                        Require(expiry > DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "A stale relay lease was used.");
                        if (_bound.TryGetValue(role, out var prior))
                            Require(prior.Equals(message.RemoteEndPoint), "Renewal replaced the media socket.");
                        _bound[role] = message.RemoteEndPoint;
                        _bindCounts[role] = _bindCounts.GetValueOrDefault(role) + 1;
                        await _socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new {
                            type = "bind-result", ok = true, role, sessionId = "local-sound", expiresAt = 1000 * expiry
                        }), message.RemoteEndPoint, token);
                        if (_bindCounts.Count == 2 && _bindCounts.Values.All(count => count >= 2)) Renewed.TrySetResult();
                        continue;
                    }
                    Require(message.RemoteEndPoint.Equals(_bound["responder"]) && message.Buffer.AsSpan().StartsWith("SBMA"u8),
                        "Only authenticated SBMA datagrams from the approved role may be forwarded.");
                    var header = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(message.Buffer.AsSpan(29));
                    Require(header == (ulong)Forwarded, "The packet sequence restarted after renewal.");
                    Interlocked.Increment(ref _packets);
                    await _socket.SendAsync(message.Buffer, _bound["initiator"], token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try { await _forward; }
            finally { _socket.Dispose(); _client.Dispose(); _stop.Dispose(); Dispose(); }
        }
    }

    private sealed class SoundTarget : IDesktopAudioOutput
    {
        internal int Received;
        internal bool Closed;
        public void Render(byte[] bytes, bool moreBuffered, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            double energy = 0;
            foreach (var sample in MemoryMarshal.Cast<byte, float>(bytes)) energy += sample * sample;
            Require(!Closed && bytes.Length == 7680 && double.IsFinite(energy) && energy > 0.01,
                "The room lost a 48 kHz stereo packet.");
            Interlocked.Increment(ref Received);
        }
        public void Dispose() => Closed = true;
    }

    private static async Task RoomSound(TestMediaService service, WebRtcDesktopLink subscriber,
        WebRtcDesktopLink publisher, SettingsService local, SettingsService peer, bool approveSound, CancellationToken token)
    {
        local.EnableRemoteAudio = true;
        peer.EnableRemoteAudio = true;
        var sink = new SoundTarget();
        var prompt = new TaskCompletionSource<WebRtcDesktopPrompt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<WebRtcDesktopDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<WindowsOpusAudioFrame, CancellationToken, ValueTask>? sendSound = null;
        Func<WindowsDesktopEncodedFrame, CancellationToken, Task>? sendPicture = null;
        RemoteControlHostSessionTests.FakeStream? source = null;
        string? id = null;
        using var host = new WebRtcDesktopHost(publisher, (config, video, sound) =>
        {
            Require(config.AudioRedirectionEnabled == true && config.MediaAudioEndpoint is { RelayToken: null },
                "The receiver's credential was sent to another device.");
            id = config.MediaSessionId;
            sendSound = sound;
            sendPicture = video;
            return source = new(Task.CompletedTask, video, sound);
        }, (request, ct) => { prompt.SetResult(request); return answer.Task.WaitAsync(ct); }, null, (_, _) => { });
        using var viewer = new WebRtcDesktopViewer(subscriber,
            new("Lab", "local", subscriber.Local.DeviceId, subscriber.Local.DeviceName),
            (_, _) => Task.CompletedTask, _ => { }, null,
            sound: new("high-fidelity", local.RemoteAudioPermission, () => sink));
        var publish = host.RunAsync(token);
        var view = viewer.RunAsync(token);
        var first = await Task.WhenAny(prompt.Task, publish, view).WaitAsync(token);
        if (first != prompt.Task) await first;
        var request = await prompt.Task.WaitAsync(token);
        Require(request.SoundRequested && !request.ClipboardRequested && service.BindingsForHost == 0 &&
            source is null && sink.Received == 0, "Capture started before separate sound consent.");
        answer.SetResult(approveSound ? WebRtcDesktopDecision.ViewWithSound : WebRtcDesktopDecision.View);
        if (!approveSound)
        {
            try { await publish; throw new Exception("A screen-only decision shared sound."); }
            catch (InvalidOperationException error) when (error.Message.Contains("outside the requested access")) { }
            await view.WaitAsync(token);
            Require(service.BindingsForHost == 0 && source is null && sink.Closed && sink.Received == 0,
                "The rejected sound request opened a sending lease.");
            Require(host.Ready.IsFaulted && viewer.Ready.IsFaulted, "The denied screen reported a grant.");
            _ = host.Ready.Exception;
            _ = viewer.Ready.Exception;
            return;
        }
        var grants = await Task.WhenAll(host.Ready, viewer.Ready).WaitAsync(token);
        Require(grants.All(g => !g.AllowsInput) && host.SharesAudio && id is not null, "Unexpected input grant.");
        var active = source ?? throw new InvalidOperationException("No desktop stream.");
        while (active.Starts != 1) await Task.Delay(5, token);
        byte[] picture = [0,0,0,1,0x67,0x42,1,0,0,0,1,0x68,1,0,0,0,1,0x65,1];
        await sendPicture!(new(picture, true, 1280, 720, 100), token);
        foreach (var link in new[] { subscriber, publisher })
        {
            try { using var reused = link.OpenAudio(id!.ToLowerInvariant(), true); throw new Exception("Reused media epoch."); }
            catch (InvalidDataException e) when (e.Message.Contains("distinct desktop audio")) { }
        }
        using var encoder = new WindowsOpusAudioEncoder("high-fidelity");
        var random = new Random(8191);
        async Task Burst(int next)
        {
            for (int i = next; i < next + 4; i++)
            {
                var samples = new short[1920];
                for (int j = 0; j < samples.Length; j++) samples[j] = (short)random.Next(-7000, 7001);
                await sendSound!(encoder.Encode(new(samples, (ulong)i * 960, false)), token);
            }
            while (Volatile.Read(ref sink.Received) < next + 4)
            {
                if (view.IsCompleted) await view;
                if (publish.IsCompleted) await publish;
                await Task.Delay(10, token);
            }
        }
        await Burst(0);
        await service.Renewed.Task.WaitAsync(token);
        await Task.Delay(1800, token);
        await Burst(4);
        peer.EnableRemoteAudio = false;
        peer.EnableRemoteAudio = true;
        try { await publish.WaitAsync(token); throw new Exception("A renewed sender kept its revoked permission."); }
        catch (InvalidOperationException error) when (error.Message.Contains("permission was withdrawn")) { }
        await view.WaitAsync(token);
        Require(service.Forwarded == 8 && sink.Received == 8 && sink.Closed && active.DisposeCalls == 1 &&
            !host.SharesAudio && host.Access is null && viewer.Access is null, "Incomplete desktop audio retirement.");
    }
}
