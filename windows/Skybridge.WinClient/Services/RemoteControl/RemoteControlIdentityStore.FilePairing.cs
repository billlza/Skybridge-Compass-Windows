using System.Collections.Immutable;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Skybridge.WinClient.Services.RemoteControl;

public sealed partial class RemoteControlIdentityStore
{
    // An approved signer and a freshly negotiated KEM are separate facts. Only
    // the selected, signed suite may appear in this connection's MessageA.
    internal sealed record PairedHandshakePlan(RemoteControlPairingMaterial Peer, ushort SuiteWireId);

    // Discovery identifies a candidate and a route. Only the two signed decisions
    // authorize the initial signer. Later connections fetch fresh signed KEM material.
    internal async Task<PairedHandshakePlan> PrepareLanFilePeerAsync(string deviceId, string fingerprint, DiscoveryPeerEndpoint route,
        Func<string, string, CancellationToken, Task<bool>>? compare, Action requireCurrent, CancellationToken token)
    {
        RequireCurrentMode();
        if (route.Service != SkyBridgeProtocolConstants.TcpControlDnsSdService || route.Provenance != "resolved-dns-sd-endpoint" ||
            route.Port == 0 || string.IsNullOrWhiteSpace(route.HostName)) throw new InvalidDataException("Select a resolved local file device.");
        var id = RemoteControlHandshakeBinding.CanonicalDeviceId(deviceId);
        RemoteControlPairingMaterial? peer;
        string? authProfile;
        lock (_gate)
        {
            ThrowIfDisposed(); requireCurrent(); token.ThrowIfCancellationRequested();
            CheckKnownSigner(id, fingerprint);
            peer = _trusted.SingleOrDefault(p => p.DeviceId == id) ?? _filePaired.SingleOrDefault(p => p.DeviceId == id);
            if (peer != null && !peer.IsProtocolIdentityOnly) return new(peer, ExistingInitiatorSuite(peer));
            authProfile = _qSession?.AuthProfile;
        }
        if (peer is null)
        {
            if (compare is null) throw new UnauthorizedAccessException("Automatic connections cannot pair a new device.");
            using var transaction = CancellationTokenSource.CreateLinkedTokenSource(token);
            transaction.CancelAfter(TimeSpan.FromMinutes(5));
            peer = await PairSignerAsync(deviceId, fingerprint, route, compare, requireCurrent, transaction.Token).ConfigureAwait(false);
        }
        requireCurrent(); token.ThrowIfCancellationRequested();
        return await RefreshSignedKeysAsync(deviceId, fingerprint, peer, authProfile, null,
            (message, ct) => ExchangeBootstrapAsync(route, message, TimeSpan.FromSeconds(15), ct), requireCurrent, token).ConfigureAwait(false);
    }

