using System.Security.Cryptography;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.FileTransfer;
using Skybridge.WinClient.Services.RemoteControl;

internal static partial class WindowsWebRtcFileSessionTests
{
    private enum Scenario { Ordinary, Idle, Files, SenderStopped, Once, Backlog, Cancel, Revoke, RetryRelease, Sound, ScreenOnly }

    internal static readonly (string Name, Func<Task> Run)[] DesktopCases =
    [
        ("WebRTC sound binds the selected media profile, local role and exact credential lifetime", AudioWire),
        ("WebRTC screen-only consent cannot open a system audio sender", () => Desktop(WebRtcDesktopDecision.View, scenario: Scenario.ScreenOnly)),
        ("WebRTC sound survives two relay renewals without resetting its packet sequence and stops at withdrawal", () => Desktop(WebRtcDesktopDecision.ViewWithSound, scenario: Scenario.Sound)),
        ("WebRTC answers initiate only an idle remote channel on a connected DTLS client", WebRtcMediaAnswerTests.AnswerRole),
        ("WebRTC handoff rejects a stale owner, excess frames and over-budget bytes without partial delivery", HandshakeQueueLimits),
        ("WebRTC forwards complete frames immediately following either signed Finished exactly once", HandshakeHandoff),
        ("WebRTC display approval rejects unbound receipts, roles, keyboard namespaces and unsupported operations", DesktopWire),
        ("WebRTC sender withdrawal cancels only its pending offer and permits a fresh delivery", () => Desktop(WebRtcDesktopDecision.View, scenario: Scenario.SenderStopped)),
        ("WebRTC file consent gates offers, approval, final rename and a fresh transfer without revoking the desktop", () => Desktop(WebRtcDesktopDecision.View, scenario: Scenario.Files)),
        ("WebRTC uninvited screen requests promptly stop while the paired file session stays ready", () => Desktop(WebRtcDesktopDecision.Decline, scenario: Scenario.Idle)),
        ("WebRTC display denial cannot acquire capture, input or clipboard", () => Desktop(WebRtcDesktopDecision.Decline)),
        ("WebRTC observers can receive video without input or clipboard", () => Desktop(WebRtcDesktopDecision.View)),
        ("WebRTC authorized control, bidirectional clipboard and a concurrent file stay in the same approved room", () => Desktop(WebRtcDesktopDecision.Control)),
        ("WebRTC desktop rejects one-time file comparison and a stale room owner", () => Desktop(WebRtcDesktopDecision.View, scenario: Scenario.Once)),
        ("WebRTC desktop overrun retires only the affected desktop and never replays input", () => Desktop(WebRtcDesktopDecision.Control, scenario: Scenario.Backlog)),
        ("WebRTC cancellation withdraws the pending screen approval before capture", () => Desktop(WebRtcDesktopDecision.Decline, scenario: Scenario.Cancel)),
        ("WebRTC clipboard revocation ends the screen and releases all held input", () => Desktop(WebRtcDesktopDecision.Control, scenario: Scenario.Revoke)),
        ("WebRTC failed native release remains owned until the original owner retries it", () => Desktop(WebRtcDesktopDecision.View, scenario: Scenario.RetryRelease)),
        ("WebRTC shared carrier overrun fails the room before any desktop can be presented", SharedOverrun)
    ];

    internal static Task DesktopOverHelpers(IWebRtcProductControlPlane left, IWebRtcProductControlPlane right) =>
        Desktop(WebRtcDesktopDecision.Control, left, right);

    // A portable cross-language fixture, consumed after opening the authenticated
    // packet. No native clipboard, input, account or display APIs are involved.
    internal static void VerifyFirstPicture(string path)
    {
        using var source = File.OpenRead(path);
        Require(source.Length is > 0 and <= WebRtcProductFramedPlane.MaximumPayload, "Invalid picture size.");
        using var packet = new WebRtcDesktopLink.Packet(WebRtcAppSecurePacketType.RemoteDesktop, new byte[(int)source.Length]);
        source.ReadExactly(packet.Payload);
        var picture = WebRtcDesktopWire.DecodePicture(packet);
        new RemotePictureHistory().Accept(picture);
        Require(picture.Sequence == 1, "An independent WebRTC stream must begin with sequence one.");
        Console.WriteLine($"PASS first H264 picture {picture.Width} {picture.Height} {picture.Sequence} {Convert.ToHexStringLower(SHA256.HashData(picture.Bytes))}");
    }

