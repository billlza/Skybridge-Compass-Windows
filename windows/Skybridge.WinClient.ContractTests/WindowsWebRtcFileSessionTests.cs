using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.FileTransfer;
using Skybridge.WinClient.Services.RemoteControl;

internal static partial class WindowsWebRtcFileSessionTests
{
    internal static IReadOnlyList<(string Name, Func<Task> Run)> Cases => OperatingSystem.IsWindows()
        ? [.. PortableCases, ("first LAN file connection compares both operators, verifies signed KEM refresh and saves acknowledged bytes", LanFileFirstPairTests.Run),
            ("passive file-only LAN receives ordinary bytes on its announced port and verifies the saved receipt", LanProductControlResponderTests.NativePassiveFileReadback),
            ("native first pairing writes only mutual consent to DPAPI and reconnects both signed devices after reopening", NativeRememberAndReconnect)]
        : PortableCases;
    private static IReadOnlyList<(string Name, Func<Task> Run)> PortableCases =>
    [
        .. DesktopCases,
        ("WebRTC sends no allocation to an untrusted TLS relay after a trusted local control", WebRtcIceTrustTests.RejectUntrustedRelay),
        ("bundled Apple-style video and data answer keeps valid RTX and removes RTX for an unnegotiated format", WebRtcMediaAnswerTests.InactiveBundledVideo),
        ("WebRTC admission accepts only an issued and currently valid signaling lease", AdmissionLease),
        ("WebRTC distinguishes a lost signaling socket from binding, policy and protocol decisions", SignalingContinuityTests.RunAsync),
        ("WebRTC preserves the bound ICE reader and directs disconnect only to the original room and peer", CurrentPathDescriptionReplayTests.DirectedDepartureAsync),
        ("WebRTC keeps the current JOIN suite distinct from a legacy forward-secret authority", JoinWireSuite),
        ("a signed iPad issuer can deliver its exact JOIN receipt challenge", AppleIssuerChallenge),
        ("An identical authenticated-room description preserves later ICE and rejects changed SDP, room or peer", CurrentPathDescriptionReplayTests.RunAsync),
        ("Mac candidate-enriched offer and answer preserve the accepted description and bound ICE generation", CurrentPathDescriptionReplayTests.EnrichedReplayAsync),
        ("A responder publishes one JOIN per binding and one answer to the admitted issuer", CurrentPathDescriptionReplayTests.AnswererPublishesOneJoinPerBinding),
        ("late WebRTC invites keep valid TURN credentials and renew only the bound room and role", LateTurnLease),
        ("Android's signed WebRTC completion binds the transfer, chunks, receive key and saved bytes", SignedMobileCompletion),
        ("ordinary WebRTC files require approval and a disk-backed exact receipt in both directions", BothDirections),
        ("WebRTC retains every declared digest and accepts the full optional Linux v1 file envelope", FileEnvelopeFields),
        ("WebRTC resends just the unacknowledged chunk and advances one disk receipt after a lost ACK", () => Transfer(true, dropFirstChunkAck: true)),
        ("WebRTC file receiver decline creates no artifact and does not close the session", Decline),
        ("WebRTC scan rejection withholds publication and successful completion after the final chunk", () => Transfer(true, rejectPublication: true)),
        ("WebRTC never sends a rejection for a file already committed when its final ACK cannot be written", LostAckAfterCommit),
        ("a full transfer queue holds WebRTC offers before consent and before opening a file", IncomingWaitsForSlot),
        ("Mac cloud directory accepts only the remembered Mac and its matching read-only reply", CloudDirectory),
        ("WebRTC SAS rejects mismatch, stale transcript, signer change and silent capability downgrade", PairingBoundaries),
        ("the first authenticated offer waits for both comparisons and a successful trust commit", FirstOfferDuringPairingCommit),
        ("the iPad can compare before starting its heartbeat and a silent approved peer still expires", HumanComparisonBeforeHeartbeats),
        ("approved file progress in both directions keeps the original session live across a heartbeat gap", () => Transfer(accept: true, heartbeatGap: true)),
        ("a strict ABI2-only peer binds the exact advertised key and cannot switch to ML-KEM", StrictQOnlyPairing),
        ("mobile DataChannel fragments retain their order and the bounded IPC budget", MobileFragmentAdmission),
        ("an open helper reader can finish while the next ICE snapshot is published", PublishSignalWithActiveReader),
        ("WebRTC native fragments reassemble across headers and reject oversized prefixes", Framing),
    ];

