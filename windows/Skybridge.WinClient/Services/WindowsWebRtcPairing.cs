using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.Services;

internal sealed class WebRtcPairingDeclinedException() : IOException("The six digits were not confirmed on both devices.");

internal enum WebRtcComparison { Reject, AllowOnce, Remember }
internal sealed record WebRtcPairingPolicy(bool Remembered, bool LegacyTrusted,
    Func<string, string, CancellationToken, Task<WebRtcComparison>> Compare,
    Action<RemoteControlPairingMaterial, CancellationToken> Remember);

// A room's JOIN is a provisional offer. Its exact KEM inventory must be
// repeated over the authenticated channel before either side can approve it.
internal sealed class WebRtcRoomIdentity
{
    internal RemoteControlPairingMaterial Material { get; }
    private readonly LanKemPublicKey[] _keys;

    internal WebRtcRoomIdentity(string id, string name, CurrentPathWebRtcSignalingPayload join)
    {
        if (join.ProtocolSigningAlgorithm != "ML-DSA-65" || join.ProtocolPublicKeyBytes is not { } signer ||
            join.KemPublicKeys is not { Count: > 0 and <= 8 } keys ||
            keys.Select(key => key.SuiteWireId).Distinct().Count() != keys.Count)
            throw new InvalidDataException("The joining signer or its PQC keys are incomplete.");
        _keys = keys.Select(k => new LanKemPublicKey(k.SuiteWireId, k.PublicKey.ToArray())).ToArray();
        Material = WindowsWebRtcPairing.Material(id, name, signer, _keys, join.Platform, join.OsVersion);
        if (Material.ProtocolPublicKeyFingerprint != join.ProtocolPublicKeyFingerprint)
            throw new InvalidDataException("The JOIN signing key differs from the advertised fingerprint.");
    }

    internal ushort SelectSuite(RemoteControlPairingMaterial peer, ushort preferred)
    {
        if (!Material.HasSameAuthority(peer))
            throw new InvalidDataException("The JOIN does not belong to this peer.");
        if (_keys.Any(key => key.SuiteWireId == preferred)) return preferred;
        // The ML-KEM public key is shared by two distinct wire protocols.
        // A canonical-only JOIN does not offer an ephemeral contribution.
        if (preferred == WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65ForwardSecure &&
            _keys.Any(key => key.SuiteWireId == WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65))
            return WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65;
        throw new InvalidDataException("The current JOIN has no compatible handshake suite.");
    }

    internal void RequireEcho(RemoteControlPairingMaterial peer, LanKemPublicKey[] confirmed)
    {
        if (!Material.HasSameAuthority(peer) || confirmed.Length != _keys.Length ||
            _keys.Any(expected => !confirmed.Any(key => key.SuiteWireId == expected.SuiteWireId &&
                key.PublicKey.AsSpan().SequenceEqual(expected.PublicKey))))
            throw new InvalidDataException("Authenticated KEM inventory differs from the current JOIN.");
    }
}

