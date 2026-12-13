using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.RemoteControl;

internal static class RemoteControlViewerSessionTests
{
    private static readonly RemoteControlSecurityIdentity ViewerIdentity = new(
        "Test account", "NEBULA-TEST", "id:11111111-1111-4111-8111-111111111111", "Test Windows device");
    internal static IReadOnlyList<(string Name, Func<Task> Run)> Cases { get; } =
    [
        ("desktop audio primes without holding a single notification or padding the device", AudioPriming),
        ("desktop audio playout rejects duplicates, bounds reordering and conceals only proven gaps", AudioQueue),
        ("desktop audio viewer binds 48 kHz stereo Opus to the approved session and authenticated host", AudioPlayback),
        ("desktop audio waits through a quiet endpoint without inventing frames or withdrawing access", QuietEndpoint),
        ("desktop audio cannot start with a missing output or inconsistent stream receipt", AudioNoFallback),
        ("desktop picker searches every observed desktop without matching unrelated routes or replacing a signer", DesktopPicker),
        ("viewer focus drains held keys and buttons in reverse order and limits background pictures", HeldInput),
        ("viewer focus retains two authenticated peers and fences input, clipboard and hidden pictures", SwitchFocus),
        ("viewer focus rejects a receipt for the previous configuration", StaleFocus),
        ("desktop audio focus retires output and resumes the approved media sequence without duplicates", AudioFocus),
        ("LAN desktop sends the selected profile without changing identity or access", SelectedProfile),
        ("viewer scales precise scrolling, accelerates motion and isolates click counts by button and grant", PointerOptions),
        ("viewer applies pointer gain once per movement and resets it with the grant", PointerGain),
        ("desktop video delivery enforces local budget and adapts without idle credit", DeliveryBudget),
        ("viewer SBRF decoding validates framing, codec, geometry and keyframe metadata", DecodeScreen),
        ("viewer and host share one physical-key mapping with a canonical keypad Enter", PhysicalKeyMapping),
        ("viewer pointer uses frame pixels and excludes letterbox bars", ViewerPointerMapping),
        ("viewer coalesces stationary pointer motion until a fresh input lifetime", PointerMotion),
        ("viewer approval metadata rejects incomplete identities and invalid UTF-8 bounds", ApprovalMetadata),
        ("viewer rejects authenticated video before local host approval", RejectUnapprovedVideo),
        ("viewer binds approval and subsequent input to the current host grant", ApprovalAndHandoff),
        ("viewer rejects acknowledgements for a different transaction", RejectDifferentTransaction),
        ("viewer decodes the Swift approval and three authenticated desktop end reasons", SwiftEndNotices),
        ("viewer honors an authenticated desktop stop and withdraws the input grant", AuthenticatedStop),
        ("viewer reports capture failure and rejects stale unnegotiated or mismatched desktop termination", RejectInvalidTermination),
        ("viewer media backpressure remains cancellable and protects key lifetime", CancelBackpressuredMedia),
        ("viewer video overflow resumes only from a complete refresh frame", VideoBufferRecovery),
        ("viewer video recovery deadline fails explicitly", VideoBufferDeadline),
        ("slow viewer decoding cannot delay host input revocation", RevocationWithSlowDecoder),
        ("live video presentation resumes on the local playback clock", VideoPresentationClock)
    ];

    private static Task DesktopPicker()
    {
        static DiscoveryBrowserPeerCandidate Candidate(int n, string label, string host) =>
            new(new DiscoveredPeer(CoreDiscoveryServiceKind.RemoteControl, $"mac-{n}", label,
                    CorePeerPlatform.Apple, "macOS", n.ToString("x64"), "remote_desktop", "2", PeerCapabilities.Apple()), "", "")
            {
                Routes = new DiscoveryPeerRoutes(null,
                    new DiscoveryPeerEndpoint(SkyBridgeProtocolConstants.FileTransferDnsSdService,
                        "192.0.2.111", 9443, "Files", "resolved-dns-sd-endpoint"),
                    new DiscoveryPeerEndpoint(SkyBridgeProtocolConstants.RemoteDesktopDnsSdService,
                        host, 5901, "Desktop", "resolved-dns-sd-endpoint"))
            };
        var rows = Enumerable.Range(0, 72).Select(i => Candidate(i, $"Node {i:D2}", $"unit-{i}.local")).ToList();
        var own = Candidate(79, "My Study", "self.local");
        var selected = Candidate(85, "Research Study Mac", "2001:db8::e");
        var other = Candidate(86, selected.Peer.DisplayName, "192.0.2.36");
        var noScreen = Candidate(87, "Study tablet", "unused.local") with { Routes = DiscoveryPeerRoutes.Empty };
        rows.AddRange([own, selected, selected, other, noScreen]);
        DiscoveryBrowserPeerCandidate[] Search(string query) =>
            DiscoveryBrowserPeerCandidate.DesktopChoices(rows, own.Peer.PublicKeyFingerprint.ToUpperInvariant(), query).ToArray();
        Require(Search("").Length == 74 && Search("  ").First().Peer.DisplayName == "Node 00", "Unexpected picker inventory.");
        Require(Search(" sTuDy ").SequenceEqual([selected, other]), "The desktop picker selected by label alone.");
        Require(ReferenceEquals(Search("DB8::E").Single(), selected) && ReferenceEquals(Search("192.0.2.36").Single(), other),
            "Search changed the observation or dropped a host beyond the first 64 routes.");
        Require(Search("5901").Length == 0 && Search("192.0.2.111").Length == 0 && Search("self.local").Length == 0,
            "The desktop picker matched a port, transfer-only address or this device.");
        rows.RemoveAll(item => item == selected);
        Require(Search("DB8::E").Length == 0 && ReferenceEquals(Search("Study").Single(), other),
            "A departed route was reachable from stale search state.");
        return Task.CompletedTask;
    }

    // Structural access-unit fixture; native decoding is a separate platform test.
    private static readonly byte[] AccessUnit = [0, 0, 0, 1, 0x67, 0x42, 1, 0, 0, 0, 1, 0x68, 1, 0, 0, 0, 1, 0x65, 1];
    private static byte[] Frame(ulong sequence = 1) => RemoteControlWire.EncodeH264Frame(AccessUnit, 1280, 720, 1_788_860_000 + sequence, true, sequence);

    // Broadband diagnostic noise, generated locally. The real Concentus
    // encoder and decoder, socket and media keys are used in both modes.
    private static byte[] EncodeNoise(WindowsOpusAudioEncoder encoder, int n)
    {
        var samples = new short[WindowsOpusAudioEncoder.InterleavedSamples];
        var generator = new Random(1324 + n);
        for (var i = 0; i < samples.Length; i++) samples[i] = (short)generator.Next(-7000, 7000);
        return encoder.Encode(new(samples, (ulong)n * 960, false)).Payload;
    }

    private static Task HeldInput()
    {
        var held = new DesktopHeldInput();
        Require(held.Key(0x38, true) && held.Key(0x20, true), "Press was not retained.");
        held.Pointer("leftMouseDown");
        held.Pointer("mouseMoved");
        Require(!held.Key(0x38, true) && held.Key(0x20, false), "Autorepeat created another release.");
        held.Pointer("rightMouseDown");
        held.Key(3, true);
        Require(held.TakeReleases().SequenceEqual(new DesktopHeldInput.Release[]
        {
            new(3, null), new(null, "rightMouseUp"), new(null, "leftMouseUp"), new(0x38, null)
        }) && held.TakeReleases().Length == 0, "A pointer or key was stranded during host switching.");
        var source = DesktopStreamPreferences.Default.VideoRequest();
        foreach (var (width, height, rate, x, y, target) in new[]
        {
            (3840, 2160, 60, 1280, 720, 2),
            (1920, 1200, 60, 1152, 720, 2),
            (720, 1280, 30, 405, 720, 2),
            (576, 320, 1, 576, 320, 1)
        })
        {
            var sample = source with { Width = width, Height = height, TargetFrameRate = rate };
            var slow = RemoteControlViewerSession.FocusRequest(sample, false);
            Require(slow.Width == x && slow.Height == y && slow.TargetFrameRate == target &&
                slow.StreamConfigurationTransaction != sample.StreamConfigurationTransaction,
                "An inactive host received an unexpected picture budget.");
        }
        return Task.CompletedTask;
    }