    // An inbound PIB transaction can remember a full desktop signer without
    // installing a KEM. Only MAIN can supply the matching, signed SKR-3
    // inventory. A file or WebRTC comparison is never a desktop approval.
    internal async Task<WebRtcProductPqcHandshakeCryptoProvider> PrepareTrustedInitiatorAsync(
        string deviceId, string fingerprint, DiscoveryPeerEndpoint? main, CancellationToken token)
    {
        var id = RemoteControlHandshakeBinding.CanonicalDeviceId(deviceId);
        RemoteControlPairingMaterial RequireFullApproval()
        {
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                ThrowIfDisposed();
                RequireCurrentMode();
                CheckKnownSigner(id, fingerprint);
                return _trusted.SingleOrDefault(p => p.DeviceId == id && p.ProtocolPublicKeyFingerprint == fingerprint)
                    ?? throw new InvalidOperationException("The selected device is not paired for remote desktop control.");
            }
        }
        var peer = RequireFullApproval();
        string? profile;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (!peer.IsProtocolIdentityOnly) return CreateInitiatorCryptoProvider(id, fingerprint);
            profile = _qSession?.AuthProfile;
        }
        if (main is null || main.Service != SkyBridgeProtocolConstants.TcpControlDnsSdService ||
            main.Provenance != "resolved-dns-sd-endpoint" || main.Port == 0 || string.IsNullOrWhiteSpace(main.HostName))
            throw new InvalidDataException("Resolve this device's MAIN endpoint before requesting a desktop.");
        var plan = await RefreshSignedKeysAsync(deviceId, fingerprint, peer, profile, null,
            (message, ct) => ExchangeBootstrapAsync(main, message, TimeSpan.FromSeconds(15), ct),
            () => RequireFullApproval(), token).ConfigureAwait(false);
        lock (_gate)
        {
            if (!RequireFullApproval().HasSameProtocolIdentity(plan.Peer))
                throw new InvalidOperationException("Desktop approval changed during the signed key refresh.");
            return CreateInitiator(plan.Peer, plan.SuiteWireId);
        }
    }

    internal RemoteControlPairingMaterial RequirePairedCablePeer(string deviceId, string fingerprint)
    {
        var id = RemoteControlHandshakeBinding.CanonicalDeviceId(deviceId);
        lock (_gate)
        {
            ThrowIfDisposed();
            CheckKnownSigner(id, fingerprint);
            if (id == PublicMaterial.DeviceId) throw new InvalidDataException("The local device cannot be its own USB peer.");
            return _trusted.Concat(_filePaired).FirstOrDefault(p => p.DeviceId == id && p.ProtocolPublicKeyFingerprint == fingerprint)
                ?? throw new InvalidOperationException("Pair this device for local file transfer before using the cable.");
        }
    }

    internal Task<PairedHandshakePlan> PrepareUsbPeerAsync(string deviceId, string fingerprint, NativeUsbCable cable,
        Action requireCurrent, CancellationToken token)
    {
        requireCurrent(); token.ThrowIfCancellationRequested();
        var peer = RequirePairedCablePeer(deviceId, fingerprint);
        string? profile;
        lock (_gate) { ThrowIfDisposed(); profile = _qSession?.AuthProfile; }
        return RefreshSignedKeysAsync(deviceId, fingerprint, peer, profile, cable.EndpointDigest,
            async (message, ct) => await cable.ExchangeAsync(message, ct).ConfigureAwait(false), requireCurrent, token);
    }

    private async Task<PairedHandshakePlan> RefreshSignedKeysAsync(string deviceId, string fingerprint,
        RemoteControlPairingMaterial peer, string? authProfile, string? endpointDigest,
        Func<byte[],CancellationToken,Task<ReadOnlyMemory<byte>>> exchange, Action requireCurrent, CancellationToken token)
    {
        var id = RemoteControlHandshakeBinding.CanonicalDeviceId(deviceId);
        RequireCurrentMode();
        var requested = PublicMaterial.ExportKemKeys().Select(key => (int)key.Suite).ToImmutableArray();
        var refresh = new LanKemRefreshRequest(PublicMaterial.DeviceId, deviceId, requested, SignedLanKemRefreshCanonical.PolicyHash(3),
            Nonce(), Now(), Version: 3, RequesterProtocolIdentityFingerprint: PublicMaterial.ProtocolPublicKeyFingerprint,
            TargetProtocolIdentityFingerprint: fingerprint, BonjourEndpointDigest: endpointDigest, Platform: "windows", OsVersion: QPeriaptPeerPlatform.WindowsAppVersion(Environment.OSVersion.Version), QPeriaptAuthProfile: authProfile);
        var wire = await exchange(SignedLanKemRefreshWire.EncodeRequest(refresh), token).ConfigureAwait(false);
        var response = SignedLanKemRefreshWire.DecodeResponse(wire.Span);
        SignedLanKemRefreshCanonical.RequireResponseBindings(refresh, response, fingerprint, Wall());
        if (RemoteControlHandshakeBinding.CanonicalDeviceId(response.DeviceId) != id ||
            (!response.Aliases.IsDefault && response.Aliases.Any(alias => RemoteControlHandshakeBinding.CanonicalDeviceId(alias) != id)) ||
            response.ProtocolSigningAlgorithm != peer.ProtocolSigningAlgorithm || !response.ProtocolIdentityPublicKey.AsSpan().SequenceEqual(peer.ProtocolPublicKey.Span))
            throw new InvalidDataException("The signed KEM refresh changed the paired identity.");
        VerifyPibSignature(response.ProtocolIdentityPublicKey, SignedLanKemRefreshCanonical.ResponsePreimage(response), response.Signature);
        requireCurrent(); token.ThrowIfCancellationRequested();
        var ml = response.KemPublicKeys.SingleOrDefault(k => k.SuiteWireId == 0x0101);
        var q = response.KemPublicKeys.SingleOrDefault(k => k.SuiteWireId == 0x0012);
        RequireCurrentMode();
        var hybrid = response.KemPublicKeys.SingleOrDefault(k => k.SuiteWireId == WebRtcProductHandshakeCodec.SuiteXWingMldsa65);
        if (q == null && hybrid == null && ml == null) throw new InvalidDataException("The signed response contains no compatible PQC key.");
        var material = RemoteControlPairingMaterial.CreatePolicyBound(id, peer.DeviceName, peer.ProtocolPublicKey.Span,
            ml?.PublicKey.ToArray() ?? [], q?.PublicKey.ToArray() ?? [], hybrid?.PublicKey.ToArray() ?? []);
        // Network keys are session inputs, never a new identity, controller or file grant.
        lock (_gate)
        {
            ThrowIfDisposed(); CheckKnownSigner(id, fingerprint);
            if (!_trusted.Concat(_filePaired).Any(p => p.HasSameProtocolIdentity(material)))
                throw new InvalidDataException("The paired signing identity changed during KEM refresh.");
        }
        // RequireResponseBindings already checked the entire signed SKR-3
        // intersection, including the Q profile. 0x0102 uses a different KDF
        // and is not an alias for the approved 0x0101 wire suite.
        var selected = SignedLanKemRefreshCanonical.Intersection(requested, response.PermittedSuiteWireIds ??
            throw new InvalidDataException("Missing signed responder suite inventory."),
            authProfile, response.QPeriaptAuthProfile);
        return new(material, checked((ushort)selected[0]));
    }

    private async Task<RemoteControlPairingMaterial> PairSignerAsync(string deviceId, string fingerprint, DiscoveryPeerEndpoint route,
        Func<string, string, CancellationToken, Task<bool>> compare, Action requireCurrent, CancellationToken token)
    {
        var request = new LanPibRequest(3, Guid.NewGuid().ToString("D"), PublicMaterial.DeviceId, deviceId, ["ML-DSA-65"],
            PublicMaterial.ProtocolSigningAlgorithm, PublicMaterial.ProtocolPublicKey.ToArray().ToImmutableArray(),
            PublicMaterial.ProtocolPublicKeyFingerprint, [], Nonce(), Now());
        request = request with { RequesterSignature = SignLanBootstrap(LanPibCanonical.RequestPreimage(request)) };
        var wire = await ExchangeBootstrapAsync(route, LanPibWire.EncodeRequest(request), TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
        var candidate = LanPibWire.DecodeCandidate(wire.Span);
        LanPibValidation.RequireCandidateBindings(request, candidate, fingerprint, Wall());
        var id = RemoteControlHandshakeBinding.CanonicalDeviceId(deviceId);
        if (candidate.ProtocolSigningAlgorithm != "ML-DSA-65" || RemoteControlHandshakeBinding.CanonicalDeviceId(candidate.DeviceId) != id)
            throw new InvalidDataException("The pairing candidate changed the selected device.");
        VerifyPibSignature(candidate.ProtocolIdentityPublicKey, LanPibCanonical.CandidatePreimage(candidate), candidate.Signature);
        var identity = RemoteControlPairingMaterial.CreateProtocolIdentity(id, candidate.DeviceName ?? candidate.DeviceId, candidate.ProtocolIdentityPublicKey.AsSpan());
        requireCurrent(); token.ThrowIfCancellationRequested();
        if (!await compare(identity.DeviceName, LanPibCanonical.SasCode(request, candidate), token).ConfigureAwait(false))
            throw new IOException("Pairing declined. The six digits must match on both devices.");
        requireCurrent(); token.ThrowIfCancellationRequested();
        var now = Now();
        var confirm = new LanPibConfirm(3, request.TransactionId, request.RequesterDeviceId, candidate.DeviceId,
            request.RequesterProtocolIdentityFingerprint, fingerprint, request.Nonce, LanPibCanonical.RequestHash(request),
            LanPibCanonical.CandidateHash(candidate), LanPibCanonical.SasTranscriptHash(request, candidate), Nonce(), now,
            Math.Min(now + 180, candidate.ExpiresAt), []);
        confirm = confirm with { RequesterSignature = SignLanBootstrap(LanPibCanonical.ConfirmPreimage(confirm)) };
        LanPibValidation.RequireConfirmBindings(request, candidate, confirm, Wall());
        var ackWire = await ExchangeBootstrapAsync(route, LanPibWire.EncodeConfirm(confirm), TimeSpan.FromSeconds(180), token).ConfigureAwait(false);
        var ack = LanPibWire.DecodeFinalAck(ackWire.Span);
        void AdmitCommit()
        {
            token.ThrowIfCancellationRequested(); requireCurrent();
            LanPibValidation.RequireFinalAckBindings(request, candidate, confirm, ack, Wall());
        }
        AdmitCommit();
        VerifyPibSignature(candidate.ProtocolIdentityPublicKey, LanPibCanonical.FinalAckPreimage(ack), ack.ResponderSignature);
        RememberLanFilePeer(identity, AdmitCommit, token);
        return identity;
    }

    private static double Now() => LanProductControlMessages.Timestamp(DateTimeOffset.UtcNow);
    private static long Wall() => LanPibCanonical.Milliseconds(Now());
    private static ImmutableArray<byte> Nonce() => RandomNumberGenerator.GetBytes(24).ToImmutableArray();

    private static async Task<ReadOnlyMemory<byte>> ExchangeBootstrapAsync(DiscoveryPeerEndpoint route, byte[] message, TimeSpan timeout, CancellationToken token)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        waiting.CancelAfter(timeout);
        using var client = new TcpClient();
        try
        {
            using var connecting = CancellationTokenSource.CreateLinkedTokenSource(waiting.Token);
            connecting.CancelAfter(TimeSpan.FromSeconds(8));
            await client.ConnectAsync(route.HostName, route.Port, connecting.Token).ConfigureAwait(false);
            await using var wire = new TcpProductControlTransport(client, LanBootstrapWire.MaximumBytes, LanBootstrapWire.MaximumBytes);
            await wire.SendAsync(message, waiting.Token).ConfigureAwait(false);
            var response = await wire.ReadAsync(waiting.Token).ConfigureAwait(false);
            if (LanBootstrapWire.ReadDiscriminator(response.Span) is "protocolIdentityBindingFailure" or "kemRefreshFailure")
                throw new IOException("The device declined or could not verify pairing.");
            return response;
        }
        catch (OperationCanceledException e) when (!token.IsCancellationRequested) { throw new TimeoutException("The LAN pairing operation timed out.", e); }
    }
}
