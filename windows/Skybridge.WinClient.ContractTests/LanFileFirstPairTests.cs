using System.Net;
using System.Net.Sockets;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Threading.Channels;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.Audio;
using Skybridge.WinClient.Services.FileTransfer;
using Skybridge.WinClient.Services.RemoteControl;

internal static class LanFileFirstPairTests
{
    internal sealed class Operator : ILanPibApprovalPresenter
    {
        private sealed class Preview(LanPibApprovalRequest request)
        {
            internal LanPibApprovalRequest Request { get; } = request;
            internal readonly TaskCompletionSource Dismiss = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource Removed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly Channel<Preview> _shown = Channel.CreateBounded<Preview>(1);
        private Preview? _comparison;
        internal bool Accept;
        internal int Decisions;

        public async Task ShowCodeAsync(LanPibApprovalRequest request, CancellationToken token)
        {
            request.RequireCurrent();
            token.ThrowIfCancellationRequested();
            var view = new Preview(request);
            if (!_shown.Writer.TryWrite(view))
                throw new InvalidOperationException("A pairing preview was still waiting for an operator.");
            try { await view.Dismiss.Task.WaitAsync(token); }
            finally { view.Removed.SetResult(); }
        }

        internal async Task CompareAsync(string digits, CancellationToken token)
        {
            var view = await _shown.Reader.ReadAsync(token);
            view.Request.RequireCurrent();
            if (view.Request.SasCode != digits || Interlocked.CompareExchange(ref _comparison, view, null) != null)
                throw new InvalidOperationException("The screens did not show the same transaction.");
        }

        internal async Task DismissRejectedAsync(CancellationToken token)
        {
            // The client can reject the candidate before the responder's
            // presentation task even starts. Dismiss this read-only view
            // and wait for its removal before attempting the next pairing.
            var view = await _shown.Reader.ReadAsync(token);
            view.Request.RequireCurrent();
            view.Dismiss.SetResult();
            await view.Removed.Task.WaitAsync(token);
        }

        public Task<bool> ShowAsync(LanPibApprovalRequest request, CancellationToken token)
        {
            request.RequireCurrent();
            token.ThrowIfCancellationRequested();
            var view = Interlocked.Exchange(ref _comparison, null);
            if (view is null || !view.Removed.Task.IsCompletedSuccessfully ||
                view.Request.Request.TransactionId != request.Request.TransactionId ||
                view.Request.Candidate != request.Candidate || view.Request.SasCode != request.SasCode)
                throw new InvalidOperationException("Signed approval did not match the retired preview.");
            Decisions++;
            return Task.FromResult(Accept);
        }
    }

    private sealed class InterruptMain : IProgress<ClassicFileTransferProgress>
    {
        private Socket? _connection;
        internal void Arm(Socket connection) => Interlocked.Exchange(ref _connection, connection);

        public void Report(ClassicFileTransferProgress progress)
        {
            if (progress.Bytes == 65536)
                Interlocked.Exchange(ref _connection, null)?.Shutdown(SocketShutdown.Both);
        }
    }