    private static async Task SwitchFocus()
    {
        using var first = new Fixture(TimeSpan.FromSeconds(18));
        using var second = new Fixture(TimeSpan.FromSeconds(18));
        var clipboard = new RemoteClipboardHub(new RemoteClipboardTests.Port(), true);
        var frames = new List<ulong>();
        var a = new RemoteControlAccess(1, 1, "controller", Guid.NewGuid());
        var b = new RemoteControlAccess(1, 1, "controller", Guid.NewGuid());
        using var left = first.Session((frame, _) => { frames.Add(frame.Sequence); return Task.CompletedTask; },
            clipboard: clipboard.Request());
        var running = left.RunAsync(first.Token);
        var original = await first.ReadConfiguration();
        await first.Acknowledge(original, a);
        await left.Ready.WaitAsync(first.Token);
        Require(clipboard.HasOwner, "The focused host did not receive its clipboard grant.");
        var parked = left.SetFocusedAsync(false, first.Token);
        var low = await first.ReadConfiguration();
        low.Validate(IPAddress.Loopback, first.SessionId, true);
        Require(low.StreamConfigurationTransaction != original.StreamConfigurationTransaction &&
            low.RemoteControlSecurityIdentity == original.RemoteControlSecurityIdentity &&
            low.TargetFrameRate == 2 && low.Width is > 0 and <= 1280 && low.Height is > 0 and <= 720 &&
            low.AdaptiveResolutionEnabled == false && low.ClipboardSyncEnabled && !parked.IsCompleted &&
            !clipboard.HasOwner && left.Access is null, "The demotion did not fence its pending controls.");
        await ThrowsAsync<InvalidOperationException>(() => left.SetFocusedAsync(true, first.Token));
        await ThrowsAsync<RemoteControlViewerInputAuthorityChangedException>(() =>
            left.SendInputAsync("keyboardEvent", new RemoteKeyEvent("keyDown", 1, 1), a, first.Token));
        await first.Acknowledge(low, a);
        await parked.WaitAsync(first.Token);
        await first.Send(Frame(), RemoteControlSecurePacketType.Screen);
        using var right = second.Session((_, _) => Task.CompletedTask, clipboard: clipboard.Request());
        var other = right.RunAsync(second.Token);
        var another = await second.ReadConfiguration();
        await second.Acknowledge(another, b);
        Require(await right.Ready.WaitAsync(second.Token) == b && clipboard.HasOwner && left.Access is null,
            "Clipboard and input moved to different sessions.");
        var switchBack = right.SetFocusedAsync(false, second.Token);
        await second.Acknowledge(await second.ReadConfiguration(), b);
        await switchBack.WaitAsync(second.Token);
        Require(!clipboard.HasOwner && right.Access is null, "Old host kept a grant.");
        var promoted = left.SetFocusedAsync(true, first.Token);
        var high = await first.ReadConfiguration();
        Require(high.Width == original.Width && high.Height == original.Height &&
            high.TargetFrameRate == original.TargetFrameRate && high.RemoteControlSecurityIdentity == original.RemoteControlSecurityIdentity &&
            high.StreamConfigurationTransaction != low.StreamConfigurationTransaction &&
            high.StreamConfigurationTransaction != original.StreamConfigurationTransaction,
            "The host lost its original stream budget or reused a transaction.");
        await first.Acknowledge(high, a);
        await first.Send(RemoteControlWire.EncodeMessage("controlAccess", new RemoteControlAccess(1, 2, "observer", null)),
            RemoteControlSecurePacketType.Control);
        await first.Send(Frame(2), RemoteControlSecurePacketType.Screen);
        await promoted.WaitAsync(first.Token);
        Require(frames.SequenceEqual([2UL]) && left.Access is { AllowsInput: false } &&
            !clipboard.HasOwner, "A hidden frame or previous input grant survived promotion.");
        await ThrowsAsync<RemoteControlViewerInputAuthorityChangedException>(() =>
            left.SendInputAsync("keyboardEvent", new RemoteKeyEvent("keyDown", 1, 2), a, first.Token));
        second.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => other);
        Require(!running.IsCompleted && left.Access is not null, "Closing the background host took the foreground host with it.");
        first.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => running);
    }

    private static async Task StaleFocus()
    {
        using var fixture = new Fixture();
        using var session = fixture.Session((_, _) => Task.CompletedTask);
        var run = session.RunAsync(fixture.Token);
        var request = await fixture.ReadConfiguration();
        var access = new RemoteControlAccess(1, 1, "controller", Guid.NewGuid());
        await fixture.Acknowledge(request, access);
        await session.Ready.WaitAsync(fixture.Token);
        var transition = session.SetFocusedAsync(false, fixture.Token);
        await fixture.ReadConfiguration();
        await fixture.Acknowledge(request, access);
        await ThrowsAsync<InvalidDataException>(() => run);
        await ThrowsAsync<IOException>(() => transition);
        Require(session.Access is null, "A stale configuration granted input.");
    }

    private static async Task AudioFocus()
    {
        using var fixture = new Fixture(TimeSpan.FromSeconds(15));
        using var permission = new CancellationTokenSource();
        var outputs = new List<ObservedOutput>();
        using var session = fixture.Session((_, _) => Task.CompletedTask,
            audio: new("low-latency", permission.Token, () =>
            {
                var sink = new ObservedOutput();
                outputs.Add(sink);
                return sink.Open();
            }));
        var run = session.RunAsync(fixture.Token);
        var initial = await fixture.ReadConfiguration();
        var access = new RemoteControlAccess(1, 1, "observer", null);
        await fixture.Acknowledge(initial, access, audio: true);
        await session.Ready.WaitAsync(fixture.Token);
        var destination = new IPEndPoint(IPAddress.Loopback, initial.MediaAudioEndpoint!.Port);
        using var host = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var encoder = new WindowsOpusAudioEncoder("low-latency");
        var saved = Array.Empty<byte>();
        async Task SendFour(int start)
        {
            for (int i = start; i < start + 4; ++i)
            {
                saved = fixture.Media.SealNext(EncodeNoise(encoder, i), (ulong)i * 960, 1);
                await host.SendAsync(saved, destination, fixture.Token);
            }
        }
        await SendFour(0);
        await outputs[0].Ready.Task.WaitAsync(fixture.Token);
        var mute = session.SetFocusedAsync(false, fixture.Token);
        var quiet = await fixture.ReadConfiguration();
        quiet.Validate(IPAddress.Loopback, fixture.SessionId);
        Require(outputs.Count == 1 && outputs[0].Released && outputs[0].Renders == 4 && !session.ReceivingAudio &&
            quiet.AudioRedirectionEnabled == false && quiet.MediaAudioEndpoint is null && quiet.AudioTransport == "disabled",
            "The device or audio route outlived demotion.");
        await fixture.Acknowledge(quiet, access);
        await mute.WaitAsync(fixture.Token);
        var play = session.SetFocusedAsync(true, fixture.Token);
        var resumed = await fixture.ReadConfiguration();
        resumed.Validate(IPAddress.Loopback, fixture.SessionId);
        Require(resumed.MediaAudioEndpoint == initial.MediaAudioEndpoint && resumed.MediaSessionId == initial.MediaSessionId &&
            outputs.Count == 1, "Promotion changed the approved media endpoint or opened audio before approval.");
        await fixture.Acknowledge(resumed, access, audio: true);
        await fixture.Send(Frame(2), RemoteControlSecurePacketType.Screen);
        await play.WaitAsync(fixture.Token);
        await host.SendAsync(saved, destination, fixture.Token);
        await SendFour(4);
        await outputs[1].Ready.Task.WaitAsync(fixture.Token);
        await permission.CancelAsync();
        await ThrowsAsync<InvalidOperationException>(() => run);
        Require(outputs.Count == 2 && outputs[1].Released && outputs.Sum(item => item.Renders) == 8,
            "Resuming the foreground host played old samples or kept an output.");
    }

    private static Task AudioQueue()
    {
        using var encoder = new WindowsOpusAudioEncoder("low-latency");
        var data = EncodeNoise(encoder, 0);
        static TimeSpan At(int ms) => TimeSpan.FromMilliseconds(ms);
        var output = new byte[WindowsOpusAudioEncoder.InterleavedSamples * sizeof(float)];
        RealtimeMediaOpenedPacket Packet(ulong sequence) => new(data.ToArray(), 1, sequence, sequence * 960, 1, sequence + 42);
        using var queue = new DesktopAudioPlayout("low-latency");
        Require(queue.Enqueue(Packet(1), At(0)) && queue.Enqueue(Packet(0), At(8)), "Reordering failed.");
        var replay = Packet(1);
        Require(!queue.Enqueue(replay, At(18)) && replay.Payload.All(b => b == 0) && !queue.TryRead(At(39), output),
            "Duplicate retained audio or playback preceded the configured delay.");
        Require(queue.TryRead(At(40), output) && !queue.TryRead(At(59), output) && queue.TryRead(At(60), output),
            "A reordered packet was lost or delivered at the wrong time.");
        Require(!queue.TryRead(At(80), output) && queue.Concealed == 0 && !queue.Enqueue(Packet(0), At(80)),
            "A stale datagram or an unconfirmed gap produced output.");
        Require(queue.Enqueue(Packet(3), At(81)) && queue.TryRead(At(82), output) && queue.Concealed == 1 &&
            queue.TryRead(At(100), output) && queue.Buffered == 0, "A confirmed single loss broke the playout clock.");
        Throws<InvalidDataException>(() => queue.Enqueue(Packet(4) with { Flags = 2 }, At(110)));
        Throws<InvalidDataException>(() => queue.Enqueue(Packet(4) with { Payload = [] }, At(110)));
        for (ulong seq = 4; seq < 19; seq++) queue.Enqueue(Packet(seq), At(115));
        Require(queue.Buffered == 5 && queue.Discarded == 10 && !queue.Enqueue(Packet(4), At(125)),
            "Desktop audio exceeded its 100 ms backlog or admitted stale audio.");
        using var high = new DesktopAudioPlayout("high-fidelity");
        high.Enqueue(Packet(7) with { Flags = 2 }, At(5));
        Require(!high.TryRead(At(144), output) && high.TryRead(At(145), output), "The high fidelity startup delay changed.");
        return Task.CompletedTask;
    }

    private static Task AudioPriming()
    {
        foreach (bool longer in new[] { false, true })
        {
            var device = new AudioCaptureReceiveSessionTests.NativeDevice(new());
            device.Client.ExpectedFormat = new(48_000, 2, 32, 32, true, 3);
            var samples = new byte[7_680];
            MemoryMarshal.Cast<byte, float>(samples.AsSpan()).Fill(0.25f);
            using (var output = new WindowsDesktopAudioOutput(device))
            {
                output.Render(samples, longer, CancellationToken.None);
                Require(device.Client.StartCalls == (longer ? 0 : 1), "Incorrect pre-roll boundary.");
                if (longer) output.Render(samples, false, CancellationToken.None);
                Require(device.Client.StartCalls == 1 && device.Client.QueuedFrames == (longer ? 1920 : 960) &&
                    device.Client.Submissions.All(block => block.SequenceEqual(samples)),
                    "The device was padded or submitted the wrong packet.");
                using var stop = new CancellationTokenSource();
                stop.Cancel();
                Throws<OperationCanceledException>(() => output.Render(samples, false, stop.Token));
            }
            Require(device.DisposeCalls == 1 && device.Client.DisposeCalls == 1 && !device.WrongThread,
                "The output was not disposed on its opening thread.");
        }
        return Task.CompletedTask;
    }

    private sealed class ObservedOutput : IDesktopAudioOutput
    {
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Renders;
        internal bool Released;
        internal int ThreadId = -1;

        public void Render(byte[] pcm, bool moreBuffered, CancellationToken token)
        {
            Require(!Released && ThreadId == Environment.CurrentManagedThreadId, "Output moved to another owner.");
            token.ThrowIfCancellationRequested();
            var samples = MemoryMarshal.Cast<byte, float>(pcm);
            double energy = 0;
            foreach (var sample in samples) energy += sample * sample;
            Require(samples.Length == 1920 && energy > 0.01 && double.IsFinite(energy), "Missing the stereo signal.");
            var count = Interlocked.Increment(ref Renders);
            if (count == 4) Ready.TrySetResult();
            if (count == 5) Resumed.TrySetResult();
        }

        public void Dispose()
        {
            Require(!Released && ThreadId == Environment.CurrentManagedThreadId, "Wrong output cleanup owner.");
            Released = true;
        }

        internal IDesktopAudioOutput Open()
        {
            Require(ThreadId == -1, "Output reopened.");
            ThreadId = Environment.CurrentManagedThreadId;
            return this;
        }
    }

    private static async Task AudioPlayback()
    {
        foreach (var mode in new[] { "low-latency", "high-fidelity" })
        {
            using var fixture = new Fixture();
            using var consent = new CancellationTokenSource();
            var target = new ObservedOutput();
            using var session = fixture.Session((_, _) => Task.CompletedTask, audio: new(mode, consent.Token, target.Open));
            var run = session.RunAsync(fixture.Token);
            var config = await fixture.ReadConfiguration();
            config.Validate(IPAddress.Loopback, fixture.SessionId);
            Require(config.AudioRedirectionEnabled == true && config.AudioMode == mode &&
                config.MediaFallbackPolicy == "fail-fast" && config.CompatibilityAudioFallbackEnabled == false &&
                config.MediaAudioEndpoint is { Host: "127.0.0.1", Port: > 0 } && !session.Ready.IsCompleted,
                "The request changed its media binding or falsely reported readiness.");
            var destination = new IPEndPoint(IPAddress.Loopback, config.MediaAudioEndpoint!.Port);
            using var host = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var encoder = new WindowsOpusAudioEncoder(mode);
            var packets = Enumerable.Range(0, 4).Select(i => fixture.Media.SealNext(EncodeNoise(encoder, i), (ulong)i * 960,
                mode == "low-latency" ? (ushort)1 : (ushort)2)).ToArray();
            var invalid = packets[0].ToArray();
            invalid[^1] ^= 1;
            await host.SendAsync(invalid, destination, fixture.Token);
            await host.SendAsync(new byte[2048], destination, fixture.Token);
            Require(target.Renders == 0 && session.Access is null, "Desktop sound preceded the grant.");
            await fixture.Acknowledge(config, new(1,1,"observer",null),audio:true);
            Require(!(await session.Ready).AllowsInput, "Playback enabled remote input.");
            foreach (var index in new[] { 1, 1, 0, 2, 3, 3 }) await host.SendAsync(packets[index], destination, fixture.Token);
            await target.Ready.Task.WaitAsync(fixture.Token);
            await consent.CancelAsync();
            await ThrowsAsync<InvalidOperationException>(() => run);
            Require(target.Released && target.Renders == 4 && session.Access is null,
                "Withdrawal retained the observer or a duplicate produced sound.");
        }
    }

    private static async Task QuietEndpoint()
    {
        using var fixture = new Fixture(TimeSpan.FromSeconds(16));
        using var permission = new CancellationTokenSource();
        var output = new ObservedOutput();
        using var session = fixture.Session((_, _) => Task.CompletedTask,
            audio: new("low-latency", permission.Token, output.Open));
        var activities = new List<bool>();
        session.AudioActivityChanged += () => activities.Add(session.ReceivingAudio);
        var run = session.RunAsync(fixture.Token);
        var request = await fixture.ReadConfiguration();
        var destination = new IPEndPoint(IPAddress.Loopback, request.MediaAudioEndpoint!.Port);
        using var host = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var encoder = new WindowsOpusAudioEncoder("low-latency");
        await fixture.Acknowledge(request, new(1, 1, "observer", null), audio: true);
        await session.Ready.WaitAsync(fixture.Token);
        try
        {
            var duplicate = Array.Empty<byte>();
            for (int n = 0; n < 4; n++)
            {
                duplicate = fixture.Media.SealNext(EncodeNoise(encoder, n), (ulong)n * 960, 1);
                await host.SendAsync(duplicate, destination, fixture.Token);
            }
            await output.Ready.Task.WaitAsync(fixture.Token);
            await Task.Delay(TimeSpan.FromSeconds(3), fixture.Token);
            await host.SendAsync(duplicate, destination, fixture.Token);
            await Task.Delay(TimeSpan.FromSeconds(3.4), fixture.Token);
            if (run.IsCompleted) await run;
            Require(output.Renders == 4 && !session.ReceivingAudio && session.Access is { AllowsInput: false },
                "A quiet loopback endpoint must not generate samples or revoke an active desktop.");
            await host.SendAsync(fixture.Media.SealNext(EncodeNoise(encoder, 4), 4 * 960, 1), destination, fixture.Token);
            await output.Resumed.Task.WaitAsync(fixture.Token);
        }
        finally
        {
            await permission.CancelAsync();
            await ThrowsAsync<InvalidOperationException>(() => run);
        }
        Require(output.Renders == 5 && output.Released && session.Access is null && !session.ReceivingAudio &&
            activities.SequenceEqual([true, false, true]), "Quiet endpoint did not resume cleanly.");
    }

    private static async Task AudioNoFallback()
    {
        using var consent = new CancellationTokenSource();
        using (var fixture = new Fixture())
        using (var session = fixture.Session((_,_) => Task.CompletedTask,
            audio: new("low-latency", consent.Token, () => throw new IOException("Output unavailable"))))
        {
            await ThrowsAsync<IOException>(() => session.RunAsync(fixture.Token));
            await ThrowsAsync<IOException>(async () => _ = await session.Ready);
            Require(session.Access is null, "Unavailable output substituted a silent session.");
        }
        foreach (bool audio in new[] { true, false })
        {
            using var fixture = new Fixture();
            var sink = new ObservedOutput();
            using var session = fixture.Session((_,_) => Task.CompletedTask,
                audio: audio ? new("low-latency", consent.Token, sink.Open) : null);
            var run = session.RunAsync(fixture.Token);
            await fixture.Acknowledge(await fixture.ReadConfiguration(), new(1, 1, "observer", null), audio: !audio);
            await ThrowsAsync<InvalidDataException>(() => run);
            await ThrowsAsync<InvalidDataException>(async () => _ = await session.Ready);
            Require(sink.Released == audio && sink.Renders == 0 && session.Access is null,
                "A mismatched audio receipt started playback or leaked a device.");
        }
    }

    private static async Task SelectedProfile()
    {
        var model = new SkyBridgeSettings
        {
            VideoResolution = "apple5k", VideoFrameRate = "fps120", VideoCompressionQuality = "none",
            RdCompressionLevelDisplay = 50.5, EnableHardwareAcceleration = false, RdFullScreenMode = true,
            RdBufferSize = 65536, ConnectionTimeout = 17, MouseSensitivity = 1.5,
            RdKeyFrameInterval = 0, RdLowLatency = false, RdPreferAppleEncoder = false
        };
        var profile = DesktopStreamPreferences.From(model);
        model.VideoResolution = "hd720p";
        using var fixture = new Fixture();
        using var session = fixture.Session((_, _) => Task.CompletedTask, preferences: profile);
        var run = session.RunAsync(fixture.Token);
        var config = await fixture.ReadConfiguration();
        config.Validate(System.Net.IPAddress.Loopback, "lan");
        Require(config is { Width: 5120, Height: 2880, TargetFrameRate: 120, KeyFrameInterval: 120,
            QualityPreset: "ultra", VideoCompressionLevel: 51, EnableHardwareAcceleration: false,
            EnableAppleSiliconOptimization: false, LowLatencyMode: false, RefreshStrategy: "balanced",
            JitterBufferFrames: 2, LossRecoveryMode: "balanced",
            AudioRedirectionEnabled: false, ClipboardSyncEnabled: false, ScreenFrameTransport: "sbrf-v1" } &&
            config.RemoteControlSecurityIdentity == ViewerIdentity && config.SupportedVideoFormats.SequenceEqual(["h264"]) &&
            config.RemoteControlAccessVersion == RemoteControlAccess.CurrentVersion && session.Access is null,
            "The encrypted LAN request lost its profile, identity or permissions.");
        Require(profile.FullScreen && profile.MouseSensitivity == 1.5 && profile.SocketBufferBytes == 64 * 1024 * 1024 &&
            profile.ConnectionTimeout == TimeSpan.FromSeconds(17), "Local presentation or network settings drifted.");
        await fixture.Acknowledge(config, new RemoteControlAccess(1, 1, "observer", null));
        Require(!(await session.Ready).AllowsInput, "A display preset granted input.");
        fixture.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => run);
    }

    private static Task PointerOptions()
    {
        var defaults = DesktopPointerPreferences.From(new SkyBridgeSettings());
        Require(defaults == new DesktopPointerPreferences(1, 1, true, true, true, 500), "Unexpected new pointer defaults.");
        Require(DesktopPointerPreferences.From(new() { DoubleClickInterval = 100 }).DoubleClickMilliseconds == 200 &&
            DesktopPointerPreferences.From(new() { DoubleClickInterval = 2000 }).DoubleClickMilliseconds == 1000,
            "Legacy double-click time escaped the shared bounds.");
        var gain = new RemotePointerGain();
        (double X, double Y) Move(double x, double y, double speed = 1, bool accel = true) =>
            gain.Move(4, (x, y), 800, 600, speed, accel);
        Require(Move(10, 20) == (10, 20) && Move(58, 20) == (58, 20) && Move(130, 20) == (166, 20) &&
            Move(130, 20) == (166, 20) && Move(240, 20) == (386, 20) && Move(245, 20, 5) == (411, 20),
            "Acceleration did not follow the 48-pixel threshold and twofold ceiling.");
        gain.Reset();
        Require(Move(10, 20) == (10, 20) && Move(130, 20, 1, false) == (130, 20), "Acceleration persisted after disable.");
        Throws<ArgumentOutOfRangeException>(() => Move(15, 15, 5.01));
        var wheel = new RemoteWheel();
        int Steps(int amount, double scale = 1, uint id = 3, bool horizontal = false, bool enabled = true) =>
            wheel.Steps(id, horizontal, amount, defaults with { ScrollSensitivity = scale, Scrolling = enabled });
        Require(Steps(60) == 0 && Steps(-60, horizontal: true) == 0 && Steps(60) == 1 &&
            Steps(-60, horizontal: true) == -1, "Precision scroll or axis attribution failed.");
        Require(Steps(120, .1) == 0 && Steps(1080, .1) == 1 && Steps(120, 5) == 5 &&
            Steps(int.MaxValue, 5) == 8 && Steps(int.MinValue, 5) == -8, "Scroll gain or burst limit failed.");
        wheel.Reset();
        Require(Steps(60) == 0 && Steps(60, id: 4) == 0 && Steps(120, id: 4, enabled: false) == 0 &&
            Steps(60, id: 4) == 0, "Scrolling leaked across devices or permissions.");
        wheel.Reset();
        Require(Steps(60, id: 4) == 0, "Old wheel events survived focus loss.");

        var clicks = new RemoteClickSequence();
        int? Click(string type, double t, double x = 10) => clicks.Classify(type, x, 20, t, 500);
        Require(Click("leftMouseDown", 1) == 1 && Click("leftMouseUp", 1.1) == 1 &&
            Click("rightMouseDown", 1.2) == 1 && Click("mouseMoved", 1.4) is null &&
            Click("leftMouseDown", 1.5, 18) == 2 && Click("rightMouseUp", 1.6) == 1 &&
            Click("leftMouseUp", 1.7) == 2, "Button independence, distance or interval boundary lost.");
        Require(Click("leftMouseDown", 1.8, 9) == 1 && Click("leftMouseUp", 2) == 1 &&
            Click("leftMouseDown", 2.301, 9) == 1 && Click("leftMouseDown", 2.2, 9) == 1,
            "Distant, expired or reversed clicks combined.");
        clicks.Reset();
        Require(Click("leftMouseDown", 2.3) == 1, "A new grant inherited a click.");
        return Task.CompletedTask;
    }

    private static Task PointerGain()
    {
        var gain = new RemotePointerGain();
        Require(gain.Move(1, (10, 10), 100, 100, 2) == (10, 10) &&
            gain.Move(1, (15, 8), 100, 100, 2) == (20, 6) && gain.Move(1, (15, 8), 100, 100, 2) == (20, 6),
            "Button replay, or incorrect motion gain.");
        Require(gain.Move(1, (90, 0), 100, 100, 2) == (99, 0) && gain.Move(1, (0, 99), 100, 100, 0.1) == (0, 99),
            "An edge was inaccessible.");
        Require(gain.Move(2, (20, 20), 100, 100, 2) == (20, 20) &&
            gain.Move(2, (30, 30), 200, 100, 2) == (30, 30), "A new device or video size reused the previous origin.");
        gain.Reset();
        Require(gain.Move(2, (10, 10), 200, 100, 2) == (10, 10), "A grant inherited the old pointer.");
        Throws<ArgumentOutOfRangeException>(() => gain.Move(2, (0, 10), 1, 100, 2));
        Throws<ArgumentOutOfRangeException>(() => gain.Move(2, (double.NaN, 0), 100, 100, 2));
        Throws<ArgumentOutOfRangeException>(() => gain.Move(2, (100, 0), 100, 100, 2));
        Throws<ArgumentOutOfRangeException>(() => gain.Move(2, (25, 25), 100, 100, double.NaN));
        return Task.CompletedTask;
    }

    private static Task DeliveryBudget()
    {
        static TimeSpan Ms(int value) => TimeSpan.FromMilliseconds(value);
        var profile = DesktopStreamPreferences.From(new SkyBridgeSettings
            { RdBandwidthLimit = 2, EnableAdaptiveBitrate = true, RdEnableAdaptiveQuality = true });
        var delivery = new DesktopFrameDelivery(profile, 30, 8_000_000);
        Require(delivery.Bitrate == 2_000_000 && delivery.Delay(Ms(0)) == TimeSpan.Zero, "Wrong initial budget.");
        delivery.Delivered(Ms(0), Ms(800), 20_000);
        Require(delivery.Delay(Ms(800)) == Ms(250), "Slow receiver received another frame immediately.");
        delivery.Delivered(Ms(1050), Ms(1850), 20_000);
        delivery.Delivered(Ms(2100), Ms(2900), 20_000);
        Require(delivery.Bitrate == 1_500_000, "Sustained delivery pressure left video bitrate unchanged.");
        for (int window = 0; window < 3; window++)
        {
            for (int sample = 0; sample < 3; sample++)
            {
                var now = 3200 + 3000 * window + 1000 * sample;
                delivery.Delivered(Ms(now), Ms(now + 1), 25_000);
                Require(delivery.Delay(Ms(now + 1)) == Ms(99), "Idle time accumulated video credit.");
            }
            Require(delivery.Bitrate == Math.Min(2_000_000, 1_750_000 + window * 250_000), "Recovery overshot the local ceiling.");
        }
        var fixedRate = new DesktopFrameDelivery(DesktopStreamPreferences.From(new SkyBridgeSettings
            { RdBandwidthLimit = 0.064, EnableAdaptiveBitrate = false, RdEnableAdaptiveQuality = false }), 60, 800_000);
        for (int n = 0; n < 3; n++) fixedRate.Delivered(Ms(1000 * n), Ms(1000 * n + 900), 8_000);
        Require(fixedRate.Bitrate == 64_000 && fixedRate.Delay(Ms(2950)) == Ms(50), "Low bandwidth floor was not respected.");
        Throws<InvalidDataException>(() => delivery.Delivered(Ms(18000), Ms(17999), 5));
        Throws<InvalidDataException>(() => delivery.Delivered(Ms(18000), Ms(18001), 0));
        Throws<ArgumentOutOfRangeException>(() => new DesktopFrameDelivery(profile, 121, 400_000));
        return Task.CompletedTask;
    }

    private static Task PointerMotion()
    {
        var filter = new RemotePointerMotionFilter();
        Require(filter.Accept(1, 100, 200), "First actual movement must be forwarded.");
        for (var count = 0; count < 1000; count++)
            Require(!filter.Accept(1, 100, 200), "A stationary cursor must not be replayed.");
        Require(filter.Accept(1, 101, 200), "Changed coordinates must preserve movement, including OS-injected input.");
        Require(filter.Accept(2, 101, 200), "A new pointer has a distinct movement lifetime.");
        Require(!filter.Accept(2, double.NaN, 200), "Nonfinite input cannot poison the stored position.");
        filter.Reset();
        Require(filter.Accept(2, 101, 200), "A fresh grant or focus lifetime must accept its initial position.");
        return Task.CompletedTask;
    }

    private static Task DecodeScreen()
    {
        var packet = Frame();
        var frame = RemoteControlWire.DecodeH264Frame(packet);
        Require(frame.Width == 1280 && frame.Height == 720 && frame.Sequence == 1 && frame.IsKeyFrame &&
            frame.Bytes.AsSpan().SequenceEqual(AccessUnit), "Decoded frame does not match the source access unit.");
        foreach (var offset in new[] { 0, 4, 5, 6, 7, 8, 12, 32 })
        {
            var invalid = packet.ToArray(); invalid[offset] ^= 0x80;
            Throws<InvalidDataException>(() => RemoteControlWire.DecodeH264Frame(invalid));
        }
        var missingSequence = packet.ToArray(); BinaryPrimitives.WriteUInt64BigEndian(missingSequence.AsSpan(24), 0);
        Throws<InvalidDataException>(() => RemoteControlWire.DecodeH264Frame(missingSequence));
        Throws<InvalidDataException>(() => RemoteControlWire.DecodeH264Frame(packet.AsSpan(0, 35)));
        Throws<InvalidDataException>(() => RemoteControlWire.DecodeH264Frame(packet.AsSpan(0, packet.Length - 1)));
        return Task.CompletedTask;
    }

    private static Task PhysicalKeyMapping()
    {
        foreach (var mac in new ushort[] { 0x00, 0x24, 0x38, 0x3c, 0x3b, 0x3e, 0x3a, 0x3d, 0x36, 0x37, 0x4c, 0x7b, 0x7e })
            Require(WindowsRemoteInputPolicy.TryMapWindowsKey(WindowsRemoteInputPolicy.MapMacKey(mac), out var restored) && restored == mac,
                $"Physical key 0x{mac:x2} did not preserve its side and scan-code semantics.");
        Require(WindowsRemoteInputPolicy.TryMapWindowsKey(WindowsRemoteInputPolicy.MapMacKey(0x34), out var enter) && enter == 0x4c,
            "The legacy keypad Enter alias must use its canonical sending position.");
        Require(!WindowsRemoteInputPolicy.TryMapWindowsKey(new(0xffff), out _), "An unknown scan code must not become an arbitrary remote key.");
        return Task.CompletedTask;
    }

    private static Task ViewerPointerMapping()
    {
        Require(WindowsRemoteInputPolicy.MapViewerPointer(500, 500, 1000, 1000, 800, 400, false) == (400d, 200d),
            "The host expects visible-frame pixels, not normalized coordinates.");
        Require(WindowsRemoteInputPolicy.MapViewerPointer(500, 250, 1000, 500, 800, 800, false) == (400d, 400d),
            "Horizontal letterboxing must preserve the image center.");
        Require(WindowsRemoteInputPolicy.MapViewerPointer(100, 249, 1000, 1000, 800, 400, false) is null &&
            WindowsRemoteInputPolicy.MapViewerPointer(249, 100, 1000, 500, 800, 800, false) is null,
            "Black bars must not emit remote pointer presses.");
        Require(WindowsRemoteInputPolicy.MapViewerPointer(1200, 1200, 1000, 1000, 800, 400, true) == (799d, 399d) &&
            WindowsRemoteInputPolicy.MapViewerPointer(-1, -1, 1000, 1000, 800, 400, true) == (0d, 0d),
            "A captured drag release must remain inside the final visible pixel.");
        foreach (var invalid in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            Throws<ArgumentOutOfRangeException>(() => WindowsRemoteInputPolicy.MapViewerPointer(invalid, 0, 1000, 1000, 800, 400, false));
        Throws<ArgumentOutOfRangeException>(() => WindowsRemoteInputPolicy.MapViewerPointer(0, 0, 0, 1000, 800, 400, false));
        return Task.CompletedTask;
    }

    private static async Task VideoBufferRecovery()
    {
        var buffer = new RemoteControlVideoFrameBuffer();
        RemoteH264ScreenFrame Picture(ulong sequence, bool key) =>
            new(AccessUnit, 1280, 720, sequence * 33_333, sequence, key);
        buffer.Enqueue(Picture(1, true));
        buffer.Enqueue(Picture(2, false));
        buffer.Enqueue(Picture(3, false));
        buffer.Enqueue(Picture(4, false));
        buffer.Enqueue(Picture(5, false));
        Require(buffer.Count == 0 && buffer.DroppedFrames == 5,
            "An overloaded prediction chain must retire as a whole.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var next = buffer.ReadAsync(deadline.Token).AsTask();
        Require(!next.IsCompleted, "A dependent frame escaped before refresh.");
        buffer.Enqueue(Picture(6, true));
        buffer.Enqueue(Picture(7, false));
        Require((await next).Sequence == 6 && (await buffer.ReadAsync(deadline.Token)).Sequence == 7,
            "Refresh and its dependent frame changed order.");
        var stopped = buffer.ReadAsync(deadline.Token).AsTask();
        buffer.Complete();
        await ThrowsAsync<ChannelClosedException>(() => stopped);
        Throws<ObjectDisposedException>(() => buffer.Enqueue(Picture(8, true)));
    }

    private static Task VideoBufferDeadline()
    {
        var time = new VideoBufferTime();
        var buffer = new RemoteControlVideoFrameBuffer(time);
        for (ulong sequence = 1; sequence <= 4; sequence++)
            buffer.Enqueue(new(AccessUnit, 1280, 720, sequence, sequence, sequence == 1));
        time.Advance(RemoteControlVideoFrameBuffer.RefreshDeadline - TimeSpan.FromTicks(1));
        buffer.RequireRefreshDeadline();
        time.Advance(TimeSpan.FromTicks(1));
        Throws<TimeoutException>(buffer.RequireRefreshDeadline);
        Throws<TimeoutException>(() => buffer.Enqueue(new(AccessUnit, 1280, 720, 5, 5, true)));
        buffer.Complete();
        return Task.CompletedTask;
    }

    private static async Task RevocationWithSlowDecoder()
    {
        using var fixture = new Fixture();
        var buffer = new RemoteControlVideoFrameBuffer();
        var revoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = fixture.Session((frame, _) => { buffer.Enqueue(frame); return Task.CompletedTask; },
            access => { if (!access.AllowsInput) revoked.TrySetResult(); });
        var run = session.RunAsync(fixture.Token);
        await fixture.Acknowledge(await fixture.ReadConfiguration(), new RemoteControlAccess(1, 1, "controller", Guid.NewGuid()));
        _ = await session.Ready;
        for (ulong sequence = 1; sequence <= 10; sequence++)
            await fixture.Send(Frame(sequence), RemoteControlSecurePacketType.Screen);
        await fixture.Send(RemoteControlWire.EncodeMessage("controlAccess", new RemoteControlAccess(1, 2, "observer", null)), RemoteControlSecurePacketType.Control);
        await revoked.Task.WaitAsync(fixture.Token);
        Require(buffer.Count <= RemoteControlVideoFrameBuffer.Capacity && buffer.DroppedFrames > 0 && session.Access?.AllowsInput == false,
            "Slow decoding blocked revocation or escaped its frame bound.");
        fixture.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => run);
        buffer.Complete();
    }

    private sealed class VideoBufferTime : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        internal void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
    }

    private static Task VideoPresentationClock()
    {
        foreach (var fps in new[] { 15, 30, 60, 120 })
        {
            var clock = new RemoteControlVideoTimeline(fps);
            Require(clock.Next(TimeSpan.Zero) == TimeSpan.Zero &&
                clock.Next(TimeSpan.Zero).Ticks == TimeSpan.TicksPerSecond / fps, "Presentation ignored the requested frame rate.");
        }
        Throws<ArgumentOutOfRangeException>(() => new RemoteControlVideoTimeline(0));
        Throws<ArgumentOutOfRangeException>(() => new RemoteControlVideoTimeline(121));
        var timeline = new RemoteControlVideoTimeline(30);
        Require(timeline.FrameDuration == TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 30), "The 30 fps interval changed.");
        Require(timeline.Next(TimeSpan.Zero) == TimeSpan.Zero, "Initial live video must start immediately.");
        Require(timeline.Next(TimeSpan.Zero) == timeline.FrameDuration,
            "The decoder's buffered samples must preserve order.");
        Require(timeline.Next(TimeSpan.FromSeconds(5)) == TimeSpan.FromSeconds(5),
            "Resuming after a stall must catch up to the player's current clock.");
        Require(timeline.Next(TimeSpan.FromSeconds(5)) == TimeSpan.FromSeconds(5) + timeline.FrameDuration,
            "A clock paused for buffering must not introduce a remote capture-time gap.");
        Throws<ArgumentOutOfRangeException>(() => timeline.Next(TimeSpan.FromTicks(-1)));
        return Task.CompletedTask;
    }

    private static async Task RejectUnapprovedVideo()
    {
        using var fixture = new Fixture();
        using var session = fixture.Session((_, _) => throw new InvalidOperationException("Unapproved pixels reached the renderer."));
        var run = session.RunAsync(fixture.Token);
        _ = await fixture.ReadConfiguration();
        await fixture.Send(Frame(), RemoteControlSecurePacketType.Screen);
        await ThrowsAsync<InvalidDataException>(() => run);
        await ThrowsAsync<InvalidDataException>(async () => _ = await session.Ready);
    }

    private static Task ApprovalMetadata()
    {
        ViewerIdentity.Validate();
        foreach (var invalid in new[]
        {
            ViewerIdentity with { AccountDisplayName = "" },
            ViewerIdentity with { NebulaId = " " },
            ViewerIdentity with { DeviceId = "bad\nidentity" },
            ViewerIdentity with { DeviceName = new string('界', 43) }
        }) Throws<InvalidDataException>(invalid.Validate);
        return Task.CompletedTask;
    }

    private static async Task ApprovalAndHandoff()
    {
        using var fixture = new Fixture();
        var rendered = new TaskCompletionSource<RemoteH264ScreenFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observerArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = fixture.Session((frame, _) => { rendered.TrySetResult(frame); return Task.CompletedTask; },
            access => { if (!access.AllowsInput) observerArrived.TrySetResult(); });
        var run = session.RunAsync(fixture.Token);
        var configuration = await fixture.ReadConfiguration();
        Require(configuration.RemoteControlAccessVersion == 1 && configuration.PreferredCodec == "h264" &&
            configuration.AudioTransport == "disabled" && configuration.EnableHardwareAcceleration &&
            configuration.EnableAppleSiliconOptimization && configuration.DamageTrackingEnabled == false,
            "Viewer must include the required optimization flag and explicitly disable the optional damage-report channel.");
        Require(configuration.RemoteControlSecurityIdentity == ViewerIdentity,
            "The host approval request lost the current account or authenticated device identity.");
        var grant = new RemoteControlAccess(1, 1, "controller", Guid.NewGuid());
        await fixture.Acknowledge(configuration, grant);
        Require(await session.Ready == grant, "Viewer did not commit the host's approved grant.");
        await fixture.Send(Frame(), RemoteControlSecurePacketType.Screen);
        Require((await rendered.Task.WaitAsync(fixture.Token)).Sequence == 1, "Approved frame was not delivered.");
        await session.SendInputAsync("keyboardEvent", new RemoteKeyEvent("keyDown", 0, 1), grant, fixture.Token);
        var input = fixture.PeerSecure.Open((await fixture.Peer.ReadAsync(fixture.Token)).Span, [RemoteControlSecurePacketType.Control]);
        var message = RemoteControlWire.Decode<RemoteControlMessage>(input.Payload);
        Require(message.InputControlLease == grant.Lease && message.Type == "keyboardEvent", "Input lost its authenticated lease.");
        await fixture.Send(RemoteControlWire.EncodeMessage("controlAccess", new RemoteControlAccess(1, 2, "observer", null)), RemoteControlSecurePacketType.Control);
        await observerArrived.Task.WaitAsync(fixture.Token);
        await ThrowsAsync<RemoteControlViewerInputAuthorityChangedException>(() =>
            session.SendInputAsync("keyboardEvent", new RemoteKeyEvent("keyUp", 0, 2), grant, fixture.Token));
        fixture.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => run);
    }

    internal static async Task ClipboardFromMac()
    {
        using var fixture = new Fixture();
        var port = new RemoteClipboardTests.Port();
        var hub = new RemoteClipboardHub(port, true);
        using var session = fixture.Session((_, _) => throw new InvalidOperationException("Unexpected video."), clipboard: hub.Request());
        var run = session.RunAsync(fixture.Token);
        try
        {
            var configuration = await fixture.ReadConfiguration();
            Require(configuration.ClipboardSyncEnabled, "Clipboard consent was not requested.");
            var grant = new RemoteControlAccess(1, 1, "controller", Guid.NewGuid());
            using var retired = RemoteClipboardPayload.Create("text/plain", "earlier grant"u8.ToArray());
            var bytes = RemoteControlWire.EncodeMessage("clipboard", retired);
            var delayed = fixture.PeerSecure.Seal(bytes, RemoteControlSecurePacketType.Control);
            await fixture.Acknowledge(configuration, grant);
            Require(await session.Ready == grant, "The initial grant was not accepted.");
            await fixture.Peer.SendAsync(delayed, fixture.Token);
            await fixture.Send(RemoteControlWire.EncodeMessage("clipboard", retired, Guid.NewGuid()), RemoteControlSecurePacketType.Control);
            await fixture.Send(RemoteControlWire.EncodeMessage("controlAccess", new RemoteControlAccess(1, 2, "observer", null)), RemoteControlSecurePacketType.Control);
            await fixture.Send(bytes, RemoteControlSecurePacketType.Control);
            await fixture.Send(RemoteControlWire.EncodeMessage("controlAccess", new RemoteControlAccess(1, 3, "controller", Guid.NewGuid())), RemoteControlSecurePacketType.Control);
            await fixture.Send(System.Text.Encoding.UTF8.GetBytes(RemoteClipboardTests.AppleHostNotice), RemoteControlSecurePacketType.Control);
            await port.Expect("SkyBridge 共享 📎"u8.ToArray(), fixture.Token);
            Require(port.Writes == 1 && port.Reads == 0, "An observer or delayed host update reached the viewer.");
        }
        finally
        {
            fixture.Cancel();
            await ThrowsAsync<OperationCanceledException>(() => run);
        }
    }

    internal static IEnumerable<byte[]> SwiftEndResponses()
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "mac-session-ended-v1.json"));
        using var document = System.Text.Json.JsonDocument.Parse(bytes);
        var messages = document.RootElement.GetProperty("messages");
        Require(messages.GetArrayLength() == 4, "Swift receipt fixture is incomplete.");
        RemoteControlMessage Read(int i) => RemoteControlWire.Decode<RemoteControlMessage>(
            System.Text.Encoding.UTF8.GetBytes(messages[i].GetRawText()));
        var initial = Read(0);
        var receipt = RemoteControlWire.Decode<RemoteStreamAcknowledgement>(initial.Payload);
        Require(initial.Type == "streamConfigurationAck" && initial.InputControlLease is null &&
            receipt.ControlAccess is { Role: "observer", Lease: null, Revision: 53 } &&
            receipt.SessionTerminationVersion == 1 && receipt.ScreenFrameTransport == "sbrf-v1", "Swift receipt mismatch.");
        receipt.ControlAccess!.Validate();
        yield return RemoteControlWire.EncodeMessage("streamConfigurationAck", receipt);
        var reasons = new[] { "userStopped", "permissionRevoked", "captureFailed" };
        for (var i = 1; i < 4; i++)
        {
            var message = Read(i);
            var end = RemoteControlWire.Decode<RemoteStreamTermination>(message.Payload);
            end.Validate(receipt.SessionTerminationVersion, receipt.Transaction);
            Require(message.Type == "sessionEnded" && message.InputControlLease is null && end.Reason == reasons[i - 1],
                "Swift termination reason mismatch.");
            yield return RemoteControlWire.EncodeMessage("sessionEnded", end);
        }
    }

    private static Task SwiftEndNotices()
    {
        Require(SwiftEndResponses().ToArray().Length == 4, "Incomplete desktop termination responses.");
        return Task.CompletedTask;
    }

    private static async Task AuthenticatedStop()
    {
        foreach (var reason in new[] { "userStopped", "permissionRevoked" })
        {
            using var fixture = new Fixture();
            using var session = fixture.Session((_, _) => Task.CompletedTask);
            var run = session.RunAsync(fixture.Token);
            var config = await fixture.ReadConfiguration();
            var grant = new RemoteControlAccess(1, 1, "controller", Guid.NewGuid());
            var transaction = config.StreamConfigurationTransaction;
            await fixture.Send(RemoteControlWire.EncodeMessage("streamConfigurationAck", new
            {
                transaction, acceptedAt = 1.0, audioEndpointPresent = false,
                screenFrameTransport = "sbrf-v1", controlAccess = grant, sessionTerminationVersion = 1
            }), RemoteControlSecurePacketType.Control);
            Require(await session.Ready == grant, "Missing initial approval.");
            await fixture.Send(RemoteControlWire.EncodeMessage("sessionEnded",
                new { version = 1, transaction, reason }), RemoteControlSecurePacketType.Control);
            await run.WaitAsync(fixture.Token);
            Require(config.SessionTerminationVersion == 1 && session.EndReason == reason, "The negotiated reason was lost.");
            Require(session.Access is null, "A stopped viewer retained control.");
            await ThrowsAsync<RemoteControlViewerInputAuthorityChangedException>(() =>
                session.SendInputAsync("mouseEvent", new { }, grant, fixture.Token));
        }
    }

    private static async Task RejectInvalidTermination()
    {
        foreach (var mode in new[] { "early", "absent", "wrong", "unknown", "v2", "unsupported", "changed", "lease", "stale", "lost" })
        {
            using var fixture = new Fixture();
            using var session = fixture.Session((_, _) => throw new InvalidOperationException("Unexpected media."));
            var run = session.RunAsync(fixture.Token);
            var cfg = await fixture.ReadConfiguration();
            var transaction = cfg.StreamConfigurationTransaction;
            var grant = new RemoteControlAccess(1, 1, "observer", null);
            var notice = RemoteControlWire.EncodeMessage("sessionEnded",
                new RemoteStreamTermination(mode == "v2" ? 2 : 1, mode == "wrong" ? new(Guid.NewGuid()) : transaction,
                    mode == "unknown" ? "done" : "captureFailed"), mode == "lease" ? Guid.NewGuid() : null);
            var stale = mode == "stale" ? fixture.PeerSecure.Seal(notice, RemoteControlSecurePacketType.Control) : null;
            if (mode != "early")
            {
                int? version = mode switch { "absent" => null, "unsupported" => 2, _ => 1 };
                await fixture.Send(RemoteControlWire.EncodeMessage("streamConfigurationAck",
                    new RemoteStreamAcknowledgement(1, transaction, null, false, "sbrf-v1", null, grant, version)),
                    RemoteControlSecurePacketType.Control);
                if (mode != "unsupported") Require(await session.Ready == grant, "A valid receipt was missed.");
            }
            if (mode == "changed") await fixture.Acknowledge(cfg, grant);
            else if (stale is not null) await fixture.Peer.SendAsync(stale, fixture.Token);
            else if (mode != "unsupported") await fixture.Send(notice, RemoteControlSecurePacketType.Control);
            if (mode == "lost")
            {
                await ThrowsAsync<RemoteCaptureEndedException>(() => run);
                Require(session.EndReason == RemoteStreamTermination.CaptureFailed, "Capture loss was reported as a local stop.");
            }
            else
            {
                await ThrowsAsync<InvalidDataException>(() => run);
                if (mode is "early" or "unsupported") await ThrowsAsync<InvalidDataException>(async () => _ = await session.Ready);
                Require(session.EndReason is null, "An unverified cause reached the user.");
            }
            Require(session.Access is null, "Control remained active after shutdown.");
        }
    }

    private static async Task RejectDifferentTransaction()
    {
        using var fixture = new Fixture();
        using var session = fixture.Session((_, _) => Task.CompletedTask);
        var run = session.RunAsync(fixture.Token);
        var configuration = await fixture.ReadConfiguration();
        await fixture.Acknowledge(configuration with { StreamConfigurationTransaction = new(Guid.NewGuid()) },
            new RemoteControlAccess(1, 1, "observer", null));
        await ThrowsAsync<InvalidDataException>(() => run);
        await ThrowsAsync<InvalidDataException>(async () => _ = await session.Ready);
    }

    private static async Task CancelBackpressuredMedia()
    {
        using var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = fixture.Session(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        var run = session.RunAsync(fixture.Token);
        await fixture.Acknowledge(await fixture.ReadConfiguration(), new RemoteControlAccess(1, 1, "observer", null));
        _ = await session.Ready;
        await fixture.Send(Frame(), RemoteControlSecurePacketType.Screen);
        await entered.Task.WaitAsync(fixture.Token);
        Throws<InvalidOperationException>(() => session.Dispose());
        fixture.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => run);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly CancellationTokenSource _deadline;
        private readonly ProductSessionKeys _keys;
        internal readonly RemoteControlSecureSession PeerSecure;
        internal readonly RealtimeMediaPacketSender Media;
        internal string SessionId => _keys.SessionId;
        internal readonly Transport Local;
        internal readonly Transport Peer;
        internal CancellationToken Token => _deadline.Token;
        internal Fixture(TimeSpan? deadline = null)
        {
            _deadline = new(deadline ?? TimeSpan.FromSeconds(5));
            _keys = ProductHandshakeKeyDerivation.Derive(new byte[32], 0x0102, new byte[32], new byte[32],
                new byte[32], new byte[32], ProductHandshakeRole.Initiator);
            using var peerKeys = ProductHandshakeKeyDerivation.Derive(new byte[32], 0x0102, new byte[32], new byte[32],
                new byte[32], new byte[32], ProductHandshakeRole.Responder);
            PeerSecure = new(peerKeys);
            Media = new(peerKeys);
            (Local, Peer) = Transport.Pair();
        }
        internal RemoteControlViewerSession Session(Func<RemoteH264ScreenFrame, CancellationToken, Task> frame,
            Action<RemoteControlAccess>? access = null, RemoteClipboardRequest? clipboard = null,
            DesktopStreamPreferences? preferences = null, DesktopAudioChoice? audio = null) =>
            new(Local, _keys, ViewerIdentity, frame, access ?? (_ => { }), clipboard, preferences,
                audio is null ? null : new DesktopAudioRoute(IPAddress.Loopback, IPAddress.Loopback, audio));
        internal async Task<RemoteStreamConfiguration> ReadConfiguration()
        {
            var packet = PeerSecure.Open((await Peer.ReadAsync(Token)).Span, [RemoteControlSecurePacketType.Control]);
            var message = RemoteControlWire.Decode<RemoteControlMessage>(packet.Payload);
            Require(message.Type == "streamConfiguration", "The viewer must request its stream before input or video.");
            return RemoteControlWire.Decode<RemoteStreamConfiguration>(message.Payload);
        }
        internal Task Acknowledge(RemoteStreamConfiguration configuration, RemoteControlAccess access, bool audio = false) => Send(
            RemoteControlWire.EncodeMessage("streamConfigurationAck", new RemoteStreamAcknowledgement(1,
                configuration.StreamConfigurationTransaction, null, audio, "sbrf-v1", null, access)), RemoteControlSecurePacketType.Control);
        internal Task Send(byte[] data, RemoteControlSecurePacketType type) => Peer.SendAsync(PeerSecure.Seal(data, type), Token);
        internal void Cancel() => _deadline.Cancel();
        public void Dispose() { _deadline.Cancel(); _deadline.Dispose(); PeerSecure.Dispose(); Media.Dispose(); _keys.Dispose(); }
    }

    internal sealed class Transport(ChannelReader<ReadOnlyMemory<byte>> reader, ChannelWriter<ReadOnlyMemory<byte>> writer) : IProductHandshakeTransport
    {
        public Task<ReadOnlyMemory<byte>> ReadAsync(CancellationToken token) => reader.ReadAsync(token).AsTask();
        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken token) => writer.WriteAsync(data.ToArray(), token).AsTask();
        internal static (Transport, Transport) Pair()
        {
            var left = Channel.CreateBounded<ReadOnlyMemory<byte>>(4);
            var right = Channel.CreateBounded<ReadOnlyMemory<byte>>(4);
            return (new(left.Reader, right.Writer), new(right.Reader, left.Writer));
        }
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
