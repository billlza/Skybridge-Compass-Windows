using Skybridge.WinClient.Services.FileTransfer;
using System.Net.Http;
using System.Diagnostics;
using System.Runtime.Versioning;
using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.Services;

/// <summary>Exactly one account-bound issued/listened or redeemed room per window.</summary>
[SupportedOSPlatform("windows10.0.19041")]
internal sealed class WindowsLiveConnectionCodes(
    WindowsDeviceWorkspace workspace, SettingsService settings, Func<CancellationToken, Task<AccountDeviceAuthentication?>> authenticate,
    string helperPath, string stateDirectory, WindowsWebRtcReceiveOptions receive, Action<string> copyCode,
    Func<string, string, CancellationToken, Task<WebRtcComparison>> compare) : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 128 * 1024 };
    private Operation? _current;
    private bool _disposed;
    internal event Action<object, string, bool>? Changed;
    internal event Action? PeerChanged;
    private sealed class Operation
    {
        internal readonly CancellationTokenSource Stop = new();
        internal string? IssuedCode;
        internal bool Waiting;
        internal RemoteControlIdentityStore? Identity;
        internal long IssuedAt;
        internal TimeSpan IssuedFor;
        internal TaskCompletionSource<CrossNetworkConnectionSnapshot>? Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal bool IsCurrent(object owner) { lock (_gate) return ReferenceEquals(owner, _current); }

    internal async Task<CrossNetworkConnectionSnapshot> StartAsync(CrossNetworkConnectionRequest request)
    {
        if (request.Action == CrossNetworkConnectionAction.CopyCode)
        {
            lock (_gate)
            {
                if (_current is not { IssuedCode: not null } issued || issued.IssuedCode != request.CurrentCode ||
                    issued.Ended.Task.IsCompleted || Stopwatch.GetElapsedTime(issued.IssuedAt) >= issued.IssuedFor)
                    throw new InvalidOperationException("This invitation has expired or has already been used.");
                copyCode(issued.IssuedCode);
                return new(DateTimeOffset.UtcNow, "Connection code copied", issued.IssuedCode, []);
            }
        }
        // Validate a scan locally before replacing any active room or acquiring admission.
        var invitation = request.Action == CrossNetworkConnectionAction.ScanQrCode
            ? CurrentPathQrInvitation.Parse(request.QrInput, CurrentPathSignalServerClient.DefaultBaseUrl,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) : null;
        Operation? old;
        var next = new Operation();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            old = _current;
            _current = next;
            _fileSession = null;
            old?.Stop.Cancel();
        }
        PeerChanged?.Invoke();
        Changed?.Invoke(next, "Preparing connection", true);
        var started = next.Started?.Task ?? throw new InvalidOperationException("Missing invitation state.");
        _ = RunAsync(next, old, request, invitation);
        var snapshot = await started.ConfigureAwait(false);
        if (!IsCurrent(next)) throw new OperationCanceledException("The connection request was replaced.");
        return snapshot;
    }

    private bool IsWaiting(Operation owner)
    {
        lock (_gate)
            return ReferenceEquals(owner, _current) && owner.Waiting && !owner.Stop.IsCancellationRequested &&
                Stopwatch.GetElapsedTime(owner.IssuedAt) < owner.IssuedFor;
    }

    private async Task RunAsync(Operation op, Operation? old, CrossNetworkConnectionRequest request,
        CurrentPathQrInvitation? invitation)
    {
        bool qrHost = request.Action == CrossNetworkConnectionAction.GenerateQrCode;
        bool hosting = qrHost || request.Action is CrossNetworkConnectionAction.GenerateCode or CrossNetworkConnectionAction.RegenerateCode;
        string role = hosting ? "initiator" : "responder";
        string stage = "account sign-in";
        void Enter(string next)
        {
            stage = next;
            WindowsRuntimeLog.Write(WindowsLogLevel.Info, "WebRTC", $"role={role} stage={next}");
        }
        try
        {
            if (old is not null) { await old.Ended.Task; old.Stop.Dispose(); }
            var token = op.Stop.Token;
            token.ThrowIfCancellationRequested();
            if (!File.Exists(helperPath)) throw new FileNotFoundException("The packaged SkyBridge WebRTC helper is missing.");
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(token);
            setup.CancelAfter(TimeSpan.FromSeconds(30));
            var auth = await authenticate(setup.Token) ?? throw new InvalidOperationException("Sign in before using a connection code.");
            var identity = await workspace.GetConnectionIdentityAsync(setup.Token).ConfigureAwait(false);
            var local = identity.PublicMaterial;
            var binding = new CurrentPathProtocolIdentityBinding(local.DeviceId, CurrentPathProtocolSigningAlgorithm.MLDsa65,
                local.ProtocolPublicKey, local.ProtocolPublicKeyFingerprint);
            var api = new CurrentPathSignalServerClient(_http, new CurrentPathSignalServerClientOptions(
                bearerTokenProvider: _ => Task.FromResult(auth.AccessToken), tenantIdProvider: _ => Task.FromResult(auth.TenantId),
                clientVersion: "1.0.2"));
            async Task<CurrentPathAdmissionLease> AdmitAsync(CancellationToken ct)
            {
                var challenge = await api.RequestAdmissionChallengeAsync(binding, ct).ConfigureAwait(false);
                if (challenge.TenantId != auth.TenantId || challenge.UserId != auth.Subject || challenge.ExpiresAt <= DateTimeOffset.UtcNow ||
                    challenge.ClientVersion != "1.0.2" || challenge.ProtocolVersion != CurrentPathSignalServerClient.DefaultProtocolVersion)
                    throw new InvalidDataException("The admission challenge does not belong to the current account and protocol.");
                var signature = identity.SignConnectionCodeChallenge(challenge, binding);
                return await api.CompleteAdmissionAsync(challenge, binding, signature, ct).ConfigureAwait(false);
            }
            Enter("device admission");
            var admission = await AdmitAsync(setup.Token).ConfigureAwait(false);
            Enter(hosting ? "invitation registration" : "invitation lookup");
            CurrentPathRoomOffer? lease = null;
            CurrentPathConnectionCodeLookup? lookup = null;
            var ttl = request.LeaseMode == CrossNetworkCodeLeaseMode.DayStable ? TimeSpan.FromHours(24) : TimeSpan.FromMinutes(10);
            long requestedAt = Stopwatch.GetTimestamp();
            if (qrHost)
                lease = await api.RegisterQrAsync(admission.Token, binding, local.DeviceName, setup.Token).ConfigureAwait(false);
            else if (hosting)
                lease = new(await api.RegisterConnectionCodeAsync(admission.Token, local.DeviceName, ttl, setup.Token).ConfigureAwait(false));
            else if (invitation is not null)
                lookup = await api.RedeemQrAsync(admission.Token, invitation, setup.Token).ConfigureAwait(false);
            else if (request.Action == CrossNetworkConnectionAction.ConnectWithCode)
                lookup = await api.LookupConnectionCodeAsync(admission.Token, CrossNetworkConnectionClient.NormalizeCodeInput(
                    request.CodeInput, CrossNetworkConnectionClient.DefaultCodeInputPolicy), setup.Token).ConfigureAwait(false);
            else
                throw new InvalidOperationException("Unsupported connection action.");
            var origin = lease?.SignalingServerOrigin ?? lookup!.SignalingServerOrigin;
            if (CurrentPathOriginPolicy.CanonicalOrigin(origin) != CurrentPathOriginPolicy.CanonicalOrigin(CurrentPathSignalServerClient.DefaultBaseUrl))
                throw new InvalidDataException("The code returned a signaling authority outside the configured product origin.");
            string room = lease?.SessionId ?? lookup!.SessionId;
            var wsPath = lease?.WsPath ?? lookup!.WsPath;
            CurrentPathWebSocketSignalingClient OpenSocket(string credential) => new(new CurrentPathWebSocketSignalingClientOptions(
                origin, wsPath, room, credential, local.DeviceId, clientVersion: "1.0.2", connectTimeout: TimeSpan.FromSeconds(8)));
            // The single-use TURN admission is shorter than the user-visible invitation. Redeem it
            // while it is fresh even if the invited person has not yet entered the code.
            Enter("relay admission");
            var turn = await api.FetchTurnAsync(local.DeviceId, lease?.TurnAdmissionToken ?? lookup!.TurnAdmissionToken, setup.Token).ConfigureAwait(false);
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (lease is not null)
            {
                if (lease.ExpiresIn <= 0 || (lease.Link is not null) != qrHost ||
                    (!qrHost && (lease.Code is not { } code || !new CrossNetworkConnectionClient().CanConnectWithCode(code) ||
                     CrossNetworkConnectionClient.NormalizeCodeInput(code, CrossNetworkConnectionClient.DefaultCodeInputPolicy) != code)))
                    throw new InvalidDataException("The server returned an invalid or expired invitation.");
                op.IssuedAt = requestedAt;
                op.IssuedFor = TimeSpan.FromSeconds(Math.Min(lease.ExpiresIn, ttl.TotalSeconds));
                var remaining = op.IssuedFor - Stopwatch.GetElapsedTime(requestedAt);
                if (remaining <= TimeSpan.Zero) throw new TimeoutException("The invitation expired before it could be displayed.");
                waiting.CancelAfter(remaining);
            }
            Enter("signaling bind");
            var signalingCredential = lease?.SessionToken ?? lookup!.SessionToken;
            await using var ws = OpenSocket(signalingCredential);
            await ws.ConnectAndBindAsync(setup.Token).ConfigureAwait(false);
            if (ws.BoundRole != (hosting ? "initiator" : "responder"))
                throw new InvalidDataException("The server did not bind the requested room role.");
            var localJoin = WindowsWebRtcPairing.JoinPayload(local, receiveJoinChallenge: !hosting);
            await ws.SendAsync(new(room, local.DeviceId, lookup?.InitiatorDeviceId, CurrentPathWebRtcSignalingMessageType.Join, localJoin,
                sentAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d), setup.Token).ConfigureAwait(false);

            Enter("peer identity and KEM keys");
            Candidate peer;
            if (lease is not null)
            {
                waiting.Token.ThrowIfCancellationRequested();
                // Present only the QR bitmap, never the room or media credentials.
                string? png = lease.Link is { } link ? Convert.ToBase64String(CurrentPathQrInvitation.Render(link)) : null;
                lock (_gate)
                {
                    waiting.Token.ThrowIfCancellationRequested();
                    op.IssuedCode = lease.Code;
                    op.Waiting = true;
                    Interlocked.Exchange(ref op.Started, null)?.TrySetResult(new(DateTimeOffset.UtcNow, "Waiting for a device", lease.Code, [],
                        GeneratedQrCodePngBase64: png) { IsCurrentInvitation = () => IsWaiting(op) });
                }
                peer = await WaitForPeerAsync(ws, room, local.DeviceId, identity, null, null, waiting.Token).ConfigureAwait(false);
                lock (_gate) { op.IssuedCode = null; op.Waiting = false; }
                lease = null;
                if (IsCurrent(op)) Changed?.Invoke(op, "Verifying the peer identity", true);
            }
            else
            {
                if (lookup!.InitiatorProtocolSigningAlgorithm != CurrentPathProtocolSigningAlgorithm.MLDsa65)
                    throw new InvalidDataException("The advertised device does not meet the ML-DSA identity policy.");
                peer = await WaitForPeerAsync(ws, room, local.DeviceId, identity, lookup.InitiatorDeviceId,
                    lookup.InitiatorProtocolPublicKeyFingerprint, setup.Token).ConfigureAwait(false);
                if (peer.Challenge is { } challenge)
                {
                    setup.Token.ThrowIfCancellationRequested();
                    var signature = identity.SignInstalledWebRtcJoin(room, peer.WireId, peer.Material, challenge);
                    localJoin = localJoin.WithJoinReceipt(signature);
                    await ws.SendAsync(new(room, local.DeviceId, peer.WireId, CurrentPathWebRtcSignalingMessageType.Join, localJoin),
                        setup.Token).ConfigureAwait(false);
                }
            }

            using var connecting = CancellationTokenSource.CreateLinkedTokenSource(token);
            connecting.CancelAfter(TimeSpan.FromSeconds(30));
            var sessionToken = hosting ? connecting.Token : setup.Token;
            var remoteId = peer.WireId;
            var paired = peer.Material;
            WindowsRuntimeLog.Write(WindowsLogLevel.Info, "WebRTC", $"role={role} admission={peer.Source} mlkem={paired.MlKem768PublicKey.Length != 0} q={paired.HasQPeriaptKey}");
            var fingerprint = paired.ProtocolPublicKeyFingerprint;
            var remoteCaps = new PeerCapabilities(CorePeerPlatform.Unknown, false, false, false, true, false, false);
            var path = NetworkPath.CrossNatPath();
            var selected = await new CoreBridge().SelectTransportAsync(PeerCapabilities.Windows(), remoteCaps, path).ConfigureAwait(false);
            var adapter = new WindowsTransportAdapterRequest(
                new(CoreDiscoveryServiceKind.Unknown, remoteId, paired.DeviceName, CorePeerPlatform.Unknown, "", fingerprint,
                    "webrtc", CurrentPathSignalServerClient.DefaultProtocolVersion, remoteCaps),
                new(remoteId, paired.DeviceName, "", fingerprint, paired.ProtocolPublicKey.ToArray(), true, "signaling-candidate-pending-signed-handshake"),
                selected.Kind, selected.AuditCode, selected.RelayRequired, selected.RelayAllowed, PeerCapabilities.Windows(), remoteCaps, path);
            var directory = Path.Combine(stateDirectory, "webrtc", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            CurrentPathWebSocketSignalingClient? renewed = null;
            try
            {
                var signaling = ws;
                if (!turn.Covers(TimeSpan.FromSeconds(30)))
                {
                    Enter("renewing the original device's relay lease");
                    var activeAccount = await authenticate(sessionToken).ConfigureAwait(false);
                    if (activeAccount == null || activeAccount.Subject != auth.Subject || activeAccount.TenantId != auth.TenantId)
                        throw new InvalidDataException("The inviting account changed while awaiting the device.");
                    auth = activeAccount;
                    var fresh = await AdmitAsync(sessionToken).ConfigureAwait(false);
                    var rotation = await api.RefreshSessionAsync(fresh.Token, room, role, wsPath, sessionToken).ConfigureAwait(false);
                    // Refresh deliberately retires the old socket. Bind its successor to the same room and role
                    // before starting an offer, and hand it only previously checked events from this peer.
                    renewed = OpenSocket(rotation.SessionToken);
                    await renewed.ConnectAndBindAsync(sessionToken).ConfigureAwait(false);
                    if (renewed.BoundRole != role) throw new InvalidDataException("The renewed signaling role changed.");
                    turn = await api.FetchTurnAsync(local.DeviceId, rotation.TurnToken, sessionToken).ConfigureAwait(false);
                    signaling = renewed;
                    signalingCredential = rotation.SessionToken;
                }
                if (!turn.Covers(TimeSpan.FromSeconds(30)))
                    throw new InvalidDataException("The relay lease cannot cover connection setup.");
                signaling.HandoffReceived(peer.Early);
                await using var route = new CurrentPathWebSocketSignalingClient.BoundPeer(signaling, room, local.DeviceId, remoteId);
                Enter("starting the data channel");
                var connector = new CurrentPathWebRtcProductControlSessionConnector(
                    new WebRtcHelperLaunchClient(new(helperPath, directory, iceServersCsv: "stun:stun.l.google.com:19302",
                        launchTimeout: TimeSpan.FromSeconds(30), iceCredentialsJson: turn.IceConfiguration)), signaling,
                    new CurrentPathWebRtcHelperSignalingBridge(localJoin, Enter, publishedAnswererBinding: hosting ? null : ws.BoundClientId) { BoundPeer = route },
                    new(room, local.DeviceId, remoteId, fingerprint, CurrentPathProtocolSigningAlgorithm.MLDsa65,
                        TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30)));
                await using var transport = new WebRtcProductControlTransportProvider(connector, new(!hosting, 0, 15_000, useProductFraming: true));
                // Setup remains cancellable. After authentication the retired helper must
                // stay alive just long enough for the remote end to close its channel.
                using var planeLifetime = new CancellationTokenSource();
                using var setupLink = sessionToken.Register(planeLifetime.Cancel);
                var context = await transport.PrepareAsync(adapter, planeLifetime.Token).ConfigureAwait(false);
                var store = new WebRtcProductSecureSessionStore();
                using var crypto = hosting ? identity.CreateWebRtcInitiator(paired, peer.RoomIdentity) : identity.CreateCryptoProvider();
                var handshake = new WebRtcProductHandshakeDriver(crypto, store, new(TimeSpan.FromSeconds(15)));
                Enter("PQC handshake");
                var established = hosting ? await handshake.StartInitiatorAsync(context, sessionToken).ConfigureAwait(false)
                    : await handshake.StartResponderAsync(context, sessionToken).ConfigureAwait(false);
                try
                {
                    sessionToken.ThrowIfCancellationRequested();
                    setupLink.Dispose();
                    (hosting ? connecting : setup).CancelAfter(Timeout.InfiniteTimeSpan);
                    using var trust = new RemoteControlIdentityStore.WebRtcReview(identity, remoteId, fingerprint, op.Stop.Cancel);
                    using var keys = store.RequireEstablishedKeys(established, out var establishedSuite);
                    void CommitFile(Action commit)
                    {
                        lock (_gate)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!ReferenceEquals(_current, op)) throw new OperationCanceledException(token);
                            trust.RequireCurrent();
                            commit();
                        }
                    }
                    var policy = new WebRtcPairingPolicy(trust.Compared, trust.PreviouslyTrusted, compare,
                        (verifiedPeer, ct) => CommitFile(() => trust.Remember(verifiedPeer, ct)));
                    await using var secure = new WindowsWebRtcFileSession(established, keys, local, paired, policy, establishedSuite, localJoin, settings, receive, CommitFile,
                        peer.RoomIdentity, ct => api.FetchDesktopMediaAsync(room, role, signalingCredential, ct));
                    using var running = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var lifetime = secure.RunAsync(running.Token);
                    try
                    {
                        Enter("six-digit confirmation");
                        var comparison = Task.WhenAny(secure.PairingApproved, lifetime);
                        var beforeApproval = await route.WatchAsync(comparison, token).ConfigureAwait(false);
                        if (beforeApproval == CurrentPathWebSocketSignalingClient.WatchResult.PeerLeft)
                            throw new EndOfStreamException("The peer left during six-digit comparison.");
                        if (await comparison.WaitAsync(token).ConfigureAwait(false) == lifetime)
                        {
                            await lifetime.ConfigureAwait(false);
                            throw new IOException("The authenticated control channel ended before six-digit comparison.");
                        }
                        var admitted = await secure.PairingApproved.WaitAsync(token).ConfigureAwait(false);
                        lock (_gate)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!ReferenceEquals(_current, op)) throw new OperationCanceledException(token);
                            trust.RequireCurrent();
                            op.Identity = identity;
                            _fileSession = secure;
                        }
                        PeerChanged?.Invoke();
                        workspace.RecentDevices.Observe(auth.AudioAuthorization, admitted.DeviceId, admitted.ProtocolPublicKeyFingerprint, admitted.DeviceName, lifetime);
                        var status = $"Connected to {admitted.DeviceName} · WebRTC";
                        Interlocked.Exchange(ref op.Started, null)?.TrySetResult(new(DateTimeOffset.UtcNow, status, null, []));
                        Changed?.Invoke(op, status, true);
                        Enter("file transfer");
                        var outcome = await route.WatchAsync(lifetime, token, pairingApproved: true).ConfigureAwait(false);
                        if (outcome == CurrentPathWebSocketSignalingClient.WatchResult.PeerLeft)
                        {
                            lock (_gate) { if (ReferenceEquals(_current, op)) _fileSession = null; }
                            if (IsCurrent(op)) Changed?.Invoke(op, "The remote device disconnected.", true);
                            return;
                        }
                        if (outcome == CurrentPathWebSocketSignalingClient.WatchResult.Unavailable)
                            WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "WebRTC", "Signaling closed. Peer liveness now depends on the authenticated channel.");
                        await lifetime.ConfigureAwait(false);
                    }
                    finally
                    {
                        running.Cancel();
                        if (token.IsCancellationRequested)
                        {
                            var departure = await route.LeaveAsync(() => established.ControlPlane.IsConnected).ConfigureAwait(false);
                            WindowsRuntimeLog.Write(WindowsLogLevel.Info, "WebRTC", $"Directed departure result={departure}");
                        }
                        try { await lifetime.ConfigureAwait(false); } catch (OperationCanceledException) when (running.IsCancellationRequested) { }
                    }
                }
                finally
                {
                    lock (_gate) { if (ReferenceEquals(_current, op)) _fileSession = null; }
                    PeerChanged?.Invoke();
                    store.Clear(established);
                }
            }
            finally
            {
                try { if (renewed != null) await renewed.DisposeAsync().ConfigureAwait(false); }
                finally { Directory.Delete(directory, recursive: true); }
            }
        }
        catch (OperationCanceledException) when (op.Stop.IsCancellationRequested) { Interlocked.Exchange(ref op.Started, null)?.TrySetCanceled(); }
        catch (Exception error)
        {
            string detail = error is OperationCanceledException or TimeoutException ? "Timed out." : SafeFailure(error);
            string status = $"Connection stopped at {stage}. {detail}";
            WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "WebRTC", $"role={role} {status} check={ControlFailureClass(error)}");
            Interlocked.Exchange(ref op.Started, null)?.TrySetException(new IOException(status, error));
            if (IsCurrent(op)) Changed?.Invoke(op, status, true);
        }
        finally
        {
            lock (_gate) { op.IssuedCode = null; op.Waiting = false; }
            op.Ended.TrySetResult();
        }
    }

    // Only fixed stage labels leave this boundary. Runtime exceptions can contain
    // untrusted JSON, device identifiers or wire bytes and must not enter the log.
    internal static string ControlFailureClass(Exception error) => error switch
    {
        WebRtcProductHandshakeDriverException handshake => handshake.DiagnosticClass,
        InvalidDataException data => data.Message switch
        {
            "Remote-control identity must be a stable device ID, not an endpoint alias." => "device-id-syntax",
            "A current authenticated peer is required." => "session-owner",
            "Heartbeat has no sender." => "heartbeat-sender-absent",
            "Heartbeat sender does not match the paired session." => "heartbeat-sender-binding",
            "AppMessage must contain exactly one object discriminator." => "identity-envelope",
            "Authenticated AppMessage identity does not match the expected peer." => "identity-fields",
            "AppMessage identity key arrays cannot contain null values." => "identity-null-key",
            "AppMessage protocol public key conflicts with the paired identity." => "identity-signing-key",
            "The peer did not publish its existing ML-KEM-768 identity material." => "identity-required-kem",
            "The peer published invalid service capabilities." => "identity-services",
            "Invalid number of peer KEM keys." => "identity-kem-count",
            "The peer has missing or conflicting ML-KEM public keys." => "identity-kem-aliases",
            "The authenticated identity changed." => "identity-signer-binding",
            "The authenticated ML-KEM key differs from admission." => "identity-mlkem-binding",
            "The authenticated identity omitted the admitted Q-Periapt key." => "identity-q-omitted",
            "The authenticated Q-Periapt key differs from admission." => "identity-q-binding",
            "The pairing identity changed within this secure session." => "identity-in-session-replacement",
            "This device must support comparing the six digits." => "sas-capability",
            "The pairing decision does not match the current signed handshake." => "sas-transcript",
            "The peer changed its pairing decision." => "sas-vote-changed",
            _ => "invalid-data"
        },
        System.Text.Json.JsonException => "control-json-shape",
        KeyNotFoundException => "control-field-absent",
        WebRtcAppSecureEnvelopeException => "secure-envelope",
        WebRtcAppSecureReplayException => "secure-replay",
        UnauthorizedAccessException access => AccessFailureClass(access),
        WebRtcPairingDeclinedException => "comparison-declined",
        EndOfStreamException => "control-stream-closed",
        IOException { Message: "The remote authenticated heartbeat timed out." } => "peer-heartbeat-expired",
        IOException { Message: "The paired device disconnected." } => "peer-departure",
        IOException { Message: "The framed DataChannel is closed." } => "data-channel-closed",
        TimeoutException or OperationCanceledException => "deadline",
        _ => "connection"
    };

    private static string AccessFailureClass(UnauthorizedAccessException error)
    {
        string category = "session-access";
        foreach (var frame in new System.Diagnostics.StackTrace(error, false).GetFrames())
        {
            var method = frame.GetMethod();
            var type = method?.DeclaringType;
            if (type?.IsNested == true) type = type.DeclaringType;
            if (type == typeof(WebRtcArtifactFileWriter))
                return method?.Name switch
                {
                    "PublishCompletedFile" => "signal-publication-access",
                    "AssertNoWindowsReparsePoint" or "AssertNoWindowsReparsePointAncestors" => "signal-attributes-access",
                    "DeleteTempAfterFailure" => "signal-cleanup-access",
                    _ when category == "session-directory-access" => "signal-directory-access",
                    _ => "signal-write-access"
                };
            if (type == typeof(WebRtcSignalDocument)) return "signal-read-access";
            if (type == typeof(Directory)) category = "session-directory-access";
            else if (type == typeof(File) && category == "session-access") category = "file-access";
        }
        return category;
    }

    private static string SafeFailure(Exception error) => error switch
    {
        CurrentPathSignalServerException server => $"Connection service returned HTTP {(int)server.StatusCode} ({server.KnownReason ?? "request rejected"}).",
        CurrentPathWebSocketSignalingException signal => $"Signaling failed ({signal.FailureClass}).",
        WebRtcHelperExitedException helper => helper.Message,
        InvalidDataException { Message: CurrentPathWebRtcHelperSignalingBridge.ChangedDescription or CurrentPathWebRtcHelperSignalingBridge.OppositeDescription } negotiation => negotiation.Message,
        WebRtcPairingDeclinedException => "Pairing declined. Compare the six digits on both devices to try again.",
        TimeoutException => "The invitation or connection timed out.",
        _ => $"Unable to establish this connection ({error.GetType().Name})."
    };

    private WindowsWebRtcFileSession? _fileSession;
    internal WindowsWebRtcFileRecipient? DesktopPeer
    {
        get
        {
            lock (_gate)
                return _current is { Stop.IsCancellationRequested: false } && _fileSession is { HasDesktopPeer: true } live
                    ? live.Recipient : null;
        }
    }

    internal WebRtcDesktopLink OpenDesktop(WindowsWebRtcFileRecipient selected)
    {
        lock (_gate)
        {
            var owner = _current;
            var session = _fileSession;
            if (owner is null || session is null || DesktopPeer != selected)
                throw new InvalidOperationException("The WebRTC room changed before the desktop was selected.");
            var token = owner.Stop.Token;
            var identity = owner.Identity ?? throw new InvalidOperationException("No verified desktop identity is active.");
            void RequireCurrent()
            {
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (_disposed || !ReferenceEquals(owner, _current) || !ReferenceEquals(session, _fileSession))
                        throw new InvalidOperationException("The paired WebRTC desktop is no longer current.");
                }
                identity.RequireCurrentMode();
                var pinned = identity.FindWebRtcIdentity(selected.DeviceId, selected.SignerFingerprint);
                if (pinned.Compared is null && pinned.PreviouslyTrusted is null)
                    throw new InvalidOperationException("This desktop is no longer a remembered WebRTC peer.");
            }
            return session.OpenDesktop(selected, RequireCurrent);
        }
    }

    internal WindowsWebRtcFileRecipient? DirectorySource
    {
        get { lock (_gate) return _fileSession is { SharesMacDirectory: true } source ? source.Recipient : null; }
    }

    internal async Task<MacCloudDirectoryReply> ReadMacDirectoryAsync(WindowsWebRtcFileRecipient source)
    {
        WindowsWebRtcFileSession session;
        CancellationToken token;
        lock (_gate)
        {
            if (_current is null || _fileSession is not { SharesMacDirectory: true } current || current.Recipient != source)
                throw new InvalidOperationException("The remembered Mac is no longer connected.");
            session = current;
            token = _current.Stop.Token;
        }
        void Check()
        {
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_fileSession, session)) throw new OperationCanceledException(token);
            }
        }
        return await session.ReadMacDirectoryAsync(Check, token).ConfigureAwait(false);
    }

    internal WindowsWebRtcFileRecipient? FileRecipient
    {
        get
        {
            lock (_gate)
                return _current is { Stop.IsCancellationRequested: false } && _fileSession is { HasFilePeer: true } session
                    ? session.Recipient : null;
        }
    }
    internal Task<ClassicFileTransferResult> SendFileAsync(WindowsWebRtcFileRecipient recipient, string id, string path,
        IProgress<ClassicFileTransferProgress>? progress, CancellationToken token, FileSendSettings? settings = null)
    {
        lock (_gate)
        {
            var session = _fileSession;
            if (session is null || FileRecipient != recipient) throw new InvalidOperationException("The selected WebRTC session ended.");
            return session.SendFileAsync(id, path, progress, token, settings);
        }
    }

    private sealed record Candidate(string WireId, RemoteControlPairingMaterial Material, IReadOnlyList<CurrentPathSignalingInboundMessage> Early,
        string Source, CurrentPathWebRtcSignalingPayload? Challenge, WebRtcRoomIdentity? RoomIdentity);

    private static async Task<Candidate> WaitForPeerAsync(CurrentPathWebSocketSignalingClient socket, string room,
        string localId, RemoteControlIdentityStore identity, string? expectedId, string? expectedFingerprint, CancellationToken token)
    {
        var early = new List<CurrentPathSignalingInboundMessage>();
        while (true)
        {
            var inbound = await socket.ReceiveNextAsync(token).ConfigureAwait(false);
            if (inbound.Envelope is not { } join || join.SessionId != room || join.From == localId ||
                (join.To is not null && join.To != localId) || (expectedId != null && join.From != expectedId)) continue;
            if (join.Type != CurrentPathWebRtcSignalingMessageType.Join)
            {
                if (join.Type == CurrentPathWebRtcSignalingMessageType.Leave && expectedId != null)
                    throw new IOException("The invited device disconnected.");
                if (join.Type is CurrentPathWebRtcSignalingMessageType.Offer or CurrentPathWebRtcSignalingMessageType.Answer or CurrentPathWebRtcSignalingMessageType.IceCandidate)
                {
                    if (early.Count >= 32) throw new InvalidDataException("Too many signaling messages preceded the peer identity.");
                    early.Add(inbound);
                }
                continue;
            }
            var payload = join.Payload;
            if (payload?.JoinReceiptSignature is not null || (payload?.JoinReceiptNonce is not null && expectedId is null))
                throw new InvalidDataException("Unexpected JOIN receipt for this signaling role.");
            var fp = payload?.ProtocolPublicKeyFingerprint;
            if (fp != null && expectedFingerprint != null && fp != expectedFingerprint)
                throw new InvalidDataException("The joining signer conflicts with the redeemed code.");
            var known = identity.FindWebRtcIdentity(join.From, expectedFingerprint ?? fp);
            var pinned = known.Compared ?? known.PreviouslyTrusted;
            RemoteControlPairingMaterial material;
            WebRtcRoomIdentity? currentJoin = null;
            string source;
            if (payload?.ProtocolSigningAlgorithm == null && fp == null && payload?.ProtocolPublicKeyBytes == null)
            {
                if (pinned == null || pinned.IsProtocolIdentityOnly || expectedId is not null) continue;
                material = pinned;
                source = "remembered";
            }
            else
            {
                if (payload?.ProtocolSigningAlgorithm != "ML-DSA-65" || fp == null || payload.ProtocolPublicKeyBytes == null ||
                    payload.KemPublicKeys == null) throw new InvalidDataException("The joining signer or its PQC keys are incomplete.");
                currentJoin = new WebRtcRoomIdentity(join.From, pinned?.DeviceName ?? join.From, payload);
                var received = currentJoin.Material;
                if (received.ProtocolPublicKeyFingerprint != fp || (pinned != null &&
                    !pinned.HasSameAuthority(received) && !pinned.CanAddKemMaterial(received)))
                    throw new InvalidDataException("The joining keys conflict with the pinned device.");
                material = received;
                source = "join";
            }
            return new(join.From, material, early.Where(m => m.Envelope?.From == join.From).ToArray(), source,
                payload?.JoinReceiptNonce is not null ? payload : null, currentJoin);
        }
    }

    internal async Task StopAsync()
    {
        Operation? previous;
        lock (_gate) { previous = _current; _current = null; _fileSession = null; previous?.Stop.Cancel(); }
        PeerChanged?.Invoke();
        if (previous is not null) { await previous.Ended.Task.ConfigureAwait(false); previous.Stop.Dispose(); }
    }
    public async ValueTask DisposeAsync()
    {
        lock (_gate) _disposed = true;
        await StopAsync().ConfigureAwait(false);
        _http.Dispose();
    }
}