    private sealed class Wire(Func<byte[], byte[]>? bundle = null) : IWebRtcProductControlPlane
    {
        internal Wire? Other;
        internal int Messages;
        public bool IsConnected { get; set; } = true;
        public event Action<byte[]>? MessageReceived;
        public Task SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (!IsConnected || Other is null) throw new IOException("Test link closed.");
            if (bytes.Length > 8192) throw new IOException("SCTP chunk exceeded the shipping helper's IPC limit.");
            Interlocked.Increment(ref Messages);
            var chunk = bytes.ToArray();
            Other.MessageReceived?.Invoke(bundle is null ? chunk : bundle(chunk));
            return Task.CompletedTask;
        }
        internal void Inject(byte[] chunk) => MessageReceived?.Invoke(chunk);
    }

    private sealed class ObservedFileSender(IWebRtcProductControlPlane inner, Action<ReadOnlyMemory<byte>>? inspect = null,
        WebRtcAppSecureSessionKeys? heartbeatGapPeer = null, Func<ReadOnlyMemory<byte>, bool>? drop = null) : IWebRtcProductControlPlane
    {
        public bool IsConnected => inner.IsConnected;
        public event Action<byte[]>? MessageReceived
        {
            add => inner.MessageReceived += value;
            remove => inner.MessageReceived -= value;
        }
        public async Task SendAsync(ReadOnlyMemory<byte> frame, CancellationToken token = default)
        {
            inspect?.Invoke(frame);
            if (drop?.Invoke(frame) == true) return;
            if (heartbeatGapPeer is not null)
            {
                var decoded = WebRtcControlChannelCodec.DecryptAppPayload(frame.Span, heartbeatGapPeer, Enum.GetValues<WebRtcAppSecurePacketType>());
                bool delayChunk;
                try
                {
                    using var document = JsonDocument.Parse(decoded.Payload);
                    var body = document.RootElement;
                    if (decoded.PacketType == WebRtcAppSecurePacketType.AppControl && body.TryGetProperty("heartbeat", out _)) return;
                    delayChunk = decoded.PacketType == WebRtcAppSecurePacketType.FileTransfer && body.GetProperty("op").GetString() == "chunk";
                }
                finally { CryptographicOperations.ZeroMemory(decoded.Payload); }
                if (delayChunk) await Task.Delay(TimeSpan.FromSeconds(4), token);
            }
            await inner.SendAsync(frame, token);
        }
    }

    private static RemoteControlPairingMaterial Peer(string id, string name, byte marker) =>
        RemoteControlPairingMaterial.Create(id, name, Enumerable.Repeat(marker, 1952).ToArray(), new byte[1184]);

    private static LiveWebRtcProductControlContext Context(IWebRtcProductControlPlane plane, RemoteControlPairingMaterial peer, string role) =>
        new(plane, peer.DeviceId, peer.ProtocolPublicKeyFingerprint, role, "mac-product-control-v1", "skybridge",
            "fixture", "local", "remote", "test-pair", 0, new string('c', 64), 1000,
            WebRtcProductControlSecureSessionState.Established, SessionIncarnation: WebRtcProductSessionIncarnation.Create());

    private static async Task LateTurnLease()
    {
        foreach (var address in new[] { "turns:relay.example:443?transport=tcp", "turn:127.0.0.1:3478?transport=udp", "turn:[::1]:3478", "stun:relay.example" })
            Require(IceServerAddress.TryParse(address, out var parsed) && parsed.OriginalString == address, "An authorized relay transport was lost.");
        foreach (var address in new[] { "turn:user@relay.example", "turn:relay.example?password=x", "turn:relay.example?transport=udp&x=y",
                 "turn:relay.example#x", "turn:relay.example?transport=tcp?transport=udp", "stun:relay.example?transport=udp",
                 "turn:relay.example/path", "turn:%40relay.example", "turn:relay.example:65536", "turn:relay.example:" })
            Require(!IceServerAddress.TryParse(address, out _), "An unsupported or credential-bearing address was accepted.");
        var wireDate = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        const string room = "original-room";
        const string role = "initiator";
        const string wsPath = "/ws";
        var origin = CurrentPathSignalServerClient.DefaultBaseUrl;
        string responseRoom = room, responseRole = role, responsePath = wsPath, responseOrigin = origin;
        int expiry = 300;
        bool deny = false;
        using var http = new HttpClient(new RecordingHandler(req =>
        {
            bool turn = req.RequestUri?.AbsolutePath == "/api/turn/credentials";
            if (turn)
                Require(req.Method == HttpMethod.Get && req.Headers.GetValues("X-Device-Id").Single() == "original-device" &&
                    req.Headers.GetValues("X-SkyBridge-Turn-Admission").Single() == "single-use", "TURN request lost device scope.");
            else
                Require(req.Method == HttpMethod.Post && req.RequestUri?.AbsolutePath == "/api/webrtc/session/refresh" &&
                    req.Headers.GetValues("X-SkyBridge-Admission").Single() == "fresh-signed-admission", "Rotation lost signed admission.");
            var json = deny ? """{"error":"turn_admission_token_expired","message":"private-fixture"}""" : turn
                ? JsonSerializer.Serialize(new { username = "test-user", password = "test-password", ttl = 300,
                    expiresAt = wireDate.ToUnixTimeSeconds() + expiry, uris = new[] { "turns:relay.example:5349?transport=tcp", "turn:relay.example:3478?transport=udp" } })
                : JsonSerializer.Serialize(new { sessionId = responseRoom, role = responseRole, sessionToken = "rotated-socket",
                    turnAdmissionToken = "rotated-relay", expiresIn = expiry, wsPath = responsePath, signalingServerOrigin = responseOrigin });
            var reply = new HttpResponseMessage(deny ? System.Net.HttpStatusCode.Unauthorized : System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
            reply.Headers.Date = wireDate;
            return reply;
        }));
        var api = new CurrentPathSignalServerClient(http, new(bearerTokenProvider: _ => Task.FromResult("test-bearer"),
            tenantIdProvider: _ => Task.FromResult("test-tenant")));
        var grant = await api.FetchTurnAsync("original-device", "single-use", default);
        Require(grant.Covers(TimeSpan.FromSeconds(90)), "A 90-second human delay incorrectly discarded a 300-second relay grant.");
        Require(!grant.Covers(TimeSpan.FromMinutes(10)), "A 10-minute invitation was mistaken for the TURN lifetime.");
        var result = await api.RefreshSessionAsync("fresh-signed-admission", room, role, wsPath, default);
        Require(result == ("rotated-socket", "rotated-relay"), "Room rotation lost its paired credentials.");
        foreach (var wrong in new[] { "room", "role", "path", "origin", "expiry" })
        {
            responseRoom = wrong == "room" ? "different-room" : room;
            responseRole = wrong == "role" ? "responder" : role;
            responsePath = wrong == "path" ? "/elsewhere" : wsPath;
            responseOrigin = wrong == "origin" ? "https://different.example" : origin;
            expiry = wrong == "expiry" ? 0 : 300;
            try { await api.RefreshSessionAsync("fresh-signed-admission", room, role, wsPath, default); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("A mismatched refresh was accepted: " + wrong);
        }
        try { await api.FetchTurnAsync("original-device", "single-use", default); throw new InvalidOperationException("Expired TURN credentials accepted."); }
        catch (InvalidDataException) { }
        deny = true;
        try { await api.FetchTurnAsync("original-device", "single-use", default); }
        catch (CurrentPathSignalServerException ex) when (ex.KnownReason == "turn_admission_token_expired" &&
            !ex.Message.Contains("private-fixture", StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("The definite relay rejection was not reported safely.");
    }

    private static async Task AdmissionLease()
    {
        var now = DateTimeOffset.UtcNow;
        var binding = new CurrentPathProtocolIdentityBinding("windows-admission-fixture", CurrentPathProtocolSigningAlgorithm.MLDsa65, new byte[1952]);
        var challenge = new CurrentPathAdmissionChallenge("fixture", "nonce", "tenant", "user", binding.DeviceId,
            "address-hash", "1.0.2", CurrentPathSignalServerClient.DefaultProtocolVersion, "issued", now.AddMinutes(-1), now.AddMinutes(1));
        async Task<CurrentPathAdmissionLease> Decode(string state, int start, int end, string token = "fixture", DateTimeOffset? serverDate = null)
        {
            var reference = serverDate ?? now;
            var body = System.Text.Json.JsonSerializer.Serialize(new {
                admissionToken = token, state, issuedAt = reference.AddMinutes(start).ToUnixTimeMilliseconds(),
                expiresAt = reference.AddMinutes(end).ToUnixTimeMilliseconds()
            });
            using var http = new System.Net.Http.HttpClient(new RecordingHandler(_ => {
                var response = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) {
                    Content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json")
                };
                if (serverDate is { } date)
                    response.Headers.Date = DateTimeOffset.FromUnixTimeSeconds(date.ToUnixTimeSeconds());
                return response;
            }));
            var api = new CurrentPathSignalServerClient(http, new(
                bearerTokenProvider: _ => Task.FromResult("fixture"), tenantIdProvider: _ => Task.FromResult("tenant")));
            return await api.CompleteAdmissionAsync(challenge, binding, new byte[] { 1 });
        }

        var lease = await Decode("issued", -1, 1);
        Require(lease.State == "issued" && lease.Token == "fixture", "Issued admission lease was not preserved.");
        foreach (var offset in new[] { -5, 5 })
        {
            var trustedServerDate = DateTimeOffset.FromUnixTimeSeconds(now.AddMinutes(offset).ToUnixTimeSeconds()).AddMilliseconds(750);
            await Decode("issued", 0, 2, serverDate: trustedServerDate);
            try { await Decode("issued", -3, -1, serverDate: trustedServerDate); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("An expired server lease survived workstation clock skew.");
        }
        foreach (var bad in new[] {
            ("active", -1, 1, "fixture"), ("admitted", -1, 1, "fixture"), ("revoked", -1, 1, "fixture"),
            ("unknown", -1, 1, "fixture"), ("issued", -2, -1, "fixture"), ("issued", 1, 2, "fixture"),
            ("issued", 1, -1, "fixture"), ("issued", -1, 1, "")
        })
        {
            try { await Decode(bad.Item1, bad.Item2, bad.Item3, bad.Item4); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("An invalid admission lease was accepted.");
        }
    }

    private static Task FileEnvelopeFields()
    {
        const string full = """
            {"version":1,"op":"metadata","transferId":"00000000-0000-0000-0000-000000000001",
             "senderDeviceId":"source","senderDeviceName":null,"fileName":"room.bin","fileSize":7,
             "chunkSize":65536,"totalChunks":1,"mimeType":null,"chunkIndex":null,"chunkData":null,
             "chunkSha256":null,"nonce":null,"rawSize":null,"receivedBytes":null,"encryption":null,
             "fileSha256":null,"merkleRoot":null,"merkleRootSignature":null,"merkleRootSignatureAlg":null,
             "missingChunks":null,"batchId":null,"batchIndex":null,"batchTotal":null,"relativePath":null,"message":null}
            """;
        static JsonElement Parse(string json)
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return WindowsWebRtcFileSession.NormalizeFileEnvelope(doc.RootElement).Clone();
        }
        var offer = Parse(full);
        Require(offer.EnumerateObject().Count() == 8 && offer.GetProperty("fileSize").GetInt32() == 7 &&
            offer.GetProperty("senderDeviceId").GetString() == "source" && !offer.TryGetProperty("fileSha256", out _) &&
            WebRtcFileCompletionProof.Read(offer) is null, "A null optional field became a declared hash or proof.");
        var digest = Convert.ToBase64String(SHA256.HashData([1,2,3]));
        var signed = full.Replace("\"merkleRoot\":null", $"\"merkleRoot\":\"{digest}\"", StringComparison.Ordinal);
        var nonempty = Parse(signed.Replace("\"fileSha256\":null", $"\"fileSha256\":\"{digest}\"", StringComparison.Ordinal));
        Require(nonempty.GetProperty("fileSha256").GetString() == digest, "A declared digest disappeared.");
        var unknown = Parse(full.Replace("\"nonce\":null", "\"extra\":null", StringComparison.Ordinal));
        Require(unknown.TryGetProperty("extra", out _) && unknown.TryGetProperty("merkleRoot", out _),
            "An unknown layout was treated as the complete Linux envelope.");
        foreach (var invalid in new[] { nonempty, unknown, Parse("{\"merkleRoot\":null}") })
        {
            bool rejected = false;
            try { WebRtcFileCompletionProof.Read(invalid); }
            catch (InvalidDataException) { rejected = true; }
            Require(rejected, "An incomplete proof was silently removed.");
        }
        return Task.CompletedTask;
    }

    private static Task BothDirections() => Transfer(accept: true);

    private static async Task JoinWireSuite()
    {
        var root = Directory.CreateTempSubdirectory("web-join-wire-");
        try
        {
            using var signing = DesktopSigningKey.Generate();
            using var kem = DesktopKemKey.Generate();
            var peer = RemoteControlPairingMaterial.Create("id:" + Guid.NewGuid(), "Peer",
                signing.ExportMLDsaPublicKey(), kem.ExportEncapsulationKey());
            ISessionProtector protector = OperatingSystem.IsWindows() ? new DpapiSessionProtector()
                : new ClassicFileTransferOperationTests.IsolatedProtector();
            using var local = await RemoteControlIdentityStore.LoadOrCreateAsync(root.FullName, "Local", protector: protector);
            var join = WindowsWebRtcPairing.JoinPayload(peer);
            var wire = JsonSerializer.SerializeToUtf8Bytes(join);
            var received = JsonSerializer.Deserialize<CurrentPathWebRtcSignalingPayload>(wire) ?? throw new InvalidDataException();
            var room = new WebRtcRoomIdentity(peer.DeviceId, peer.DeviceName, received);
            var candidate = room.Material;
            var context = new ProductHandshakePeerContext(candidate.DeviceId, candidate.ProtocolPublicKeyFingerprint);
            using var provider = local.CreateWebRtcInitiator(candidate, room);
            var first = await provider.CreateInitiatorMessageAAsync(context);
            Require(first.SupportedSuiteWireIds.SequenceEqual(new ushort[] { 0x0101 }) &&
                first.InitiatorContribution.IsEmpty, "MessageA invented a suite absent from the current JOIN.");
            using var legacy = local.CreateWebRtcInitiator(peer);
            var previous = await legacy.CreateInitiatorMessageAAsync(context);
            Require(previous.SupportedSuiteWireIds.SequenceEqual(new ushort[] { 0x0102 }) &&
                previous.InitiatorContribution.Length == 32, "Existing authority lost its forward-secret contribution.");

            var ml = new LanKemPublicKey(0x0101, peer.MlKem768PublicKey.ToArray());
            var fs = new LanKemPublicKey(0x0102, peer.MlKem768PublicKey.ToArray());
            var identity = new LanProductIdentity(peer.DeviceId, [ml], 0,
                [new("ML-DSA-65", peer.ProtocolPublicKey.ToArray())], Capabilities: [WindowsWebRtcPairing.Capability]);
            var policy = new WebRtcPairingPolicy(false, false, (_,_,_) => throw new Exception("No approval yet"),
                (_,_) => throw new Exception("No persistence yet"));
            var pairing = new WindowsWebRtcPairing(candidate, RandomNumberGenerator.GetBytes(32), policy,
                WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65, room);
            pairing.ReceiveIdentity(identity);
            static void Reject(Action action)
            {
                try { action(); }
                catch (InvalidDataException) { return; }
                throw new InvalidOperationException("A changed room authority was accepted.");
            }
            Reject(() => pairing.ReceiveIdentity(identity with { KemPublicKeys = [fs] }));
            Reject(() => pairing.ReceiveIdentity(identity with { KemPublicKeys = [ml, fs] }));
            Reject(() => room.SelectSuite(candidate, WebRtcProductHandshakeCodec.SuiteQPeriaptPolicyBound));
            var alias = new CurrentPathWebRtcSignalingPayload(protocolSigningAlgorithm: "ML-DSA-65",
                protocolPublicKeyFingerprint: peer.ProtocolPublicKeyFingerprint, protocolPublicKeyBytes: peer.ProtocolPublicKey.ToArray(),
                kemPublicKeys: [new(0x0102, fs.PublicKey)]);
            var fsJoin = new WebRtcRoomIdentity(peer.DeviceId, peer.DeviceName, alias);
            using var upgraded = local.CreateWebRtcInitiator(peer, fsJoin);
            var direct = await upgraded.CreateInitiatorMessageAAsync(context);
            Require(direct.SupportedSuiteWireIds.SequenceEqual(new ushort[] { 0x0102 }) &&
                direct.InitiatorContribution.Length == 32, "An explicit FS room lost its original suite.");
            alias.KemPublicKeys!.Single().PublicKey[0] ^= 1;
            fsJoin.RequireEcho(candidate, [fs]);
            Reject(() => fsJoin.RequireEcho(candidate, [ml]));
            Require(!local.TrustedPeers.Any() && !local.FileTransferPeers.Any(), "A provisional JOIN created trust.");
        }
        finally { root.Delete(true); }
    }

    private static async Task AppleIssuerChallenge()
    {
        var peer = Peer("id:issuer-device", "iPad", 6);
        var join = new CurrentPathWebRtcSignalingPayload(protocolSigningAlgorithm: "ML-DSA-65",
            protocolPublicKeyFingerprint: peer.ProtocolPublicKeyFingerprint, protocolPublicKeyBytes: peer.ProtocolPublicKey.ToArray(),
            kemPublicKeys: [new(0x0101, peer.MlKem768PublicKey.ToArray())], platform: "iOS", osVersion: "26.1");
        var envelope = new CurrentPathWebRtcSignalingEnvelope("issued-room", peer.DeviceId, "id:windows-receiver",
            CurrentPathWebRtcSignalingMessageType.Join, join);
        var wire = System.Text.Json.Nodes.JsonNode.Parse(CurrentPathSignalingFrameCodec.EncodeEnvelope(envelope))!.AsObject();
        wire["payload"]!["joinReceiptNonce"] = Convert.ToBase64String(Enumerable.Range(0,32).Select(n => (byte)n).ToArray());
        var result = CurrentPathSignalingFrameCodec.ParseInboundText(wire.ToJsonString()).Envelope;
        Require(result?.Payload?.ProtocolPublicKeyFingerprint == peer.ProtocolPublicKeyFingerprint, "Lost the signed iPad issuer's JOIN.");
        var payload = result!.Payload!;
        var transcript = WebRtcJoinReceipt.Transcript("issued-room", peer.DeviceId, "id:windows-receiver", peer, payload);
        Require(Convert.ToHexStringLower(SHA256.HashData(transcript)) == "07bcfb88f670bac38955af0ff771888552d0b0cbfcb2072ba3cf602c958ba66e",
            "The signed receipt transcript differs from the big-endian Apple v1 framing.");
        static void Reject(Action check)
        {
            try { check(); } catch (Exception ex) when (ex is InvalidDataException or JsonException) { return; }
            throw new InvalidOperationException("An unrelated or malformed JOIN was eligible for a receipt.");
        }
        void InvalidField(string field, System.Text.Json.Nodes.JsonNode value)
        {
            var changed = wire.DeepClone(); changed["payload"]![field] = value;
            Reject(() => CurrentPathSignalingFrameCodec.ParseInboundText(changed.ToJsonString()));
        }
        InvalidField("joinReceiptVersion", 2);
        InvalidField("joinReceiptNonce", Convert.ToBase64String(new byte[31]));
        InvalidField("joinReceiptSignature", Convert.ToBase64String(new byte[64]));
        InvalidField("undeclaredBootstrapFlag", 1);
        Reject(() => WebRtcJoinReceipt.Transcript("issued-room", "id:other-issuer", "id:windows-receiver", peer, payload));
        Reject(() => WebRtcJoinReceipt.Transcript("issued-room", peer.DeviceId, peer.DeviceId, peer, payload));
        Reject(() => WebRtcJoinReceipt.Transcript("issued-room", peer.DeviceId, "id:windows-receiver", Peer(peer.DeviceId,"Other",7), payload));
        foreach (var replaced in new [] { "duplicate", "key" })
        {
            var changed = wire.DeepClone();
            var keys = changed["payload"]!["kemPublicKeys"]!.AsArray();
            if (replaced == "duplicate") keys.Add(keys[0]!.DeepClone());
            else keys[0]!["publicKey"] = Convert.ToBase64String(Enumerable.Repeat((byte)3,1184).ToArray());
            Reject(() => WebRtcJoinReceipt.Transcript("issued-room", peer.DeviceId, "id:windows-receiver", peer,
                CurrentPathSignalingFrameCodec.ParseInboundText(changed.ToJsonString()).Envelope!.Payload!));
        }
        if (OperatingSystem.IsWindows())
        {
            var folder = Directory.CreateTempSubdirectory("sbwc-join-receipt-").FullName;
            try
            {
                using var receiver = await RemoteControlIdentityStore.LoadOrCreateAsync(folder, "Windows");
                var local = receiver.PublicMaterial;
                var sig = receiver.SignInstalledWebRtcJoin("issued-room", peer.DeviceId, peer, payload);
                var reply = WindowsWebRtcPairing.JoinPayload(local, receiveJoinChallenge: true).WithJoinReceipt(sig);
                using var verifier = MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa65, local.ProtocolPublicKey.Span);
                var original = WebRtcJoinReceipt.Transcript("issued-room", peer.DeviceId, local.DeviceId, peer, payload);
                var other = WebRtcJoinReceipt.Transcript("different-room", peer.DeviceId, local.DeviceId, peer, payload);
                Require(reply.JoinReceiptVersion == 1 && reply.JoinReceiptNonce is null &&
                    verifier.VerifyData(original, reply.JoinReceiptSignature!) && !verifier.VerifyData(other, sig),
                    "Windows did not sign the original room and double-bound device inventory.");
            }
            finally { Directory.Delete(folder,true); }
        }
    }
    private sealed class RoomFileSettings : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("room-preferences-");
        internal SettingsService Service { get; }
        internal RoomFileSettings() => Service = new(new SettingsStore(_root.FullName));
        public void Dispose()
        {
            Service.Dispose();
            _root.Delete(true);
        }
    }

    private static Task Decline() => Transfer(accept: false);

    private static async Task IncomingWaitsForSlot()
    {
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "sb-incoming-slot-" + Guid.NewGuid().ToString("N")));
        var slots = new FileTransferSlots();
        slots.SetLimit(1);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var otherTransfer = await slots.AcquireAsync(stop.Token);
        var peer = Peer("id:slot-peer", "Peer", 6);
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool atDestination = false, prompted = false;
        try
        {
            using var files = new RoomFileSettings();
            var worker = new WindowsWebRtcIncomingFiles(Task.FromResult(peer), new(() => { atDestination = true; return directory.FullName; },
                (_, _, _) => { prompted = true; return Task.FromResult(false); }, _ => { }, (_, _, _) => { }, Slots: slots),
                files.Service, (data, _) =>
                {
                    Require(JsonSerializer.SerializeToElement(data).GetProperty("op").GetString() == "error", "A declined file was acknowledged.");
                    rejected.TrySetResult(); return Task.CompletedTask;
                }, effect => effect(), new byte[32]);
            Require(worker.TryEnqueue(JsonSerializer.SerializeToElement(new { version = 1, op = "metadata", transferId = Guid.NewGuid().ToString("D"),
                senderDeviceId = peer.DeviceId, fileName = "queued.txt", fileSize = 0, chunkSize = 65536, totalChunks = 0 })), "A permitted file message was refused.");
            var running = worker.RunAsync(stop.Token);
            try
            {
                Require(atDestination && !prompted && Directory.GetFiles(directory.FullName).Length == 0, "A saturated receiver admitted the next file.");
                otherTransfer.Dispose();
                await rejected.Task.WaitAsync(stop.Token);
                Require(prompted && Directory.GetFiles(directory.FullName).Length == 0, "The next file did not follow normal consent after release.");
            }
            finally { stop.Cancel(); try { await running; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { } }
        }
        finally { directory.Delete(true); }
    }

    private static async Task LostAckAfterCommit()
    {
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "sb-lost-ack-" + Guid.NewGuid().ToString("N")));
        var peer = Peer("id:lost-ack-peer", "Peer", 7);
        var id = Guid.NewGuid().ToString("D");
        var digest = SHA256.HashData([]);
        int committed = 0;
        Task Reply(object data, CancellationToken _)
        {
            var op = JsonSerializer.SerializeToElement(data).GetProperty("op").GetString();
            if (op == "completeAck")
            {
                Require(committed == 1 && File.Exists(Path.Combine(directory.FullName, "saved.txt")), "A success receipt preceded the durable commit.");
                throw new IOException("Final ACK write failed");
            }
            if (op == "error") throw new InvalidOperationException(committed == 1
                ? "The receiver rejected a file it had already saved." : "The receiver rejected the offer before the failure condition was reached.");
            return Task.CompletedTask;
        }
        try
        {
            using var files = new RoomFileSettings();
            var receiver = new WindowsWebRtcIncomingFiles(Task.FromResult(peer), new(() => directory.FullName,
                (_, _, _) => Task.FromResult(true), _ => { }, (_, result, _) => { if (result?.SavedPath is not null) committed++; }),
                files.Service, Reply, effect => effect(), new byte[32]);
            Require(receiver.TryEnqueue(JsonSerializer.SerializeToElement(new { version = 1, op = "metadata", transferId = id, senderDeviceId = peer.DeviceId,
                fileName = "saved.txt", fileSize = 0, chunkSize = 65536, totalChunks = 0 })), "A permitted file message was refused.");
            Require(receiver.TryEnqueue(JsonSerializer.SerializeToElement(new { version = 1, op = "complete", transferId = id, fileSha256 = digest, receivedBytes = 0 })), "A permitted file message was refused.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await receiver.RunAsync(timeout.Token); throw new InvalidOperationException("The ACK failure was lost."); }
            catch (IOException) { }
            Require(committed == 1 && File.Exists(Path.Combine(directory.FullName, "saved.txt")), "The acknowledged local commit was lost.");
        }
        finally { directory.Delete(true); }
    }

    internal static Task TransferWithLossOverHelpers(IWebRtcProductControlPlane a, IWebRtcProductControlPlane b) =>
        Transfer(true, a, b, dropFirstChunkAck: true);

    internal static Task TransferOverHelpers(IWebRtcProductControlPlane left, IWebRtcProductControlPlane right) =>
        Transfer(true, left, right);

    private static async Task Transfer(bool accept, IWebRtcProductControlPlane? nativeA = null, IWebRtcProductControlPlane? nativeB = null,
        bool heartbeatGap = false, bool rejectPublication = false, bool dropFirstChunkAck = false)
    {
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "sbwc-file-" + Guid.NewGuid().ToString("N"))).FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(heartbeatGap || dropFirstChunkAck ? 60 : 15));
        var token = timeout.Token;
        try
        {
            var rawA = new Wire(); var rawB = new Wire(); rawA.Other = rawB; rawB.Other = rawA;
            var a = new WebRtcProductFramedPlane(nativeA ?? rawA); var b = new WebRtcProductFramedPlane(nativeB ?? rawB);
            var (alice, bob, keyA, keyB, ownerA, ownerB) = await CreateOwnersAsync(a, b, token);
            using var ka = keyA; using var kb = keyB;
            var metadataShape = new TaskCompletionSource<(string[] Fields, int ChunkBytes)>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Drop an already authenticated receiver reply at the test transport boundary.
            // Both endpoints still run their own framing, disk, approval and crypto paths.
            int firstChunkReplies = 0, commits = 0;
            var writtenChunks = new List<(int Index, byte[] Payload, byte[] Frame)>();
            bool DropFirstAck(ReadOnlyMemory<byte> frame)
            {
                var packet = WebRtcControlChannelCodec.DecryptAppPayload(frame.Span, ka, Enum.GetValues<WebRtcAppSecurePacketType>());
                try
                {
                    if (packet.PacketType != WebRtcAppSecurePacketType.FileTransfer) return false;
                    using var doc = JsonDocument.Parse(packet.Payload);
                    return doc.RootElement.GetProperty("op").GetString() == "chunkAck" &&
                        doc.RootElement.GetProperty("chunkIndex").GetInt32() == 0 &&
                        Interlocked.Increment(ref firstChunkReplies) == 1;
                }
                finally { CryptographicOperations.ZeroMemory(packet.Payload); }
            }
            var observed = new ObservedFileSender(ownerA.ControlPlane, frame => {
                var packet = WebRtcControlChannelCodec.DecryptAppPayload(frame.Span, kb, Enum.GetValues<WebRtcAppSecurePacketType>());
                try
                {
                    if (packet.PacketType != WebRtcAppSecurePacketType.FileTransfer) return;
                    using var doc = JsonDocument.Parse(packet.Payload);
                    if (dropFirstChunkAck)
                    {
                        if (doc.RootElement.GetProperty("op").GetString() == "chunk")
                            writtenChunks.Add((doc.RootElement.GetProperty("chunkIndex").GetInt32(),
                                SHA256.HashData(packet.Payload), SHA256.HashData(frame.Span)));
                        if (doc.RootElement.GetProperty("op").GetString() == "complete") commits++;
                    }
                    if (doc.RootElement.GetProperty("op").GetString() == "metadata")
                        metadataShape.TrySetResult((doc.RootElement.EnumerateObject().Select(property => property.Name).ToArray(),
                            doc.RootElement.GetProperty("chunkSize").GetInt32()));
                }
                finally { CryptographicOperations.ZeroMemory(packet.Payload); }
            }, heartbeatGap ? kb : null);
            ownerA = ownerA with { ControlPlane = observed };
            if (dropFirstChunkAck)
                ownerB = ownerB with { ControlPlane = new ObservedFileSender(ownerB.ControlPlane, drop: DropFirstAck) };
            if (heartbeatGap) ownerB = ownerB with { ControlPlane = new ObservedFileSender(ownerB.ControlPlane, heartbeatGapPeer: ka) };
            var dirA = Directory.CreateDirectory(Path.Combine(root, "one")).FullName;
            var dirB = Directory.CreateDirectory(Path.Combine(root, "two")).FullName;
            var approve = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool delay = true;
            bool inspected = false;
            async Task<string> Inspect(string partial, string destination, string name, string sha256, Action<Action> authorize, CancellationToken ct)
            {
                var bytes = await File.ReadAllBytesAsync(partial, ct);
                Require(bytes.Length > 0 && Convert.ToHexStringLower(SHA256.HashData(bytes)) == sha256 &&
                    !File.Exists(Path.Combine(destination, name)), "The inspection boundary did not receive the verified staged bytes.");
                inspected = true;
                throw new InvalidDataException("The incoming file did not pass inspection.");
            }
            WindowsWebRtcReceiveOptions Receive(string path, string expectedSender) =>
                new(() => path, async (metadata, destination, ct) =>
                {
                    Require(metadata.SenderDeviceId == expectedSender && destination == path, "Unbound receiver or wrong destination.");
                    if (delay)
                    {
                        approve.TrySetResult();
                        await release.Task.WaitAsync(ct);
                    }
                    return accept;
                }, _ => { }, (_,_,_) => { }, rejectPublication ? Inspect : null);
            int remembered = 0;
            string? leftCode = null, rightCode = null;
            var userReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var compare = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var leftPolicy = new WebRtcPairingPolicy(false, false, (_, code, _) =>
            {
                leftCode = code; return Task.FromResult(WebRtcComparison.Remember);
            }, (peer, _) => { Require(peer.HasSameAuthority(bob), "Wrong remembered peer."); Interlocked.Increment(ref remembered); });
            var rightPolicy = new WebRtcPairingPolicy(false, false, async (_, code, ct) =>
            {
                rightCode = code; userReady.TrySetResult(); await compare.Task.WaitAsync(ct); return WebRtcComparison.AllowOnce;
            }, (_, _) => throw new Exception("Allow once wrote persistent trust."));
            using var files = new RoomFileSettings();
            await using var left = new WindowsWebRtcFileSession(ownerA, ka, alice, bob, leftPolicy, WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65, WindowsWebRtcPairing.JoinPayload(alice), files.Service, Receive(dirA, bob.DeviceId));
            await using var right = new WindowsWebRtcFileSession(ownerB, kb, bob, alice, rightPolicy, WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65, WindowsWebRtcPairing.JoinPayload(bob), files.Service, Receive(dirB, alice.DeviceId));
            var loopA = left.RunAsync(token); var loopB = right.RunAsync(token);
            try
            {
                byte[] bytes = RandomNumberGenerator.GetBytes(196_731);
                var source = Path.Combine(root, "ordinary.bin");
                await File.WriteAllBytesAsync(source, bytes, token);
                var id = Guid.NewGuid().ToString("D");
                var settings = new FileSendSettings(heartbeatGap ? 64 * 1024 : 128 * 1024, 0);
                var sending = left.SendFileAsync(id, source, null, token, settings);
                await userReady.Task.WaitAsync(token);
                Require(!sending.IsCompleted && !left.PairingApproved.IsCompleted && !right.PairingApproved.IsCompleted &&
                    !approve.Task.IsCompleted && Volatile.Read(ref remembered) == 0, "Pairing or file authorization preceded both comparisons.");
                compare.SetResult();
                await Task.WhenAll(left.PairingApproved, right.PairingApproved).WaitAsync(token);
                Require(leftCode is { Length: 6 } && leftCode == rightCode && Volatile.Read(ref remembered) == 1,
                    "The signed session did not produce mutual identical codes and exactly one opt-in.");
                var first = await Task.WhenAny(approve.Task, sending, loopA, loopB).WaitAsync(token);
                if (first != approve.Task)
                {
                    await first;
                    throw new InvalidOperationException("The file sender or control loop ended before the receiver saw its first file offer.");
                }
                Require(Directory.GetFileSystemEntries(dirB).Length == 0 && !sending.IsCompleted, "A file was accepted before local approval.");
                var offer = await metadataShape.Task.WaitAsync(token);
                var fields = offer.Fields.ToHashSet(StringComparer.Ordinal);
                Require(offer.ChunkBytes == settings.ChunkBytes, "WebRTC did not advertise the selected chunk size.");
                Require(fields.SetEquals(["version","op","transferId","fileName","senderDeviceId","senderDeviceName","fileSize","chunkSize","totalChunks"]),
                    "The outgoing file offer contains fields rejected by Apple's inbound metadata contract.");
                delay = false; release.SetResult();
                if (!accept || rejectPublication)
                {
                    try { await sending; throw new Exception("A declined transfer succeeded."); }
                    catch (ClassicFileTransferRejectedException) { }
                    Require(Directory.GetFileSystemEntries(dirB).Length == 0 && !loopB.IsCompleted, "Decline created a file or terminated the owner.");
                    Require(inspected == rejectPublication, "An offer declined before receipt reached the scanner, or the final scan policy was skipped.");
                    return;
                }
                var receipt = await sending;
                if (dropFirstChunkAck)
                {
                    Require(firstChunkReplies == 2 && commits == 1 && writtenChunks.Select(c => c.Index).SequenceEqual([0, 0, 1]),
                        "Only the timed-out chunk can be repeated, with one final request.");
                    Require(writtenChunks[0].Payload.SequenceEqual(writtenChunks[1].Payload) &&
                        !writtenChunks[0].Frame.SequenceEqual(writtenChunks[1].Frame),
                        "Retry changed the chunk bytes or reused an encrypted frame.");
                }
                var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                Require(receipt.TransferId == id && receipt.Bytes == bytes.Length && receipt.FileHash == hash &&
                    (await File.ReadAllBytesAsync(Path.Combine(dirB, "ordinary.bin"), token)).SequenceEqual(bytes), "First direction failed disk readback or receipt verification.");
                var reverseId = Guid.NewGuid().ToString("D");
                var reverse = await right.SendFileAsync(reverseId, Path.Combine(dirB, "ordinary.bin"), null, token);
                Require(reverse.FileHash == hash && reverse.Bytes == bytes.Length &&
                    (await File.ReadAllBytesAsync(Path.Combine(dirA, "ordinary.bin"), token)).SequenceEqual(bytes), "Reverse direction failed disk readback or receipt verification.");
                var forwardHistory = FileTransferHistoryItem.FromCompletion(id, receipt.FileName, receipt, null, "verified");
                var reverseHistory = FileTransferHistoryItem.FromCompletion(reverseId, reverse.FileName, reverse, null, "verified");
                Require(forwardHistory.TransferId == id && reverseHistory.TransferId == reverseId && id != reverseId &&
                    forwardHistory.VerifiedBytes == bytes.Length && reverseHistory.VerifiedBytes == bytes.Length &&
                    forwardHistory.FileHash == hash && reverseHistory.FileHash == hash,
                    "Same-named WebRTC files lost their individual authenticated receipts in history.");
                Require(nativeA is not null || (rawA.Messages > 30 && rawB.Messages > 30), "The multi-chunk transfer never crossed the helper fragment boundary.");
            }
            finally
            {
                timeout.Cancel();
                try { await Task.WhenAll(loopA, loopB); } catch (OperationCanceledException) { }
            }
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task<(RemoteControlPairingMaterial, RemoteControlPairingMaterial, WebRtcAppSecureSessionKeys,
        WebRtcAppSecureSessionKeys, LiveWebRtcProductControlContext, LiveWebRtcProductControlContext)> CreateOwnersAsync(
        IWebRtcProductControlPlane a, IWebRtcProductControlPlane b, CancellationToken token)
    {
        const string one = "id:11111111-1111-1111-1111-111111111111", two = "id:22222222-2222-2222-2222-222222222222";
        if (!OperatingSystem.IsWindows())
        {
            var forward = RandomNumberGenerator.GetBytes(32); var backwards = RandomNumberGenerator.GetBytes(32);
            var transcript = RandomNumberGenerator.GetBytes(32);
            var first = Peer(one, "One", 11); var second = Peer(two, "Two", 22);
            return (first, second, new(WebRtcAppSecureRole.Initiator, "test-secure-room", transcript, forward, backwards),
                new(WebRtcAppSecureRole.Responder, "test-secure-room", transcript, backwards, forward),
                Context(a, second, "offer"), Context(b, first, "answer"));
        }

        if (!MLDsa.IsSupported || !MLKem.IsSupported) throw new PlatformNotSupportedException("Native Windows ML-DSA and ML-KEM are required.");
        using var signingA = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
        using var signingB = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
        using var kemA = MLKem.GenerateKey(MLKemAlgorithm.MLKem768);
        using var kemB = MLKem.GenerateKey(MLKemAlgorithm.MLKem768);
        var alice = RemoteControlPairingMaterial.Create(one, "One", signingA.ExportMLDsaPublicKey(), kemA.ExportEncapsulationKey());
        var bob = RemoteControlPairingMaterial.Create(two, "Two", signingB.ExportMLDsaPublicKey(), kemB.ExportEncapsulationKey());
        var skA = signingA.ExportMLDsaPrivateKey(); var skB = signingB.ExportMLDsaPrivateKey(); var dkB = kemB.ExportDecapsulationKey();
        try
        {
            using var cryptoA = new WebRtcProductPqcHandshakeCryptoProvider(new WebRtcProductPqcHandshakeCryptoProviderOptions(
                skA, bob.MlKem768PublicKey, initiatorSuiteWireId: WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65ForwardSecure));
            using var cryptoB = new WebRtcProductPqcHandshakeCryptoProvider(new WebRtcProductPqcHandshakeCryptoProviderOptions(
                skB, ReadOnlyMemory<byte>.Empty, dkB));
            var storeA = new WebRtcProductSecureSessionStore(); var storeB = new WebRtcProductSecureSessionStore();
            try
            {
                var wait = new WebRtcProductHandshakeDriver(cryptoB, storeB).StartResponderAsync(Context(b, alice, "answer") with
                    { SecureSessionState = WebRtcProductControlSecureSessionState.TransportOnly, SessionIncarnation = null }, token);
                var start = new WebRtcProductHandshakeDriver(cryptoA, storeA).StartInitiatorAsync(Context(a, bob, "offer") with
                    { SecureSessionState = WebRtcProductControlSecureSessionState.TransportOnly, SessionIncarnation = null }, token);
                var owners = await Task.WhenAll(start, wait);
                return (alice, bob, storeA.RequireEstablishedKeys(owners[0]), storeB.RequireEstablishedKeys(owners[1]), owners[0], owners[1]);
            }
            finally { storeA.ClearAllForGlobalShutdown(); storeB.ClearAllForGlobalShutdown(); }
        }
        finally { CryptographicOperations.ZeroMemory(skA); CryptographicOperations.ZeroMemory(skB); CryptographicOperations.ZeroMemory(dkB); }
    }

    private static async Task NativeRememberAndReconnect()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "webrtc-first-pair-" + Guid.NewGuid().ToString("N"))).FullName;
        string? lastTranscript = null;
        try
        {
            using (var left = await RemoteControlIdentityStore.LoadOrCreateAsync(Path.Combine(root, "one"), "One"))
            using (var right = await RemoteControlIdentityStore.LoadOrCreateAsync(Path.Combine(root, "two"), "Two"))
            {
                await Session(left, right, reject: true, remembered: false);
                await Session(left, right, reject: false, remembered: false);
            }
            using var reopenedA = await RemoteControlIdentityStore.LoadOrCreateAsync(Path.Combine(root, "one"), "One");
            using var reopenedB = await RemoteControlIdentityStore.LoadOrCreateAsync(Path.Combine(root, "two"), "Two");
            await Session(reopenedB, reopenedA, reject: false, remembered: true);
        }
        finally { Directory.Delete(root, true); }

        async Task Session(RemoteControlIdentityStore left, RemoteControlIdentityStore right, bool reject, bool remembered)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var token = deadline.Token;
            var a = left.PublicMaterial; var b = right.PublicMaterial;
            WebRtcPairingPolicy Policy(RemoteControlIdentityStore store, RemoteControlPairingMaterial other, bool decline)
            {
                var known = store.FindWebRtcIdentity(other.DeviceId, other.ProtocolPublicKeyFingerprint);
                Require((known.Compared is not null) == remembered && known.PreviouslyTrusted is null, "The scoped authority did not survive correctly.");
                return new(remembered, false, (_, code, _) =>
                {
                    Require(!remembered && code.Length == 6, "Unexpected comparison on a remembered connection.");
                    return Task.FromResult(decline ? WebRtcComparison.Reject : WebRtcComparison.Remember);
                }, store.RememberComparedWebRtcPeer);
            }
            var rawA = new Wire(); var rawB = new Wire(); rawA.Other = rawB; rawB.Other = rawA;
            var laneA = new WebRtcProductFramedPlane(rawA); var laneB = new WebRtcProductFramedPlane(rawB);
            var localJoin = WindowsWebRtcPairing.JoinPayload(a);
            var remoteJoin = WindowsWebRtcPairing.JoinPayload(b);
            var joining = new WebRtcRoomIdentity(b.DeviceId, b.DeviceName, remoteJoin);
            var issuer = new WebRtcRoomIdentity(a.DeviceId, a.DeviceName, localJoin);
            using var ca = left.CreateWebRtcInitiator(b, joining); using var cb = right.CreateCryptoProvider();
            var sa = new WebRtcProductSecureSessionStore(); var sb = new WebRtcProductSecureSessionStore();
            try
            {
                var responding = new WebRtcProductHandshakeDriver(cb, sb).StartResponderAsync(Context(laneB, a, "answer") with
                    { SecureSessionState = WebRtcProductControlSecureSessionState.TransportOnly, SessionIncarnation = null }, token);
                var initiating = new WebRtcProductHandshakeDriver(ca, sa).StartInitiatorAsync(Context(laneA, b, "offer") with
                    { SecureSessionState = WebRtcProductControlSecureSessionState.TransportOnly, SessionIncarnation = null }, token);
                var owners = await Task.WhenAll(initiating, responding);
                using var ka = sa.RequireEstablishedKeys(owners[0], out var suiteA); using var kb = sb.RequireEstablishedKeys(owners[1], out var suiteB);
                string transcript = Convert.ToHexString(ka.TranscriptHash.Span);
                Require(lastTranscript != transcript && ka.TranscriptHash.Span.SequenceEqual(kb.TranscriptHash.Span),
                    "Each pairing must bind the new, mutually signed handshake.");
                lastTranscript = transcript;
                using var files = new RoomFileSettings();
                await using var first = new WindowsWebRtcFileSession(owners[0], ka, a, b, Policy(left, b, false), suiteA, localJoin, files.Service, room: joining);
                await using var second = new WindowsWebRtcFileSession(owners[1], kb, b, a, Policy(right, a, reject), suiteB, remoteJoin, files.Service, room: issuer);
                var loops = Task.WhenAll(first.RunAsync(token), second.RunAsync(token));
                try
                {
                    if (reject)
                    {
                        try { await Task.WhenAll(first.PairingApproved, second.PairingApproved).WaitAsync(token); }
                        catch (Exception e) when (e is WebRtcPairingDeclinedException or OperationCanceledException) { }
                        Require(!token.IsCancellationRequested && !first.PairingApproved.IsCompletedSuccessfully &&
                            !second.PairingApproved.IsCompletedSuccessfully, "A rejected pair became usable or stalled.");
                    }
                    else await Task.WhenAll(first.PairingApproved, second.PairingApproved).WaitAsync(token);
                    Require((left.FindWebRtcIdentity(b.DeviceId, b.ProtocolPublicKeyFingerprint).Compared is not null) == !reject &&
                        (right.FindWebRtcIdentity(a.DeviceId, a.ProtocolPublicKeyFingerprint).Compared is not null) == !reject &&
                        left.TrustedPeers.Count == 0 && right.TrustedPeers.Count == 0,
                        "Mutual decisions did not match both actual scoped stores.");
                }
                finally
                {
                    deadline.Cancel();
                    try { await loops; } catch (OperationCanceledException) { } catch (WebRtcPairingDeclinedException) when (reject) { }
                }
            }
            finally { sa.ClearAllForGlobalShutdown(); sb.ClearAllForGlobalShutdown(); }
        }
    }

    private static async Task CloudDirectory()
    {
        var peer = Peer("id:cloud-mac", "Office Mac", 8);
        var transcript = new byte[32];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        foreach (var (platform, advertised, choice, expected) in new[]
        {
            ("macOS", true, WebRtcComparison.Remember, true),
            ("macOS", true, WebRtcComparison.AllowOnce, false),
            ("macOS", false, WebRtcComparison.Remember, false),
            ("iOS", true, WebRtcComparison.Remember, false)
        })
        {
            var pairing = new WindowsWebRtcPairing(peer, transcript,
                new(false, false, (_, _, _) => Task.FromResult(choice), (_, ct) => ct.ThrowIfCancellationRequested()));
            string[] caps = advertised ? [WindowsWebRtcPairing.Capability, MacCloudDirectory.Capability] : [WindowsWebRtcPairing.Capability];
            var identity = new LanProductIdentity(peer.DeviceId, [new(0x0101, peer.MlKem768PublicKey.ToArray())], 0,
                [new("ML-DSA-65", peer.ProtocolPublicKey.ToArray())], Platform: platform, Capabilities: caps);
            pairing.ReceiveIdentity(identity);
            Require(!pairing.CanReadMacDirectory, "Advertising a directory before comparison granted access.");
            pairing.ReceiveVote(JsonSerializer.SerializeToElement(new { pairingSASDecision = new {
                version = 1, transcriptHashHex = Convert.ToHexStringLower(transcript), accepted = true
            }}), 180);
            await pairing.RunAsync((_, _) => Task.CompletedTask, deadline.Token);
            Require(pairing.CanReadMacDirectory == expected, "Directory scope did not follow platform, capability, and durable consent.");
        }

        var directory = new MacCloudDirectory();
        var issued = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Send(byte[] bytes, CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(bytes);
            Require(doc.RootElement.GetProperty("kind").GetString() == "skybridge.icloud-directory.request.v1", "Wrong directory request kind.");
            issued.SetResult(doc.RootElement.GetProperty("requestId").GetGuid());
            return Task.CompletedTask;
        }
        static JsonElement Reply(Guid requestId, string status, object[] devices) => JsonSerializer.SerializeToElement(
            new { kind = MacCloudDirectory.ResponseKind, requestId, status, devices });
        object row = new { name = "Tablet", model = "iPad", online = true, lastSeenMs = 1700000000000L };
        var read = directory.RequestAsync(Send, () => {}, deadline.Token);
        var id = await issued.Task.WaitAsync(deadline.Token);
        directory.Receive(Reply(Guid.NewGuid(), "shared", [row]), 200);
        Require(!read.IsCompleted, "An unrelated directory response completed the request.");
        directory.Receive(Reply(id, "shared", [row]), 200);
        Require((await read).Devices.Single().Name == "Tablet", "Approved device missing from the read-only projection.");
        foreach (var (status, rows) in new (string, object[])[]
        {
            ("declined", [row]), ("shared", [new { name = "Tablet", model = "iPad", online = true, lastSeenMs = 1, endpoint = "unexpected" }])
        })
        {
            issued = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var invalid = directory.RequestAsync(Send, () => {}, deadline.Token);
            directory.Receive(Reply(await issued.Task.WaitAsync(deadline.Token), status, rows), 200);
            try { await invalid; throw new Exception("Invalid directory response was presented."); }
            catch (Exception error) when (error is JsonException or InvalidDataException) {}
        }
        issued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var owner = new CancellationTokenSource();
        var stopped = directory.RequestAsync(Send, () => owner.Token.ThrowIfCancellationRequested(), owner.Token);
        await issued.Task.WaitAsync(deadline.Token);
        owner.Cancel();
        try { await stopped; throw new Exception("Directory request survived its session."); }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) {}
    }

    private static async Task PairingBoundaries()
    {
        byte[] transcript = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var hash = Convert.ToHexStringLower(transcript);
        var peer = Peer("id:valid-peer", "Peer", 6);
        var identity = new LanProductIdentity(peer.DeviceId, [new(0x0101, peer.MlKem768PublicKey.ToArray())], 0,
            [new("ML-DSA-65", peer.ProtocolPublicKey.ToArray())], Capabilities: [WindowsWebRtcPairing.Capability]);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;
        var opt = new WebRtcPairingPolicy(false, false, (_, _, _) => Task.FromResult(WebRtcComparison.Remember), (_, _) => writes++);
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task Send(byte[] _, CancellationToken ct) { ct.ThrowIfCancellationRequested(); sent.TrySetResult(); return Task.CompletedTask; }
        static JsonElement Vote(string hash, bool yes) => JsonSerializer.SerializeToElement(new {
            pairingSASDecision = new { version = 1, transcriptHashHex = hash, accepted = yes } });
        static void Reject(Action attempt) { try { attempt(); } catch (Exception e) when (e is InvalidDataException or WebRtcPairingDeclinedException) { return; } throw new Exception("Invalid vote/identity accepted."); }
        static async Task Declined(Task attempt) { try { await attempt; } catch (Exception e) when (e is InvalidDataException or WebRtcPairingDeclinedException) { return; } throw new Exception("Pairing succeeded."); }
        Require(WindowsWebRtcPairing.VerificationCode(transcript) == "879057", "Cross-platform transcript SAS differs.");
        var comparison = new WindowsWebRtcPairing(peer, transcript, opt);
        comparison.ReceiveIdentity(identity);
        var running = comparison.RunAsync(Send, bound.Token);
        await sent.Task.WaitAsync(bound.Token);
        Reject(() => comparison.ReceiveVote(Vote(new string('f', 64), true), 180));
        Reject(() => comparison.ReceiveVote(Vote(hash, false), 180));
        await Declined(running);
        Require(writes == 0, "A remote mismatch after local acceptance wrote trust.");
        var mismatch = new WindowsWebRtcPairing(peer, transcript, opt with { Compare = (_,_,_) => Task.FromResult(WebRtcComparison.Reject) });
        mismatch.ReceiveIdentity(identity); mismatch.ReceiveVote(Vote(hash, true), 180);
        await Declined(mismatch.RunAsync(Send, bound.Token));
        Require(writes == 0, "Local mismatch with a remote accept wrote trust.");
        var reconnect = new WindowsWebRtcPairing(peer, transcript, opt with {
            Remembered = true, Compare = (_, _, _) => throw new Exception("Remembered signed peer unexpectedly prompted.") });
        reconnect.ReceiveIdentity(identity);
        var resumed = reconnect.RunAsync(Send, bound.Token);
        Require(!reconnect.Approved.IsCompleted, "Remembered peer skipped fresh remote approval.");
        reconnect.ReceiveVote(Vote(hash, true), 180);
        await resumed;
        Require(writes == 0 && (await reconnect.Approved).HasSameProtocolIdentity(peer), "Fresh reconnect lost its signed owner.");
        var changed = new WindowsWebRtcPairing(peer, transcript, opt);
        Reject(() => changed.ReceiveIdentity(identity with { ProtocolIdentityPublicKeys = [new("ML-DSA-65", new byte[1952])] }));
        var downgraded = new WindowsWebRtcPairing(peer, transcript, opt with { Remembered = true, LegacyTrusted = true });
        downgraded.ReceiveIdentity(identity with { Capabilities = [] });
        await Declined(downgraded.RunAsync(Send, bound.Token));
    }

    private static async Task FirstOfferDuringPairingCommit()
    {
        await Exercise(failCommit: false);
        await Exercise(failCommit: true);

        static async Task Exercise(bool failCommit)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = timeout.Token;
            var rawA = new Wire(); var rawB = new Wire(); rawA.Other = rawB; rawB.Other = rawA;
            var a = new WebRtcProductFramedPlane(rawA); var b = new WebRtcProductFramedPlane(rawB);
            var (alice, bob, sendKey, receiveKey, _, ownerB) = await CreateOwnersAsync(a, b, token);
            using var ka = sendKey; using var kb = receiveKey;
            var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "sbwc-first-offer-" + Guid.NewGuid().ToString("N"))).FullName;
            using var releaseCommit = new ManualResetEventSlim();
            var startedCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var processedPing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var offers = Enumerable.Range(0, 3).ToDictionary(_ => Guid.NewGuid().ToString("D"),
                _ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
            var ids = offers.Keys.ToArray();
            var policy = new WebRtcPairingPolicy(false, false, (_, _, _) => Task.FromResult(WebRtcComparison.Remember),
                (_, ct) => {
                    startedCommit.SetResult();
                    releaseCommit.Wait(ct);
                    if (failCommit) throw new IOException("Test trust store could not commit.");
                });
            int prompts = 0;
            Exception? receiveError = null;
            WindowsWebRtcReceiveOptions receive = new(() => root, (_, _, _) => {
                Interlocked.Increment(ref prompts); return Task.FromResult(true);
            }, _ => { }, (_, _, error) => receiveError = error);
            using var files = new RoomFileSettings();
            await using var receiver = new WindowsWebRtcFileSession(ownerB, kb, bob, alice, policy,
                WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65, WindowsWebRtcPairing.JoinPayload(bob), files.Service, receive);
            a.MessageReceived += frame => {
                var packet = WebRtcControlChannelCodec.DecryptAppPayload(frame, ka, Enum.GetValues<WebRtcAppSecurePacketType>());
                try
                {
                    using var json = JsonDocument.Parse(packet.Payload);
                    var body = json.RootElement;
                    if (body.TryGetProperty("pong", out _)) processedPing.TrySetResult();
                    if (body.TryGetProperty("transferId", out var id))
                        offers[id.GetString()!].TrySetResult(body.GetProperty("op").GetString()!);
                }
                finally { CryptographicOperations.ZeroMemory(packet.Payload); }
            };
            ulong counter = 0;
            Task Send(WebRtcAppSecurePacketType type, byte[] payload) =>
                a.SendAsync(WebRtcControlChannelCodec.EncryptAppPayload(payload, ka, type, ++counter), token);
            Task Offer(string id) => Send(WebRtcAppSecurePacketType.FileTransfer, JsonSerializer.SerializeToUtf8Bytes(new {
                version = 1, op = "metadata", transferId = id, senderDeviceId = alice.DeviceId, fileName = "first.bin",
                fileSize = 0, chunkSize = 65536, totalChunks = 0, fileSha256 = SHA256.HashData(Array.Empty<byte>()) }));
            var loop = receiver.RunAsync(token);
            try
            {
                var identity = new LanProductIdentity(alice.DeviceId, [new(0x0101, alice.MlKem768PublicKey.ToArray())], 0,
                    [new("ML-DSA-65", alice.ProtocolPublicKey.ToArray())], Capabilities: [WindowsWebRtcPairing.Capability]);
                await Send(WebRtcAppSecurePacketType.AppControl, LanProductControlMessages.Encode(LanControlMessageKind.Identity, identity));
                await Offer(ids[0]);
                Require(await offers[ids[0]].Task.WaitAsync(token) == "error" && prompts == 0, "An offer preceded the peer's comparison.");
                await Send(WebRtcAppSecurePacketType.AppControl, JsonSerializer.SerializeToUtf8Bytes(new {
                    pairingSASDecision = new { version = 1, transcriptHashHex = Convert.ToHexStringLower(ka.TranscriptHash.Span), accepted = true } }));
                await startedCommit.Task.WaitAsync(token);
                await Offer(ids[1]);
                await Offer(ids[2]);
                await Send(WebRtcAppSecurePacketType.AppControl, JsonSerializer.SerializeToUtf8Bytes(new { ping = 1 }));
                await processedPing.Task.WaitAsync(token);
                Require(!offers[ids[1]].Task.IsCompleted, "Windows rejected the first mutually compared file while the trust commit was in flight.");
                Require(await offers[ids[2]].Task.WaitAsync(token) == "error", "An extra offer entered a pending pairing commit.");
                Require(!receiver.PairingApproved.IsCompleted && prompts == 0 && Directory.GetFileSystemEntries(root).Length == 0,
                    "Receiving started before durable pairing approval.");
                releaseCommit.Set();
                if (failCommit)
                {
                    try { await receiver.PairingApproved.WaitAsync(token); throw new Exception("Failed trust was published."); }
                    catch (IOException ex) when (ex.Message == "Test trust store could not commit.") { }
                    Require(!offers[ids[1]].Task.IsCompleted && prompts == 0 && Directory.GetFileSystemEntries(root).Length == 0,
                        "A failed commit admitted its waiting file.");
                }
                else
                {
                    await receiver.PairingApproved.WaitAsync(token);
                    string response = await offers[ids[1]].Task.WaitAsync(token);
                    if (response != "metadataAck" || prompts != 1)
                        throw new InvalidOperationException($"First file got {response} after {prompts} approvals.", receiveError);
                }
            }
            finally
            {
                releaseCommit.Set(); timeout.Cancel();
                try { await loop; }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (IOException ex) when (failCommit && ex.Message == "Test trust store could not commit.") { }
                Directory.Delete(root, true);
            }
        }
    }

    private static async Task HumanComparisonBeforeHeartbeats()
    {
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = end.Token;
        var rawA = new Wire(); var rawB = new Wire(); rawA.Other = rawB; rawB.Other = rawA;
        var a = new WebRtcProductFramedPlane(rawA); var b = new WebRtcProductFramedPlane(rawB);
        var (peer, local, sendKeys, receiveKeys, _, owner) = await CreateOwnersAsync(a, b, token);
        using var remote = sendKeys; using var localKeys = receiveKeys;
        var displayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var choice = new TaskCompletionSource<WebRtcComparison>(TaskCreationOptions.RunContinuationsAsynchronously);
        var policy = new WebRtcPairingPolicy(false, false, (_, _, ct) => { displayed.SetResult(); return choice.Task.WaitAsync(ct); },
            (_, _) => throw new Exception("Session-only consent was stored."));
        using var files = new RoomFileSettings();
        await using var session = new WindowsWebRtcFileSession(owner, localKeys, local, peer, policy,
            WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65, WindowsWebRtcPairing.JoinPayload(local), files.Service);
        var run = session.RunAsync(token);
        try
        {
            var identity = new LanProductIdentity(peer.DeviceId, [new(0x0101, peer.MlKem768PublicKey.ToArray())], 0,
                [new("ML-DSA-65", peer.ProtocolPublicKey.ToArray())], Capabilities: [WindowsWebRtcPairing.Capability]);
            await a.SendAsync(WebRtcControlChannelCodec.EncryptAppPayload(LanProductControlMessages.Encode(LanControlMessageKind.Identity, identity),
                remote, WebRtcAppSecurePacketType.AppControl, 1), token);
            await displayed.Task.WaitAsync(token);
            var human = Task.Delay(TimeSpan.FromSeconds(15), token);
            if (await Task.WhenAny(human, run) == run)
            {
                await run;
                throw new InvalidOperationException("An open channel closed during the human comparison.");
            }
            Require(!session.PairingApproved.IsCompleted && !run.IsCompleted, "A missing pre-approval heartbeat ended the comparison.");
            choice.SetResult(WebRtcComparison.AllowOnce);
            var vote = JsonSerializer.SerializeToUtf8Bytes(new { pairingSASDecision = new {
                version = 1, transcriptHashHex = Convert.ToHexStringLower(remote.TranscriptHash.Span), accepted = true } });
            await a.SendAsync(WebRtcControlChannelCodec.EncryptAppPayload(vote, remote, WebRtcAppSecurePacketType.AppControl, 2), token);
            await session.PairingApproved.WaitAsync(token);
            var started = System.Diagnostics.Stopwatch.StartNew();
            var expiry = run.WaitAsync(TimeSpan.FromSeconds(17), token);
            await Task.Delay(TimeSpan.FromSeconds(7), token);
            var unrelatedAck = JsonSerializer.SerializeToUtf8Bytes(new {
                version = 1, op = "chunkAck", transferId = Guid.NewGuid().ToString("D"), chunkIndex = 0, receivedBytes = 1 });
            await a.SendAsync(WebRtcControlChannelCodec.EncryptAppPayload(unrelatedAck, remote, WebRtcAppSecurePacketType.FileTransfer, 3), token);
            try { await expiry; throw new Exception("An unmatched authenticated receipt kept a silent peer connected."); }
            catch (IOException e) when (e.Message == "The remote authenticated heartbeat timed out.")
            {
                Require(started.Elapsed >= TimeSpan.FromSeconds(11.5), "The watchdog counted human comparison time against the admitted peer.");
            }
        }
        finally
        {
            end.Cancel();
            try { await run; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (IOException e) when (e.Message == "The remote authenticated heartbeat timed out.") { }
        }
    }

    private static async Task SignedMobileCompletion()
    {
        // The independent Apple v1 encoder, using the same public fixture as Android:
        // abc | def | gh, duplicate the odd last leaf, session receive key 00..1f.
        const string id = "421b6a2e-f9eb-487c-889d-340e4f75fb16";
        const string digest = "nFbMUbN0w7oYkhDVttS/V3kNNRyWxHwCGQ7PHkMGNas=";
        const string merkle = "KhMO39ub1ZXK0VNIfVyMsoOe+UznfAoWN2lFYdkT4Us=";
        const string signature = "zaQF5WF0e5IBk2aDnaiKSC8FfHThP9qLLGIwSnzCdKc=";
        var peer = Peer("id:mobile-tree", "Mobile test peer", 4);
        var data = "abcdefgh"u8.ToArray();
        foreach (var mutation in new[] { "valid", "different id", "wrong key", "wrong root", "wrong signature", "missing signature", "unknown algorithm" })
        {
            using var end = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var token = end.Token;
            var target = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "sbwc-proof-" + Guid.NewGuid().ToString("N"))).FullName;
            var replies = Channel.CreateUnbounded<JsonElement>();
            byte[] receiveKey = Enumerable.Range(0,32).Select(i => (byte)i).ToArray();
            if (mutation == "wrong key") receiveKey[0] ^= 1;
            string actualId = mutation == "different id" ? Guid.NewGuid().ToString("D") : id;
            int approved = 0;
            WindowsWebRtcReceiveOptions options = new(() => target, (_,_,_) => { approved++; return Task.FromResult(true); }, _ => {}, (_,_,_) => {});
            using var files = new RoomFileSettings();
            var inbox = new WindowsWebRtcIncomingFiles(Task.FromResult(peer), options, files.Service,
                (message, ct) => replies.Writer.WriteAsync(JsonSerializer.SerializeToElement(message), ct).AsTask(), commit => commit(), receiveKey);
            var running = inbox.RunAsync(token);
            async Task<JsonElement> Send(object message)
            {
                Require(inbox.TryEnqueue(JsonSerializer.SerializeToElement(message)), "A permitted file message was refused.");
                return await replies.Reader.ReadAsync(token);
            }
            try
            {
                var offer = await Send(new { version = 1, op = "metadata", transferId = actualId, senderDeviceId = peer.DeviceId,
                    fileName = "mobile.bin", fileSize = 8, chunkSize = 3, totalChunks = 3 });
                Require(offer.GetProperty("op").GetString() == "metadataAck" && approved == 1, "The signed file needs local approval.");
                for (var at = 0; at < 3; at++)
                {
                    var part = data.Skip(at * 3).Take(3).ToArray();
                    var ack = await Send(new { version = 1, op = "chunk", transferId = actualId, chunkIndex = at, chunkData = part,
                        chunkSha256 = SHA256.HashData(part), rawSize = part.Length });
                    Require(ack.GetProperty("op").GetString() == "chunkAck", "A valid test chunk was lost.");
                }
                var complete = new Dictionary<string,object> { ["version"]=1, ["op"]="complete", ["transferId"]=actualId,
                    ["receivedBytes"]=8, ["fileSha256"]=digest, ["merkleRoot"]=mutation == "wrong root" ? digest : merkle,
                    ["merkleRootSignature"]=mutation switch {
                        "wrong signature" => merkle,
                        "wrong root" => "saAcIw5EIOqmzPGuoRReJRLXwXouvU/Imeti76zI8Do=",
                        _ => signature },
                    ["merkleRootSignatureAlg"]=mutation == "unknown algorithm" ? "unknown" : "hmac-sha256-session-v1" };
                if (mutation == "missing signature") complete.Remove("merkleRootSignature");
                var done = await Send(complete);
                if (mutation == "valid")
                {
                    Require(done.GetProperty("op").GetString() == "completeAck" && done.GetProperty("fileSha256").GetString() == digest
                        && done.GetProperty("receivedBytes").GetInt64() == data.Length
                        && (await File.ReadAllBytesAsync(Path.Combine(target, "mobile.bin"), token)).SequenceEqual(data),
                        "The original signed mobile completion failed disk readback or did not receive its verified receipt.");
                    Require((await Send(complete)).GetProperty("op").GetString() == "completeAck", "The authentic duplicate lost its receipt.");
                    complete.Remove("merkleRootSignature");
                    Require((await Send(complete)).GetProperty("op").GetString() == "error", "A changed duplicate received a verified receipt.");
                }
                else Require(done.GetProperty("op").GetString() == "error" && Directory.GetFileSystemEntries(target).Length == 0,
                    "The receiver committed a file with " + mutation);
            }
            finally
            {
                end.Cancel();
                try { await running; } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                Directory.Delete(target, true);
            }
        }
    }

    private static async Task MobileFragmentAdmission()
    {
        const int ipc = Skybridge.WebRtcHelper.ProductControlTransport.MaxControlFrameChunkBytes;
        var data = RandomNumberGenerator.GetBytes(2 * ipc);
        using var inbox = new Skybridge.WebRtcHelper.ProductControlTransport.PeerInbox();
        inbox.ReceivePeerBytes(data);
        Require(inbox.Reader.TryRead(out var first) && first.AsSpan().SequenceEqual(data.AsSpan(0, ipc)), "First IPC fragment changed.");
        Require(inbox.Reader.TryRead(out var second) && second.AsSpan().SequenceEqual(data.AsSpan(ipc)), "Second IPC fragment changed.");
        using var wire = new MemoryStream();
        try
        {
            await Skybridge.WebRtcHelper.ProductControlTransport.WriteMessageAsync(wire, data, default);
            throw new Exception("An oversized message crossed the local IPC boundary.");
        }
        catch (InvalidDataException) { Require(wire.Length == 0, "Invalid IPC length emitted partial data."); }
        inbox.ReceivePeerBytes(new byte[data.Length + 1]);
        Require(inbox.Aborted.IsCancellationRequested && !inbox.Reader.TryRead(out _), "Oversized network chunk entered the inbox.");

        using var full = new Skybridge.WebRtcHelper.ProductControlTransport.PeerInbox();
        for (int i = 0; i < 63; i++) full.ReceivePeerBytes(new byte[ipc]);
        full.ReceivePeerBytes(data);
        Require(full.Aborted.IsCancellationRequested && full.Reader.Count == 63, "An incomplete segmented message consumed the remaining slot.");
    }

    private static Task PublishSignalWithActiveReader()
    {
        string folder = Directory.CreateTempSubdirectory("skybridge-ice-").FullName;
        try
        {
            var path = Path.Combine(folder, "offer.json");
            WebRtcArtifactFileWriter.WriteUtf8TextAtomically(path, "previous");
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            WebRtcArtifactFileWriter.WriteUtf8TextAtomically(path, "complete-next");
            Require(reader.ReadToEnd() == "previous" && File.ReadAllText(path) == "complete-next", "Overlapping readers saw partial or stale signal publication.");
            Require(Directory.GetFiles(folder).Length == 1, "Signal publication leaked a temporary file.");
        }
        finally { Directory.Delete(folder, recursive: true); }
        return Task.CompletedTask;
    }

    private static Task StrictQOnlyPairing()
    {
        const ushort qSuite = WebRtcProductHandshakeCodec.SuiteQPeriaptPolicyBound;
        var known = Peer("id:strict-ipad", "iPad", 7);
        var q = new LanKemPublicKey(qSuite, Enumerable.Repeat((byte)41, QPeriaptKeyEncoding.PublicLength).ToArray());
        RemoteControlPairingMaterial Import(params LanKemPublicKey[] keys) =>
            WindowsWebRtcPairing.Material(known.DeviceId, known.DeviceName, known.ProtocolPublicKey.ToArray(), keys, "iOS", "26.1");
        var admitted = Import(q);
        Require(admitted.HasQPeriaptKey && admitted.MlKem768PublicKey.IsEmpty, "A strict JOIN must retain only the actual Q key.");
        var qJoin = WindowsWebRtcPairing.JoinPayload(admitted, receiveJoinChallenge: true);
        Require(qJoin.KemPublicKeys is [var only] && only.SuiteWireId == qSuite && only.PublicKey.SequenceEqual(q.PublicKey),
            "A local Q-only JOIN must advertise the Q key without an empty ML-KEM entry.");
        var identity = new LanProductIdentity(known.DeviceId, [q], 0, [new("ML-DSA-65", known.ProtocolPublicKey.ToArray())],
            Platform: "iOS", OsVersion: "26.1", Capabilities: [WindowsWebRtcPairing.Capability]);
        var policy = new WebRtcPairingPolicy(false, false, (_, _, _) => Task.FromResult(WebRtcComparison.AllowOnce),
            (_, _) => throw new Exception("A single-session decision must never create a durable trust record."));
        WindowsWebRtcPairing Session(ushort suite = qSuite) => new(admitted, new byte[32], policy, suite);
        static void MustReject(Action action)
        {
            try { action(); } catch (InvalidDataException) { return; }
            throw new Exception("Invalid or replaced authenticated pairing material was admitted.");
        }
        var session = Session();
        session.ReceiveIdentity(identity);
        Require(!session.Approved.IsCompleted, "A validated Q key cannot replace the bilateral operator comparison.");
        var ml = new LanKemPublicKey(0x0101, new byte[1184]);
        var onlyQ = WindowsWebRtcPairing.PairingKeysFromJoin(admitted, qJoin);
        Require(onlyQ.Length == 1 && onlyQ[0].SuiteWireId == qSuite && onlyQ[0].PublicKey.SequenceEqual(q.PublicKey),
            "The encrypted Q-only identity must echo the local JOIN.");
        var dual = Import(ml, q);
        var encoded = JsonSerializer.SerializeToUtf8Bytes(WindowsWebRtcPairing.JoinPayload(dual));
        var decoded = JsonSerializer.Deserialize<CurrentPathWebRtcSignalingPayload>(encoded) ?? throw new InvalidDataException();
        var sent = decoded.KemPublicKeys ?? throw new InvalidDataException();
        var echo = WindowsWebRtcPairing.PairingKeysFromJoin(dual, decoded);
        Require(sent.Count == 2 && sent[0].SuiteWireId == qSuite && sent[1].SuiteWireId == ml.SuiteWireId &&
            echo.Length == sent.Count && echo.Zip(sent).All(pair => pair.First.SuiteWireId == pair.Second.SuiteWireId &&
                pair.First.PublicKey.SequenceEqual(pair.Second.PublicKey)), "Pairing must echo the canonical serialized JOIN in order.");
        CurrentPathWebRtcSignalingPayload Changed(params CurrentPathBootstrapKemPublicKey[] inventory) =>
            new(protocolSigningAlgorithm: dual.ProtocolSigningAlgorithm, protocolPublicKeyFingerprint: dual.ProtocolPublicKeyFingerprint,
                protocolPublicKeyBytes: dual.ProtocolPublicKey.ToArray(), kemPublicKeys: inventory);
        MustReject(() => WindowsWebRtcPairing.PairingKeysFromJoin(dual, Changed()));
        MustReject(() => WindowsWebRtcPairing.PairingKeysFromJoin(dual, Changed(sent[1], sent[0])));
        MustReject(() => WindowsWebRtcPairing.PairingKeysFromJoin(dual, Changed(sent[0], sent[0])));
        MustReject(() => WindowsWebRtcPairing.PairingKeysFromJoin(dual, qJoin));
        MustReject(() => WindowsWebRtcPairing.PairingKeysFromJoin(known, decoded));
        sent[0].PublicKey[0] ^= 1;
        Require(echo[0].PublicKey.SequenceEqual(q.PublicKey), "A later JOIN mutation changed an established identity.");
        MustReject(() => WindowsWebRtcPairing.PairingKeysFromJoin(dual, decoded));
        var other = new LanKemPublicKey(qSuite, Enumerable.Repeat((byte)42, QPeriaptKeyEncoding.PublicLength).ToArray());
        MustReject(() => Session().ReceiveIdentity(identity with { KemPublicKeys = [other] }));
        MustReject(() => Session().ReceiveIdentity(identity with { KemPublicKeys = [ml] }));
        MustReject(() => Session(WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65).ReceiveIdentity(identity));
        MustReject(() => Session().ReceiveIdentity(identity with { Platform = "iOS", OsVersion = "25.0" }));
        MustReject(() => Import(q, q));
        MustReject(() => Import(q, ml, new(0x0102, Enumerable.Repeat((byte)1, 1184).ToArray())));
        MustReject(() => Import(new LanKemPublicKey(qSuite, new byte[16])));
        MustReject(() => Import(new LanKemPublicKey(0x0011, q.PublicKey)));
        return Task.CompletedTask;
    }

    private static Task Framing()
    {
        var wire = new Wire(); var plane = new WebRtcProductFramedPlane(wire);
        wire.Inject([]);
        Require(plane.ReceiveProgress() == (0L, 0, 4), "An empty callback fabricated transport activity.");
        wire.Inject([0,0]);
        var header = plane.ReceiveProgress();
        Require(header.LastChunkAt > 0 && header.Buffered == 2 && header.Expected == 4, "Fragmented header progress was lost.");
        wire.Inject([0,3,1,2]);
        var body = plane.ReceiveProgress();
        Require(body.LastChunkAt >= header.LastChunkAt && body.Buffered == 2 && body.Expected == 3, "Incomplete payload progress was lost.");
        wire.Inject([3,0,0,0,1,4]);
        Require(plane.ReceiveProgress().Buffered == 0, "Completed frames were reported as partial.");
        var data = new List<byte[]>(); plane.MessageReceived += data.Add;
        Require(data.Count == 2 && data[0].SequenceEqual(new byte[]{1,2,3}) && data[1].SequenceEqual(new byte[]{4}), "Framing lost the initial handoff or message boundary.");
        try { wire.Inject([255,255,255,255]); throw new Exception("Oversized payload accepted."); }
        catch (InvalidDataException) { }
        Require(!plane.IsConnected, "The invalid stream remained usable.");
        return Task.CompletedTask;
    }
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