    internal static async Task Run()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) throw new PlatformNotSupportedException("Native Windows identity and ordinary file reception are required.");
        var directory = Directory.CreateTempSubdirectory("windows-lan-file-first-pair-");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = deadline.Token;
            var sourceDir = Directory.CreateDirectory(Path.Combine(directory.FullName, "sender"));
            var dest = Directory.CreateDirectory(Path.Combine(directory.FullName, "received"));
            await using var caller = new WindowsDeviceWorkspace(sourceDir.FullName, "Sender");
            var left = await caller.GetConnectionIdentityAsync(ct);
            var receiverDir = Directory.CreateDirectory(Path.Combine(directory.FullName, "receiver"));
            using var right = await RemoteControlIdentityStore.LoadOrCreateAsync(receiverDir.FullName, "Receiver", ct);
            void Require(bool ok, string why) { if (!ok) throw new InvalidOperationException(why); }
            Require(left.FileTransferPeers.Count == 0 && right.FileTransferPeers.Count == 0, "The initial identities already had trust.");
            var approval = new Operator();
            var pib = right.CreatePibResponder(approval, ct.ThrowIfCancellationRequested, filesOnly: true);
            var skr = right.CreateKemRefreshResponder(ct.ThrowIfCancellationRequested, QPeriaptPeerPlatform.LocalVersion(), filesOnly: true);
            var ready = new TaskCompletionSource<LanProductControlSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            var progress = new InterruptMain();
            Socket? admittedSocket = null;
            int offers = 0;
            var saved = new TaskCompletionSource<ClassicFileTransferResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var file = new ClassicFileTransferListener(id =>
            {
                var session = ready.Task.IsCompletedSuccessfully ? ready.Task.Result : throw new IOException("Missing admitted MAIN.");
                Require(RemoteControlHandshakeBinding.CanonicalDeviceId(id) == session.PeerDeviceId, "File socket changed sender.");
                return session;
            }, dest.FullName, (_, _, _) => { Interlocked.Increment(ref offers); return Task.FromResult(true); }, progress,
                (_, result, failure) => { if (failure != null) saved.TrySetException(failure); else if (result != null) saved.TrySetResult(result); },
                ct, IPAddress.Loopback, ct.ThrowIfCancellationRequested);
            var receiverPort = file.Port;
            var senderDownloads = Directory.CreateDirectory(Path.Combine(directory.FullName, "return-files"));
            await using var reverseFiles = new ClassicFileTransferListener(caller.RequireIncomingControlSession, senderDownloads.FullName,
                (_, _, _) => Task.FromResult(true), new Progress<ClassicFileTransferProgress>(), (_, _, _) => { },
                ct, IPAddress.Loopback, ct.ThrowIfCancellationRequested);
            var senderPort = reverseFiles.Port;
            var host = right.PublicMaterial;
            await using var main = new LanProductControlListener(async (client, token) =>
            {
                var accepted = await LanProductControlResponder.AcceptWithBootstrapAsync(client,
                    new("Receiver account", "receiver-account", host.DeviceId, host.DeviceName), host,
                    () => right.FileTransferPeers, right.CreateCryptoProvider, receiverPort, token, skr, pib, advertiseGeneralFiles: true);
                if (accepted is not LanIncomingControlResult.Main admitted) return;
                await using var session = admitted.Session;
                admittedSocket = client.Client;
                ready.TrySetResult(session);
                await session.Completion;
            }, () => !ct.IsCancellationRequested);
            main.Start(IPAddress.Loopback, ct);
            var port = checked((ushort)((IPEndPoint)main.RequireLiveListener().LocalEndpoint).Port);
            var address = IPAddress.Loopback.ToString();
            var selected = new DiscoveryBrowserPeerCandidate(new(CoreDiscoveryServiceKind.FileTransfer, host.DeviceId, host.DeviceName,
                CorePeerPlatform.Windows, "Windows", host.ProtocolPublicKeyFingerprint, "file_transfer", "1", PeerCapabilities.Windows()), "", "")
            {
                Routes = new(new(SkyBridgeProtocolConstants.TcpControlDnsSdService, address, port, "Receiver._skybridge._tcp.local","resolved-dns-sd-endpoint"),
                    new(SkyBridgeProtocolConstants.FileTransferDnsSdService, address, file.Port, "Receiver._skybridge-xfer._tcp.local","resolved-dns-sd-endpoint"), null)
            };
            var account = new RemoteControlViewerAccount("Sender account", "sender-account");
            int comparisons = 0;
            async Task<bool> Compare(string name, string code, CancellationToken token)
            {
                Require(name == host.DeviceName, "The pairing screen named a different device.");
                await approval.CompareAsync(code, token);
                Require(left.FileTransferPeers.Count == 0 && right.FileTransferPeers.Count == 0, "A preview or local match prematurely committed a peer.");
                Require(approval.Decisions == comparisons, "An unsigned candidate requested a receiving decision.");
                comparisons++; return true;
            }
            async Task MustFail(Func<Task> attempt)
            {
                try { await attempt(); }
                catch (Exception e) when (e is IOException or InvalidDataException or CryptographicException) { return; }
                throw new InvalidOperationException("An unapproved peer established a file session.");
            }
            using var alternate = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
            await using (var changedAck = new LanProductControlListener(async (client, token) =>
            {
                await using var wire = new TcpProductControlTransport(client, LanBootstrapWire.MaximumBytes, LanBootstrapWire.MaximumBytes);
                var bytes = await wire.ReadAsync(token);
                if (LanBootstrapWire.ReadDiscriminator(bytes.Span) == "protocolIdentityBindingRequest")
                {
                    var pending = LanPibWire.DecodeRequest(bytes.Span);
                    var pendingCandidate = pib.CreateCandidate(pending, token);
                    await wire.SendAsync(LanPibWire.EncodeCandidate(pendingCandidate), token);
                    return;
                }
                var c = LanPibWire.DecodeConfirm(bytes.Span);
                var ack = new LanPibFinalAck(3, c.TransactionId, c.RequesterDeviceId, c.ResponderDeviceId,
                    c.RequesterProtocolIdentityFingerprint, c.ResponderProtocolIdentityFingerprint, c.RequestNonce, c.ConfirmationNonce,
                    c.RequestHashHex, c.CandidateHashHex, LanPibCanonical.ConfirmHash(c), c.SasTranscriptHashHex, true,
                    LanProductControlMessages.Timestamp(DateTimeOffset.UtcNow), c.ExpiresAt, []);
                ack = ack with { ResponderSignature = alternate.SignData(LanPibCanonical.FinalAckPreimage(ack)).ToImmutableArray() };
                await wire.SendAsync(LanPibWire.EncodeFinalAck(ack), token);
            }, () => true))
            {
                changedAck.Start(IPAddress.Loopback, ct);
                var route = selected.Routes.Control! with { Port = checked((ushort)((IPEndPoint)changedAck.RequireLiveListener().LocalEndpoint).Port) };
                await MustFail(() => left.PrepareLanFilePeerAsync(host.DeviceId, host.ProtocolPublicKeyFingerprint, route,
                    (_, _, _) => Task.FromResult(true), ct.ThrowIfCancellationRequested, ct));
                Require(left.FileTransferPeers.Count == 0 && right.FileTransferPeers.Count == 0, "A changed final ACK signer created trust.");
            }
            await MustFail(() => caller.ConnectControlAsync(selected, account, senderPort, ct, Compare, ct.ThrowIfCancellationRequested));
            Require(left.FileTransferPeers.Count == 0 && right.FileTransferPeers.Count == 0 && !ready.Task.IsCompleted,
                "A receiving operator's refusal granted trust or opened MAIN.");
            var impersonator = selected with { Peer = selected.Peer with { PublicKeyFingerprint = new string('c',64) } };
            try
            {
                await caller.ConnectControlAsync(impersonator, account, senderPort, ct, Compare, ct.ThrowIfCancellationRequested);
                throw new InvalidOperationException("A different signer established a file session.");
            }
            catch (InvalidDataException error) when (error.Message == "PIB candidate differs from its request, target or expected signing pin.")
            {
                await approval.DismissRejectedAsync(ct);
            }
            Require(comparisons == 1 && approval.Decisions == 1 && left.FileTransferPeers.Count == 0 &&
                right.FileTransferPeers.Count == 0 && !ready.Task.IsCompleted, "A signer substitution reached approval or created trust.");
            approval.Accept = true;
            var outgoing = await caller.ConnectControlAsync(selected, account, senderPort, ct, Compare, ct.ThrowIfCancellationRequested);
            var incoming = await ready.Task.WaitAsync(ct);
            var epoch = new AccountAudioAuthorization(new AudioAccountScope(
                SessionAuthority.ForSupabaseProject("https://test.invalid"), "sender-account", "tenant"));
            var paired = left.RequireEnrollment(host.DeviceId, host.ProtocolPublicKeyFingerprint);
            caller.AttachMessages(epoch, outgoing);
            var shown = caller.DeviceConnection(epoch, paired) ?? throw new InvalidOperationException("Paired session not found.");
            Require(ReferenceEquals(shown, outgoing) &&
                caller.DeviceConnection(new AccountAudioAuthorization(epoch.Scope), paired) is null &&
                caller.DeviceConnection(epoch, paired with { Instance = Guid.NewGuid() }) is null &&
                caller.DeviceConnection(epoch, paired with { Fingerprint = new string('a', 64) }) is null,
                "Disconnect selection crossed an account, pairing or signer.");
            var expected = left.PublicMaterial.HasQPeriaptKey && host.HasQPeriaptKey
                ? WebRtcProductHandshakeCodec.SuiteQPeriaptPolicyBound : WebRtcProductHandshakeCodec.SuiteXWingMldsa65;
            Require(outgoing.NegotiatedSuite == expected && incoming.NegotiatedSuite == expected,
                "MAIN must use the exact shared SKR-3 suite and must not silently substitute its forward-secret variant.");
            Require(comparisons == 2 && approval.Decisions == 2 && left.FileTransferPeers.Single().ProtocolPublicKeyFingerprint == host.ProtocolPublicKeyFingerprint &&
                right.FileTransferPeers.Single().ProtocolPublicKeyFingerprint == left.PublicMaterial.ProtocolPublicKeyFingerprint &&
                left.TrustedPeers.Count == 0 && right.TrustedPeers.Count == 0 && incoming.LocalIdentity.Capabilities is ["file_transfer", "classic_resume", "classic_approval_v1"],
                "First pairing did not create only mutually approved file authorities.");
            try
            {
                using var unexpected = await left.PrepareTrustedInitiatorAsync(host.DeviceId, host.ProtocolPublicKeyFingerprint,
                    selected.Routes.Control, ct);
                throw new InvalidOperationException("File-only authority obtained a desktop provider.");
            }
            catch (InvalidOperationException error) when (error.Message.Contains("not paired for remote desktop"))
            {
                Require(left.TrustedPeers.Count == 0 && right.TrustedPeers.Count == 0, "A desktop attempt changed a file grant.");
            }
            await using (var changedKem = new LanProductControlListener(async (client, token) =>
            {
                await using var wire = new TcpProductControlTransport(client, LanBootstrapWire.MaximumBytes, LanBootstrapWire.MaximumBytes);
                var request = SignedLanKemRefreshWire.DecodeRequest((await wire.ReadAsync(token)).Span);
                var response = skr.Respond(request, token);
                response = response with { Signature = alternate.SignData(SignedLanKemRefreshCanonical.ResponsePreimage(response)).ToImmutableArray() };
                await wire.SendAsync(SignedLanKemRefreshWire.EncodeResponse(response), token);
            }, () => true))
            {
                changedKem.Start(IPAddress.Loopback, ct);
                var route = selected.Routes.Control! with { Port = checked((ushort)((IPEndPoint)changedKem.RequireLiveListener().LocalEndpoint).Port) };
                await MustFail(() => left.PrepareLanFilePeerAsync(host.DeviceId, host.ProtocolPublicKeyFingerprint, route,
                    (_, _, _) => throw new Exception("Existing signer should use signed KEM refresh."), ct.ThrowIfCancellationRequested, ct));
            }
            outgoing.RequireFileTransferRoute(selected);
            var target = outgoing.CurrentFileRecipient() ?? throw new InvalidOperationException("The ordinary file page has no recipient.");
            var bytes = RandomNumberGenerator.GetBytes(151_121);
            var path = Path.Combine(sourceDir.FullName, "first-ordinary.bin");
            await File.WriteAllBytesAsync(path, bytes, ct);
            var receipt = await ClassicFileTransferSender.SendToRecipientAsync(outgoing, target, Guid.NewGuid().ToString("D"), path, null, ct);
            var persisted = await saved.Task.WaitAsync(ct);
            Require(offers == 1 && receipt.Bytes == bytes.Length && receipt.FileHash == Convert.ToHexStringLower(SHA256.HashData(bytes)) &&
                persisted.FileHash == receipt.FileHash && (await File.ReadAllBytesAsync(Path.Combine(dest.FullName,"first-ordinary.bin"), ct)).SequenceEqual(bytes),
                "An ordinary first transfer did not receive consent, exact bytes and its authenticated receipt.");
            var backTarget = incoming.CurrentFileRecipient() ?? throw new InvalidOperationException("The responder did not find the returning file route.");
            var back = await ClassicFileTransferSender.SendToRecipientAsync(incoming, backTarget, Guid.NewGuid().ToString("D"),
                Path.Combine(dest.FullName, "first-ordinary.bin"), null, ct);
            Require(back.Bytes == bytes.Length && back.FileHash == receipt.FileHash &&
                (await File.ReadAllBytesAsync(Path.Combine(senderDownloads.FullName, "first-ordinary.bin"), ct)).SequenceEqual(bytes),
                "The reverse first-session file lost its signed owner, disk bytes or receipt.");
            // Stop the real control socket before the data socket closes. The
            // receive listener must suspend the approved prefix under DPAPI.
            Require(target.SupportsApproval && target.SupportsResume, "The Windows MAIN exchange lost its file capabilities.");
            var interrupted = RandomNumberGenerator.GetBytes(393217);
            var staged = Path.Combine(sourceDir.FullName, "control-loss.bin");
            var delivered = Path.Combine(dest.FullName, "control-loss.bin");
            await File.WriteAllBytesAsync(staged, interrupted, ct);
            var attempt = new ClassicSendAttempt();
            saved = new(TaskCreationOptions.RunContinuationsAsynchronously);
            progress.Arm(admittedSocket ?? throw new InvalidOperationException("Missing MAIN socket."));
            try
            {
                await ClassicFileTransferSender.SendToRecipientAsync(outgoing, target, attempt.Id, staged, null, ct,
                    new FileSendSettings(65536, 0.25, false), attempt);
                throw new InvalidOperationException("An interrupted send succeeded.");
            }
            catch (ClassicFilePausedException) { }
            try
            {
                await saved.Task.WaitAsync(ct);
                throw new InvalidOperationException("An incomplete receive succeeded.");
            }
            catch (ClassicFilePausedException) { }
            await outgoing.Completion.WaitAsync(ct);
            await incoming.Completion.WaitAsync(ct);
            Require(!File.Exists(delivered) && offers == 2 && attempt.Offered >= 65536 &&
                incoming.TransportInterrupted && outgoing.TransportInterrupted, "Control loss did not retire both sides.");
            ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            saved = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var fresh = await caller.ConnectControlAsync(selected, account, senderPort, ct,
                (_, _, _) => throw new InvalidOperationException("Trusted reconnect asked for another comparison."), ct.ThrowIfCancellationRequested);
            var acceptedAgain = await ready.Task.WaitAsync(ct);
            var currentPeer = left.RequireEnrollment(host.DeviceId, host.ProtocolPublicKeyFingerprint);
            caller.AttachMessages(epoch, fresh);
            try
            {
                await caller.DisconnectDeviceAsync(epoch, currentPeer, shown, ct);
                throw new InvalidOperationException("A stale confirmation closed the reconnected session.");
            }
            catch (UnauthorizedAccessException)
            {
                Require(ReferenceEquals(caller.DeviceConnection(epoch, currentPeer), fresh) && fresh.IsReady,
                    "The replacement session was disturbed.");
            }
            Require(fresh.SessionId != outgoing.SessionId && acceptedAgain.SessionId != incoming.SessionId, "The old MAIN session was reused.");
            var renewed = fresh.CurrentFileRecipient() ?? throw new InvalidOperationException("Missing renewed file route.");
            attempt.Begin();
            Require(fresh.NegotiatedSuite == expected, "Reconnection did not bind the signed selection.");
            var final = await ClassicFileTransferSender.SendToRecipientAsync(fresh, renewed, attempt.Id, staged, null, ct,
                new FileSendSettings(131072, 0, false), attempt);
            var verified = await saved.Task.WaitAsync(ct);
            Require(offers == 2 && attempt.LastAccepted == 65536 && final.Bytes == interrupted.Length &&
                final.TransferId == attempt.Id && verified.FileHash == final.FileHash &&
                final.FileHash == Convert.ToHexStringLower(SHA256.HashData(interrupted)) &&
                (await File.ReadAllBytesAsync(delivered, ct)).SequenceEqual(interrupted),
                "Renewed MAIN did not deliver the remaining bytes with the original consent, offset and receipt.");
            Console.WriteLine("PASS native MAIN transport loss, DPAPI checkpoint, fresh signed session and file readback from 65536");
            var linked = caller.DeviceConnection(epoch, currentPeer) ?? throw new InvalidOperationException("Connected session missing.");
            var membership = left.Retirement(currentPeer.Id, currentPeer.Fingerprint);
            await caller.DisconnectDeviceAsync(epoch, currentPeer, linked, ct);
            await acceptedAgain.Completion.WaitAsync(ct);
            Require(!fresh.IsReady && !acceptedAgain.IsReady && caller.DeviceConnection(epoch, currentPeer) is null &&
                !membership.IsCancellationRequested && left.RequireEnrollment(host.DeviceId, host.ProtocolPublicKeyFingerprint) == currentPeer,
                "Disconnect did not drain the selected session or changed its pairing.");
            Console.WriteLine("PASS native per-device disconnect rejects stale confirmations and preserves enrollment");
            await caller.DisconnectControlSessionsAsync();
            await main.StopAsync();
        }
        finally { directory.Delete(true); }
    }
}