    // A real initiator may enqueue its first encrypted identity directly
    // after Finished. A DataChannel delivery boundary is not a protocol boundary.
    private static async Task HandshakeHandoff()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("webrtc-handoff-");
        try
        {
            Task<RemoteControlIdentityStore> Store(string name) =>
                RemoteControlIdentityStore.LoadOrCreateAsync(Path.Combine(root.FullName, name), name,
                    new ClassicFileTransferOperationTests.IsolatedProtector(), AtomicSessionFileCommitter.Instance,
                    token, () => DesktopPqcMode.MlKem);
            using var left = await Store("one");
            using var right = await Store("two");
            var combined = 0;
            byte[] Bundle(byte[] bytes)
            {
                if (bytes.Length != 4 + WebRtcProductHandshakeCodec.FinishedEncodedLength ||
                    !bytes.AsSpan(4).StartsWith(WebRtcProductHandshakeCodec.FinishedMagicBytes)) return bytes;
                Interlocked.Increment(ref combined);
                // Two distinct complete frames followed by a split prefix.
                // These are transport markers, never admitted as application data.
                return [.. bytes, 0,0,0,1, 71, 0,0,0,1, 72, 0,0];
            }
            var rawA = new Wire(Bundle);
            var rawB = new Wire(Bundle) { Other = rawA };
            rawA.Other = rawB;
            var a = new WebRtcProductFramedPlane(rawA);
            var b = new WebRtcProductFramedPlane(rawB);
            var alice = left.PublicMaterial;
            var bob = right.PublicMaterial;
            using var ca = left.CreateWebRtcInitiator(bob,
                new(bob.DeviceId, bob.DeviceName, WindowsWebRtcPairing.JoinPayload(bob)));
            using var cb = right.CreateCryptoProvider();
            var sa = new WebRtcProductSecureSessionStore();
            var sb = new WebRtcProductSecureSessionStore();
            try
            {
                var answer = new WebRtcProductHandshakeDriver(cb, sb).StartResponderAsync(Context(b, alice, "answer") with
                    { SecureSessionState = WebRtcProductControlSecureSessionState.TransportOnly, SessionIncarnation = null }, token);
                var offer = new WebRtcProductHandshakeDriver(ca, sa).StartInitiatorAsync(Context(a, bob, "offer") with
                    { SecureSessionState = WebRtcProductControlSecureSessionState.TransportOnly, SessionIncarnation = null }, token);
                var sessions = await Task.WhenAll(offer, answer);
                using var keysA = sa.RequireEstablishedKeys(sessions[0]);
                using var keysB = sb.RequireEstablishedKeys(sessions[1]);
                Require(combined == 2 && keysA.TranscriptHash.Span.SequenceEqual(keysB.TranscriptHash.Span),
                    "Both signed Finished messages must share an ordered delivery with later frames.");
                foreach (var (carrier, receiver) in new[] { (rawA, a), (rawB, b) })
                {
                    carrier.Inject([0,1,73]);
                    var events = new List<byte>();
                    void Receive(byte[] frame) => events.Add(frame.Single());
                    receiver.MessageReceived += Receive;
                    carrier.Inject([0,0,0,1,74]);
                    receiver.MessageReceived -= Receive;
                    receiver.MessageReceived += Receive;
                    receiver.MessageReceived -= Receive;
                    Require(events.SequenceEqual(new byte[] { 71, 72, 73, 74 }),
                        "A complete frame after Finished was dropped, duplicated or reordered.");
                }
            }
            finally { sa.ClearAllForGlobalShutdown(); sb.ClearAllForGlobalShutdown(); }
        }
        finally { root.Delete(recursive: true); }
    }

    private static Task HandshakeQueueLimits()
    {
        static void CheckLimit(byte[][] frames)
        {
            var raw = new Wire();
            var carrier = new WebRtcProductFramedPlane(raw);
            static void Owner(byte[] _) => throw new Exception("Unexpected delivery to handshake.");
            static void Unrelated(byte[] _) => throw new Exception("Another owner received a frame.");
            carrier.MessageReceived += Owner;
            try
            {
                carrier.FinishHandshake(Unrelated, () => throw new Exception("Unrelated owner reached the queue."));
                throw new Exception("A stale owner took the handshake.");
            }
            catch (InvalidOperationException e) when (e.Message.Contains("no longer owns")) { }
            Require(carrier.IsConnected, "An unrelated consumer disrupted a valid handshake.");
            try { carrier.FinishHandshake(Owner, () => frames); throw new Exception("Excessive queued records were accepted."); }
            catch (InvalidDataException e) when (e.Message.Contains("handoff")) { }
            carrier.MessageReceived -= Owner;
            Require(!carrier.IsConnected, "Handoff overflow was reported as a live session.");
            try { carrier.MessageReceived += Unrelated; throw new Exception("Overflow handed off a partial queue."); }
            catch (InvalidOperationException e) when (e.Message.Contains("has ended")) { }
        }
        CheckLimit(Enumerable.Range(0, 17).Select(i => new byte[] { (byte)i }).ToArray());
        CheckLimit([new byte[WebRtcProductFramedPlane.MaximumPayload], [1]]);
        return Task.CompletedTask;
    }

    private static Task DesktopWire()
    {
        static void Invalid(Action operation)
        {
            try { operation(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("The WebRTC desktop accepted an invalid message.");
        }
        var user = new RemoteControlSecurityIdentity("Guest", "guest", "id:71111111-1111-4111-8111-111111111111", "Laptop");
        var request = WebRtcDesktopWire.Request(user, false);
        WebRtcDesktopWire.Validate(request, user.DeviceId);
        var ack = WebRtcDesktopWire.Accept(request, true);
        var approved = WebRtcDesktopWire.ValidateReceipt(request, ack);
        Require(approved.AllowsInput && approved.Lease.HasValue, "No input owner was returned.");
        foreach (var other in new[] { ack with { Transaction = new(Guid.NewGuid()) }, ack with { KeyboardCodeNamespace = "unsupported" },
            ack with { KeyboardCodeNamespace = null }, ack with { AcceptedAt = double.NaN }, ack with { AudioEndpointPresent = true },
            ack with { StreamRefreshToken = 2 }, ack with { ScreenFrameTransport = "sbrf-v1" } })
            Invalid(() => WebRtcDesktopWire.ValidateReceipt(request, other));
        var linux = WebRtcDesktopWire.ValidateReceipt(request, ack with { ControlAccess = null });
        Require(linux.AllowsInput && linux.Lease == request.StreamConfigurationTransaction.Id, "The HID acknowledgement lost its local lifetime.");
        Require(!WebRtcDesktopWire.ValidateReceipt(request, ack with { ControlAccess = null, KeyboardCodeNamespace = null }).AllowsInput,
            "An unconfirmed keyboard granted control.");
        var point = new RemotePointerEvent("mouseMoved", 1279, 719, 3.25, null);
        var normalized = WebRtcDesktopWire.Normalize(point, 1280, 720);
        Require(normalized is { X: 1, Y: 1 } && WebRtcDesktopWire.ToPixels(normalized, 1280, 720) == point, "Pointer lost the final pixel.");
        Invalid(() => WebRtcDesktopWire.ToPixels(normalized with { Y = 1.01 }, 1280, 720));
        Invalid(() => WebRtcDesktopWire.Normalize(point with { X = double.NaN }, 1280, 720));
        int count = 0;
        for (int p = 0; p < 256; p++)
        {
            if (!WebRtcDesktopWire.SupportsKey(p)) continue;
            _ = WindowsRemoteInputPolicy.MapMacKey((ushort)p);
            var key = new RemoteKeyEvent("keyDown", p, 5.1);
            var wire = WebRtcDesktopWire.ToWire(key);
            Require(WebRtcDesktopWire.FromWire(wire) == key && wire.KeyCodeNamespace == "usb-hid-keyboard-v1",
                "Physical keyboard mapping is not reversible.");
            count++;
        }
        Require(count == 111 && WebRtcDesktopWire.ToWire(new("keyDown", 0, 1)).KeyCode == 4,
            "Unexpected physical keyboard coverage.");
        Invalid(() => WebRtcDesktopWire.FromWire(new("keyDown", 4, "wrong", 1)));
        Invalid(() => WebRtcDesktopWire.FromWire(new("keyDown", 0, WebRtcDesktopWire.Keyboard, 1)));
        using var misplaced = new WebRtcDesktopLink.Packet(WebRtcAppSecurePacketType.RemoteDesktop, RemoteControlWire.EncodeMessage("keyboardEvent", point));
        Invalid(() => WebRtcDesktopWire.DecodePicture(misplaced));
        return Task.CompletedTask;
    }

    private static async Task Desktop(WebRtcDesktopDecision decision,
        IWebRtcProductControlPlane? nativeA = null, IWebRtcProductControlPlane? nativeB = null,
        Scenario scenario = Scenario.Ordinary)
    {
        bool transient = scenario == Scenario.Once;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        var rawA = new Wire(); var rawB = new Wire(); rawA.Other = rawB; rawB.Other = rawA;
        var a = new WebRtcProductFramedPlane(nativeA ?? rawA); var b = new WebRtcProductFramedPlane(nativeB ?? rawB);
        var (alice, bob, keyA, keyB, ownerA, ownerB) = await CreateOwnersAsync(a, b, token);
        using var ka = keyA; using var kb = keyB;
        // The receiver explicitly rejects redirected parents. Use the same
        // unredirected fixture root as the bidirectional file contracts.
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "sbwc-display-" + Guid.NewGuid().ToString("N")));
        try
        {
            var incoming = root.CreateSubdirectory("received").FullName;
            string? codeA = null, codeB = null;
            var saved = 0;
            WebRtcPairingPolicy Policy(bool sender) => new(false, false, (_, code, _) =>
            {
                if (sender) codeA = code; else codeB = code;
                return Task.FromResult(transient ? WebRtcComparison.AllowOnce : WebRtcComparison.Remember);
            }, (peer, _) =>
            {
                Require(peer.HasSameAuthority(sender ? bob : alice), "Wrong room peer.");
                Interlocked.Increment(ref saved);
            });
            var offerSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFile = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var localFiles = new RoomFileSettings();
            using var peerFiles = new RoomFileSettings();
            var revokeBeforePublish = false;
            var inspected = false;
            Task<string> Publish(string partial, string folder, string name, string sha, Action<Action> authorize, CancellationToken ct)
            {
                if (revokeBeforePublish)
                {
                    Require(File.Exists(partial) && !File.Exists(Path.Combine(folder, name)), "A partial file escaped staging.");
                    inspected = true;
                    peerFiles.Service.EnableRemoteFileTransfer = false;
                    peerFiles.Service.EnableRemoteFileTransfer = true;
                }
                return ClassicFileTransferReceiver.PublishVerifiedAsync(partial, folder, name, sha, authorize, ct);
            }
            var approvalWithdrawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closedOffer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var receive = new WindowsWebRtcReceiveOptions(() => incoming,
                async (metadata, folder, ct) =>
                {
                    Require(metadata.SenderDeviceId == alice.DeviceId && folder == incoming, "Wrong file recipient.");
                    offerSeen.TrySetResult();
                    try { await releaseFile.Task.WaitAsync(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        approvalWithdrawn.TrySetResult();
                        throw;
                    }
                    return true;
                },
                _ => { }, (_, result, error) =>
                {
                    if (result is null && error is OperationCanceledException) closedOffer.TrySetResult();
                }, scenario == Scenario.Files ? Publish : null);
            await using var relay = scenario is Scenario.Sound or Scenario.ScreenOnly ? new TestMediaService() : null;
            await using var left = new WindowsWebRtcFileSession(ownerA, ka, alice, bob, Policy(true),
                WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65, WindowsWebRtcPairing.JoinPayload(alice), localFiles.Service,
                mediaLease: relay?.Provider("initiator"));
            await using var right = new WindowsWebRtcFileSession(ownerB, kb, bob, alice, Policy(false),
                WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65, WindowsWebRtcPairing.JoinPayload(bob), peerFiles.Service, receive,
                mediaLease: relay?.Provider("responder"));
            Require(!left.HasDesktopPeer && !right.HasDesktopPeer, "An unauthenticated connection appeared in the picker.");
            var loopA = left.RunAsync(token); var loopB = right.RunAsync(token);
            try
            {
                await Task.WhenAll(left.PairingApproved, right.PairingApproved).WaitAsync(token);
                Require(codeA is { Length: 6 } && codeA == codeB && Volatile.Read(ref saved) == (transient ? 0 : 2),
                    "No mutual signed comparison.");
                void Denied(WindowsWebRtcFileRecipient target)
                {
                    try { using var link = left.OpenDesktop(target, token.ThrowIfCancellationRequested); }
                    catch (InvalidOperationException error) when (error.Message.Contains("verified WebRTC desktop")) { return; }
                    throw new InvalidOperationException("A stale or occupied room created a desktop.");
                }
                Denied(left.Recipient with { Owner = right.Recipient.Owner });
                if (transient)
                {
                    Denied(left.Recipient);
                    Require(!left.HasDesktopPeer && !right.HasDesktopPeer, "File consent promoted to a remembered desktop.");
                    return;
                }
                using var send = left.OpenDesktop(left.Recipient, token.ThrowIfCancellationRequested);
                if (scenario == Scenario.Idle)
                {
                    using var viewer = new WebRtcDesktopViewer(send, new("Test", "account", alice.DeviceId, alice.DeviceName),
                        (_, _) => throw new Exception("An uninvited screen appeared."), _ => throw new Exception("An uninvited grant appeared."), null);
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                    stop.CancelAfter(TimeSpan.FromSeconds(4));
                    await viewer.RunAsync(stop.Token);
                    try { await viewer.Ready; throw new Exception("Uninvited screen granted."); }
                    catch (InvalidOperationException e) when (e.Message.Contains("did not approve")) { }
                    Require(viewer.Access is null && right.HasDesktopPeer && !loopA.IsCompleted && !loopB.IsCompleted,
                        "Refusing a desktop ended the room.");
                    var path = Path.Combine(root.FullName, "after-refusal.bin");
                    var bytes = RandomNumberGenerator.GetBytes(8197);
                    await File.WriteAllBytesAsync(path, bytes, token);
                    releaseFile.SetResult();
                    var savedFile = await left.SendFileAsync(Guid.NewGuid().ToString("D"), path, null, token);
                    Require(savedFile.FileHash == Convert.ToHexStringLower(SHA256.HashData(bytes)) &&
                        (await File.ReadAllBytesAsync(Path.Combine(incoming,"after-refusal.bin"), token)).SequenceEqual(bytes),
                        "The refused room did not deliver the next approved file.");
                    return;
                }
                using var accept = right.OpenDesktop(right.Recipient, token.ThrowIfCancellationRequested);
                Denied(left.Recipient);
                if (relay is not null)
                {
                    await RoomSound(relay, send, accept, localFiles.Service, peerFiles.Service, scenario == Scenario.Sound, token);
                    Require(left.HasFilePeer && right.HasFilePeer && !loopA.IsCompleted && !loopB.IsCompleted,
                        "Sound retirement closed the file session.");
                    return;
                }
                if (scenario == Scenario.SenderStopped)
                {
                    var path = Path.Combine(root.FullName, "withdrawn.bin");
                    var bytes = RandomNumberGenerator.GetBytes(65539);
                    await File.WriteAllBytesAsync(path, bytes, token);
                    var sending = left.SendFileAsync(Guid.NewGuid().ToString("D"), path, null, token);
                    await offerSeen.Task.WaitAsync(token);
                    localFiles.Service.EnableRemoteFileTransfer = false;
                    try { await sending; throw new Exception("A revoked sender returned a receipt."); }
                    catch (ClassicFileTransferRejectedException error) when (error.InnerException is OperationCanceledException) { }
                    try { await Task.WhenAll(approvalWithdrawn.Task, closedOffer.Task).WaitAsync(TimeSpan.FromSeconds(4), token); }
                    catch (TimeoutException error)
                    {
                        throw new TimeoutException($"Approval cancellation: {approvalWithdrawn.Task.Status}, completion: {closedOffer.Task.Status}, " +
                            $"sender: {loopA.Status}, receiver: {loopB.Status}.", error);
                    }
                    Require(!left.HasFilePeer && !Directory.EnumerateFileSystemEntries(incoming).Any() &&
                        right.HasFilePeer && !loopA.IsCompleted && !loopB.IsCompleted, "The wrong owner was revoked.");
                    send.RequireCurrent();
                    accept.RequireCurrent();
                    releaseFile.SetResult();
                    localFiles.Service.EnableRemoteFileTransfer = true;
                    var fresh = await left.SendFileAsync(Guid.NewGuid().ToString("D"), path, null, token);
                    Require(fresh.Bytes == bytes.Length && fresh.FileHash == Convert.ToHexStringLower(SHA256.HashData(bytes)) &&
                        (await File.ReadAllBytesAsync(Path.Combine(incoming, "withdrawn.bin"), token)).SequenceEqual(bytes),
                        "Fresh delivery inherited the previous cancellation.");
                    return;
                }
                if (scenario == Scenario.Files)
                {
                    var path = Path.Combine(root.FullName, "permission.bin");
                    var bytes = RandomNumberGenerator.GetBytes(131_093);
                    await File.WriteAllBytesAsync(path, bytes, token);
                    Task<ClassicFileTransferResult> TransferOnce() =>
                        left.SendFileAsync(Guid.NewGuid().ToString("D"), path, null, token);
                    async Task Refused(Task<ClassicFileTransferResult> operation)
                    {
                        try { await operation.WaitAsync(token); throw new Exception("A revoked offer was accepted."); }
                        catch (ClassicFileTransferRejectedException) { }
                        Require(!Directory.EnumerateFileSystemEntries(incoming).Any(), "Revocation left a final or partial file.");
                        send.RequireCurrent();
                        accept.RequireCurrent();
                        Require(!loopA.IsCompleted && !loopB.IsCompleted, "Revoking files ended the authenticated room.");
                    }
                    localFiles.Service.EnableRemoteFileTransfer = false;
                    Require(!left.HasFilePeer && left.HasDesktopPeer, "The local selector exposed a disabled WebRTC recipient.");
                    try { await TransferOnce(); throw new Exception("A stale recipient started sending."); }
                    catch (InvalidOperationException ex) when (ex.Message.Contains("disabled in remote desktop settings")) { }
                    localFiles.Service.EnableRemoteFileTransfer = true;
                    peerFiles.Service.EnableRemoteFileTransfer = false;
                    await Refused(TransferOnce());
                    Require(!offerSeen.Task.IsCompleted && !right.HasFilePeer && right.HasDesktopPeer,
                        "A disabled receive path requested approval or revoked screen consent.");
                    peerFiles.Service.EnableRemoteFileTransfer = true;
                    var pendingApproval = TransferOnce();
                    await offerSeen.Task.WaitAsync(token);
                    peerFiles.Service.EnableRemoteFileTransfer = false;
                    peerFiles.Service.EnableRemoteFileTransfer = true;
                    await Refused(pendingApproval);
                    releaseFile.SetResult();
                    revokeBeforePublish = true;
                    await Refused(TransferOnce());
                    Require(inspected, "The commit race did not reach the temporary file.");
                    revokeBeforePublish = false;
                    var delivered = await TransferOnce();
                    Require(left.HasFilePeer && right.HasFilePeer && delivered.Bytes == bytes.Length &&
                        delivered.FileHash == Convert.ToHexStringLower(SHA256.HashData(bytes)) &&
                        (await File.ReadAllBytesAsync(Path.Combine(incoming, "permission.bin"), token)).SequenceEqual(bytes),
                        "A fresh offer did not reach its authenticated disk receipt.");
                    send.RequireCurrent();
                    accept.RequireCurrent();
                    return;
                }
                if (scenario == Scenario.Backlog)
                {
                    for (int i = 0; i < 17; i++)
                    {
                        // Fill the desktop queue, not the separate bounded room reader.
                        while (accept.PendingMessages != i)
                        {
                            if (loopB.IsCompleted) { await loopB; throw new Exception("Room ended before desktop saturation."); }
                            await Task.Delay(1, token);
                        }
                        await send.SendControlAsync("streamConfiguration", WebRtcDesktopWire.Stop(), token);
                    }
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        try { accept.RequireCurrent(); }
                        catch (IOException e) when (e.InnerException?.Message.Contains("fell behind") == true) { break; }
                        await Task.Delay(10, token);
                    }
                    Require(!loopA.IsCompleted && !loopB.IsCompleted, "A saturated desktop retired the room.");
                    return;
                }
                await ExchangeDesktop(left, right, send, accept, root.FullName, incoming, decision, offerSeen.Task, releaseFile, scenario, token);
                Require(!loopA.IsCompleted && !loopB.IsCompleted, "The end of the desktop retired file transfer.");
            }
            finally
            {
                timeout.Cancel();
                try { await Task.WhenAll(loopA, loopB); } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
        }
        finally { root.Delete(true); }
    }

    private static async Task SharedOverrun()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        var rawA = new Wire();
        var rawB = new Wire { Other = rawA };
        rawA.Other = rawB;
        var a = new WebRtcProductFramedPlane(rawA);
        var b = new WebRtcProductFramedPlane(rawB);
        var (alice, bob, keyA, keyB, context, _) = await CreateOwnersAsync(a, b, token);
        using var ka = keyA;
        using var kb = keyB;
        var policy = new WebRtcPairingPolicy(false, false,
            (_, _, _) => throw new Exception("No pairing was requested."), (_, _) => throw new Exception("Unexpected authorization."));
        using var files = new RoomFileSettings();
        await using var room = new WindowsWebRtcFileSession(context, ka, alice, bob, policy,
            WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65, WindowsWebRtcPairing.JoinPayload(alice), files.Service);
        // Hold the consumer until all 17 complete, authenticated messages
        // arrive. A half-processed room cannot be advertised as connected.
        for (ulong counter = 1; counter <= 17; ++counter)
        {
            var encrypted = WebRtcControlChannelCodec.EncryptAppPayload(
                RemoteControlWire.EncodeMessage("streamConfiguration", WebRtcDesktopWire.Stop()),
                kb, WebRtcAppSecurePacketType.RemoteControl, counter);
            await b.SendAsync(encrypted, token);
        }
        try { await room.RunAsync(token); throw new Exception("Shared overflow was not surfaced."); }
        catch (IOException error) when (error.Message.Contains("secure message queue is full"))
        {
            Require(!room.HasDesktopPeer && !room.PairingApproved.IsCompletedSuccessfully,
                "An overrun published a usable desktop.");
        }
    }

    private static async Task ExchangeDesktop(WindowsWebRtcFileSession left, WindowsWebRtcFileSession right,
        WebRtcDesktopLink viewerLink, WebRtcDesktopLink hostLink, string root, string incoming,
        WebRtcDesktopDecision decision, Task offerSeen, TaskCompletionSource releaseFile, Scenario scenario, CancellationToken token)
    {
        var viewerPort = new RemoteClipboardTests.Port();
        var hostPort = new RemoteClipboardTests.Port();
        var viewerHub = new RemoteClipboardHub(viewerPort, true);
        var hostHub = new RemoteClipboardHub(hostPort, true);
        var approve = new TaskCompletionSource<WebRtcDesktopDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var presented = new TaskCompletionSource<WebRtcDesktopPrompt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource<RemoteH264ScreenFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = new TaskCompletionSource<RemoteControlHostSessionTests.FakeStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<WindowsDesktopEncodedFrame, CancellationToken, Task>? emit = null;
        using var host = new WebRtcDesktopHost(hostLink, (config, send, audio) =>
        {
            Require(config is { Width: 2560, Height: 1440, TargetFrameRate: 60, KeyFrameInterval: 60,
                EnableHardwareAcceleration: false, QualityPreset: "high", VideoCompressionLevel: 22,
                LowLatencyMode: true, EnableAppleSiliconOptimization: false, RefreshStrategy: "instant",
                JitterBufferFrames: 1, LossRecoveryMode: "fast-retransmit",
                ScreenFrameTransport: "webrtc", KeyboardCodeNamespace: "usb-hid-keyboard-v1" } &&
                config.RemoteControlSecurityIdentity?.DeviceId == viewerLink.Local.DeviceId,
                "The approved WebRTC stream lost the viewer profile or identity.");
            emit = send;
            var owner = new RemoteControlHostSessionTests.FakeStream(Task.CompletedTask, send, audio);
            current.SetResult(owner);
            return owner;
        }, (prompt, ct) => { presented.SetResult(prompt); return approve.Task.WaitAsync(ct); }, hostHub.Request(), (_, _) => { });
        using var viewer = new WebRtcDesktopViewer(viewerLink,
            new("Test", "account", viewerLink.Local.DeviceId, viewerLink.Local.DeviceName),
            (frame, _) => { first.SetResult(frame); return Task.CompletedTask; }, _ => { }, viewerHub.Request(),
            DesktopStreamPreferences.From(new SkyBridgeSettings { VideoResolution = "qhd1440p", VideoFrameRate = "fps60",
                VideoCompressionQuality = "quality", RdCompressionLevelDisplay = 22, EnableHardwareAcceleration = false,
                RdLowLatency = true, RdPreferAppleEncoder = false }));
        using var leave = CancellationTokenSource.CreateLinkedTokenSource(token);
        var receive = host.RunAsync(token);
        var watch = viewer.RunAsync(leave.Token);
        var request = await presented.Task.WaitAsync(token);
        Require(request.Peer == right.Recipient && request.ClipboardRequested && request.CanControl && !first.Task.IsCompleted &&
            !current.Task.IsCompleted && !hostHub.HasOwner && !viewerHub.HasOwner, "Capture or clipboard preceded local screen approval.");
        if (scenario == Scenario.Cancel)
        {
            leave.Cancel();
            try { await watch; throw new Exception("Viewer cancellation did not propagate."); }
            catch (OperationCanceledException) when (leave.IsCancellationRequested) { }
            await receive.WaitAsync(token);
            Require(viewer.Ready.IsCanceled && !current.Task.IsCompleted && !host.HasNativeOwner &&
                host.EndReason == RemoteStreamTermination.UserStopped && !hostHub.HasOwner && !viewerHub.HasOwner,
                "A canceled prompt started native work or retained its decision.");
            try { await host.Ready; throw new Exception("Canceled screen approved."); }
            catch (InvalidOperationException e) when (e.Message.Contains("did not approve")) { }
            return;
        }
        approve.SetResult(decision);
        if (decision == WebRtcDesktopDecision.Decline)
        {
            await Task.WhenAll(watch, receive).WaitAsync(token);
            foreach (var ready in new[] { viewer.Ready, host.Ready })
            {
                try { await ready; throw new Exception("A declined viewer became ready."); }
                catch (InvalidOperationException error) when (error.Message.Contains("did not approve")) { }
            }
            Require(!first.Task.IsCompleted && !current.Task.IsCompleted && !hostHub.HasOwner && !viewerHub.HasOwner, "Denial had side effects.");
            return;
        }
        var roles = await Task.WhenAll(viewer.Ready, host.Ready).WaitAsync(token);
        var grant = roles[0];
        bool control = decision == WebRtcDesktopDecision.Control;
        Require(roles[0] == roles[1] && grant.AllowsInput == control && viewerHub.HasOwner == control && hostHub.HasOwner == control,
            "Both roles must agree on control and clipboard.");
        var stream = await current.Task.WaitAsync(token);
        while (stream.Starts == 0) await Task.Delay(10, token);
        var source = Path.Combine(root, "during-screen.bin");
        var content = RandomNumberGenerator.GetBytes(196_731);
        await File.WriteAllBytesAsync(source, content, token);
        string fileId = Guid.NewGuid().ToString("D");
        var sending = left.SendFileAsync(fileId, source, null, token);
        await offerSeen.WaitAsync(token);
        byte[] accessUnit = [0, 0, 0, 1, 0x67, 0x42, 1, 0, 0, 0, 1, 0x68, 1, 0, 0, 0, 1, 0x65, 1];
        await (emit ?? throw new Exception("Missing video worker."))(new(accessUnit, true, 1280, 720, 100), token);
        var screen = await first.Task.WaitAsync(token);
        Require(screen.Sequence == 1 && screen is { Width: 1280, Height: 720, IsKeyFrame: true } &&
            screen.Bytes.AsSpan().SequenceEqual(accessUnit), "The approved screen changed in transit.");
        Require(!sending.IsCompleted, "The file bypassed approval or ended before video arrived.");
        releaseFile.SetResult();
        var receipt = await sending.WaitAsync(token);
        Require(receipt.TransferId == fileId && receipt.Bytes == content.Length &&
            receipt.FileHash == Convert.ToHexStringLower(SHA256.HashData(content)) &&
            (await File.ReadAllBytesAsync(Path.Combine(incoming, "during-screen.bin"), token)).SequenceEqual(content),
            "A screen blocked file completion or the disk readback differs.");
        var pointer = new RemotePointerEvent("mouseMoved", 1279, 719, 3, null);
        if (control)
        {
            await viewer.SendInputAsync("mouseEvent", pointer, grant, token);
            await viewer.SendInputAsync("keyboardEvent", new RemoteKeyEvent("keyDown", 0, 3), grant, token);
            viewerPort.Copy("Desk → monitor 📎"u8.ToArray());
            await hostPort.Expect("Desk → monitor 📎"u8.ToArray(), token);
            hostPort.Copy("Display → viewer 📎"u8.ToArray());
            await viewerPort.Expect("Display → viewer 📎"u8.ToArray(), token);
        }
        else
        {
            try { await viewer.SendInputAsync("mouseEvent", pointer, grant, token); throw new Exception("Observer sent input."); }
            catch (RemoteControlViewerInputAuthorityChangedException) { }
            viewerPort.Copy("not shared"u8.ToArray());
            hostPort.Copy("only on host"u8.ToArray());
        }
        await Task.Delay(650, token);
        if (scenario == Scenario.RetryRelease) stream.CleanupFailures = 1;
        if (scenario == Scenario.Revoke)
        {
            viewerHub.SetEnabled(false);
            try { await watch; throw new Exception("Revocation did not reach the viewer."); }
            catch (InvalidOperationException e) when (e.Message.Contains("Clipboard sharing was disabled")) { }
        }
        else
        {
            leave.Cancel();
            try { await watch; } catch (OperationCanceledException) when (leave.IsCancellationRequested) { }
        }
        if (scenario == Scenario.RetryRelease)
        {
            try { await receive; throw new Exception("Cleanup failure not surfaced."); }
            catch (IOException e) when (e.Message.Contains("release temporarily unavailable"))
            {
                Require(host.HasNativeOwner && host.Access is null && stream.DisposeCalls == 1, "Failed cleanup lost its owner.");
                await host.CleanupAsync();
            }
        }
        else await receive.WaitAsync(token);
        Require(!host.HasNativeOwner && !viewerHub.HasOwner && !hostHub.HasOwner && host.Access is null && viewer.Access is null,
            "A grant survived shutdown.");
        Require(stream.DisposeCalls == (scenario == Scenario.RetryRelease ? 2 : 1) && stream.FakeInput.Actions.SequenceEqual(control ? ["move", "key:0:True", "release"] : ["release"]),
            "Unapproved input or unreleased input.");
        Require(!control || stream.FakeInput.Points.Single() == (1d, 1d), "The host lost the last pixel.");
        int expected = control ? 1 : 0;
        Require(viewerPort.Writes == expected && hostPort.Writes == expected && viewerPort.Reads == expected && hostPort.Reads == expected,
            "A clipboard loop or observer change reached the other device.");
    }
}