// One object per FIN-verified owner. The control reader delivers authenticated votes
// while the independent worker waits for the operator and the other screen.
internal sealed class WindowsWebRtcPairing(RemoteControlPairingMaterial candidate, ReadOnlyMemory<byte> transcript, WebRtcPairingPolicy policy,
    ushort establishedSuite = WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65, WebRtcRoomIdentity? room = null)
{
    internal const string Capability = "webrtc_pairing_sas_v1";
    private readonly TaskCompletionSource<(RemoteControlPairingMaterial Material, bool SupportsSas, bool SharesDirectory)> _identity = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _vote = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<RemoteControlPairingMaterial> _approved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _acceptedLocally;
    private long _approvedAt;
    private bool _remembered;
    // A saved signer can appear in the screen picker. Neither the comparison
    // nor permission to exchange files grants access to the desktop.
    internal bool HasApprovedDesktopIdentity => _approved.Task.IsCompletedSuccessfully
        && (_remembered || policy.LegacyTrusted);
    internal bool CanReadMacDirectory => _approved.Task.IsCompletedSuccessfully && _remembered
        && _identity.Task.Result.SharesDirectory;
    internal Task<RemoteControlPairingMaterial> Approved => _approved.Task;
    internal long ApprovedAt => Interlocked.Read(ref _approvedAt);
    internal bool BothComparisonsAccepted => _acceptedLocally && _vote.Task.IsCompletedSuccessfully && _vote.Task.Result;
    private readonly string _transcriptHex = Convert.ToHexStringLower(transcript.Span);
    internal static string VerificationCode(ReadOnlySpan<byte> transcript)
    {
        if (transcript.Length != 32) throw new InvalidDataException("Invalid pairing transcript.");
        byte[] hash = SHA256.HashData([.."SkyBridge-Pairing-SAS|"u8, ..transcript]);
        return (BinaryPrimitives.ReadUInt32BigEndian(hash) % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }
    internal void ReceiveIdentity(LanProductIdentity peer)
    {
        LanProductControlMessages.ValidateIdentity(peer, new(candidate.DeviceId, candidate.ProtocolPublicKeyFingerprint), establishedSuite);
        room?.RequireEcho(candidate, peer.KemPublicKeys);
        var signer = peer.ProtocolIdentityPublicKeys!.Single(p => p.ProtocolSigningAlgorithm == candidate.ProtocolSigningAlgorithm);
        var confirmed = Material(peer.DeviceId, peer.DeviceName ?? candidate.DeviceName, signer.PublicKey, peer.KemPublicKeys, peer.Platform, peer.OsVersion);
        if (!candidate.HasSameProtocolIdentity(confirmed)) throw new InvalidDataException("The authenticated identity changed.");
        bool supports = peer.Capabilities?.Contains(Capability, StringComparer.Ordinal) == true;
        if ((supports || establishedSuite == WebRtcProductHandshakeCodec.SuiteQPeriaptPolicyBound)
            && !candidate.HasSameAuthority(confirmed) && !candidate.CanAddKemMaterial(confirmed))
        {
            if (!candidate.MlKem768PublicKey.Span.SequenceEqual(confirmed.MlKem768PublicKey.Span))
                throw new InvalidDataException("The authenticated ML-KEM key differs from admission.");
            if (!candidate.XWingPublicKey.Span.SequenceEqual(confirmed.XWingPublicKey.Span))
                throw new InvalidDataException("The authenticated X-Wing key differs from admission.");
            if (candidate.HasQPeriaptKey && !confirmed.HasQPeriaptKey)
                throw new InvalidDataException("The authenticated identity omitted the admitted Q-Periapt key.");
            throw new InvalidDataException("The authenticated Q-Periapt key differs from admission.");
        }
        bool directory = string.Equals(peer.Platform, "macOS", StringComparison.OrdinalIgnoreCase)
            && peer.Capabilities?.Contains(MacCloudDirectory.Capability, StringComparer.Ordinal) == true;
        if (!_identity.TrySetResult((confirmed, supports, directory)))
        {
            var previous = _identity.Task.GetAwaiter().GetResult();
            if (previous.SupportsSas != supports || previous.SharesDirectory != directory || !previous.Material.HasSameAuthority(confirmed))
                throw new InvalidDataException("The pairing identity changed within this secure session.");
        }
    }
    internal static CurrentPathWebRtcSignalingPayload JoinPayload(RemoteControlPairingMaterial local, bool receiveJoinChallenge = false)
    {
        local.RequireInitiatorKem();
        var kem = local.ExportKemKeys().Select(key => new CurrentPathBootstrapKemPublicKey(key.Suite, key.PublicKey)).ToArray();
        return new(protocolSigningAlgorithm: local.ProtocolSigningAlgorithm, protocolPublicKeyFingerprint: local.ProtocolPublicKeyFingerprint,
            protocolPublicKeyBytes: local.ProtocolPublicKey.ToArray(), kemPublicKeys: kem,
            platform: "Windows", osVersion: QPeriaptPeerPlatform.WindowsAppVersion(Environment.OSVersion.Version),
            joinReceiptVersion: receiveJoinChallenge ? (byte)1 : null);
    }

    // Bind the encrypted identity to the exact JOIN this room sent, including its ordering.
    internal static LanKemPublicKey[] PairingKeysFromJoin(RemoteControlPairingMaterial local, CurrentPathWebRtcSignalingPayload join)
    {
        var expected = local.ExportKemKeys();
        if (join.ProtocolSigningAlgorithm != local.ProtocolSigningAlgorithm ||
            join.ProtocolPublicKeyFingerprint != local.ProtocolPublicKeyFingerprint ||
            !join.ProtocolPublicKeyBytes.AsSpan().SequenceEqual(local.ProtocolPublicKey.Span) ||
            join.KemPublicKeys is not { Count: > 0 } keys || keys.Count != expected.Count)
            throw new InvalidDataException("The local WebRTC JOIN does not match the session identity.");

        var result = new LanKemPublicKey[keys.Count];
        for (int i = 0; i < keys.Count; i++)
        {
            var key = new LanKemPublicKey(keys[i].SuiteWireId, keys[i].PublicKey.ToArray());
            if (key.SuiteWireId != expected[i].Suite || !key.PublicKey.AsSpan().SequenceEqual(expected[i].PublicKey))
                throw new InvalidDataException("The local WebRTC JOIN has a changed or unordered KEM inventory.");
            result[i] = key;
        }
        return result;
    }

    internal static RemoteControlPairingMaterial Material(string id, string name, byte[] signer, IEnumerable<LanKemPublicKey> keys,
        string? platform, string? osVersion)
    {
        var list = keys.ToArray();
        if (list.Length is 0 or > 8) throw new InvalidDataException("Invalid number of peer KEM keys.");
        var ml = list.Where(k => k.SuiteWireId is 0x0101 or 0x0102).Select(k => k.PublicKey).ToArray();
        if (ml.Any(k => k.Length != 1184 || !k.AsSpan().SequenceEqual(ml[0])))
            throw new InvalidDataException("The peer has missing or conflicting ML-KEM public keys.");
        var q = list.Where(k => k.SuiteWireId == WebRtcProductHandshakeCodec.SuiteQPeriaptPolicyBound).ToArray();
        if (q.Length > 1 || q.Length == 1 && q[0].PublicKey.Length != QPeriaptKeyEncoding.PublicLength)
            throw new InvalidDataException("Invalid Q-Periapt public key advertisement.");
        var hybrid = list.Where(k => k.SuiteWireId == WebRtcProductHandshakeCodec.SuiteXWingMldsa65).ToArray();
        if (hybrid.Length > 1 || hybrid.Length == 1 && hybrid[0].PublicKey.Length != DesktopXWing.PublicSize)
            throw new InvalidDataException("Invalid X-Wing public key advertisement.");
        if (ml.Length == 0 && hybrid.Length == 0)
        {
            if (q.Length != 1) throw new InvalidDataException("No supported pairing KEM was advertised.");
            SignedLanKemRefreshCanonical.RequireAppPlatform(platform, osVersion);
        }
        return RemoteControlPairingMaterial.CreatePolicyBound(id, name, signer, ml.FirstOrDefault() ?? [],
            q.FirstOrDefault()?.PublicKey ?? [], hybrid.FirstOrDefault()?.PublicKey ?? []);
    }
    internal void ReceiveVote(JsonElement envelope, int size)
    {
        if (size > 1024 || envelope.EnumerateObject().Count() != 1) throw new InvalidDataException("Invalid pairing decision envelope.");
        var fields = envelope.GetProperty("pairingSASDecision");
        if (fields.ValueKind != JsonValueKind.Object || fields.EnumerateObject().Count() != 3 ||
            !fields.TryGetProperty("version", out var version) || !version.TryGetInt32(out var v) || v != 1 ||
            !fields.TryGetProperty("transcriptHashHex", out var hash) || hash.GetString() != _transcriptHex ||
            !fields.TryGetProperty("accepted", out var decision) || decision.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("The pairing decision does not match the current signed handshake.");
        bool accepted = decision.GetBoolean();
        if (!_vote.TrySetResult(accepted) && _vote.Task.GetAwaiter().GetResult() != accepted)
            throw new InvalidDataException("The peer changed its pairing decision.");
        if (!accepted) throw new WebRtcPairingDeclinedException();
    }

    internal async Task RunAsync(Func<byte[], CancellationToken, Task> send, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var (material, supports, _) = await _identity.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            if (!supports)
            {
                if (policy.Remembered || !policy.LegacyTrusted)
                    throw new InvalidDataException("This device must support comparing the six digits.");
            }
            else
            {
                var choice = policy.Remembered ? WebRtcComparison.AllowOnce :
                    await policy.Compare(material.DeviceName, VerificationCode(transcript.Span), deadline.Token).ConfigureAwait(false);
                var accepted = choice is WebRtcComparison.AllowOnce or WebRtcComparison.Remember;
                _acceptedLocally = accepted;
                await send(JsonSerializer.SerializeToUtf8Bytes(new { pairingSASDecision = new { version = 1, transcriptHashHex = _transcriptHex, accepted } }),
                    deadline.Token).ConfigureAwait(false);
                if (!accepted || !await _vote.Task.WaitAsync(deadline.Token).ConfigureAwait(false))
                    throw new WebRtcPairingDeclinedException();
                deadline.Token.ThrowIfCancellationRequested();
                if (choice == WebRtcComparison.Remember) policy.Remember(material, deadline.Token);
                _remembered = policy.Remembered || choice == WebRtcComparison.Remember;
            }
            deadline.Token.ThrowIfCancellationRequested();
            Interlocked.Exchange(ref _approvedAt, System.Diagnostics.Stopwatch.GetTimestamp());
            _approved.SetResult(material);
        }
        catch (Exception error)
        {
            _approved.TrySetException(error);
            throw;
        }
    }
}
