namespace Skybridge.WinClient.Services.RemoteControl;

public sealed partial class RemoteControlIdentityStore
{
    internal enum PairingAction { Repair, Forget }

    // Null is reserved for an approval imported from the pre-instance store.
    // Refreshing keys or granting another role must not replace an enrollment.
    private Dictionary<string, Guid?> _instances;
    private readonly Dictionary<string, CancellationTokenSource> _lifetimes = new(StringComparer.Ordinal);

    private Dictionary<string, Guid?> ReadInstances(IdentityDocument document)
    {
        var ids = _trusted.Concat(_webRtcCompared).Concat(_filePaired)
            .Select(p => p.DeviceId).ToHashSet(StringComparer.Ordinal);
        if (document.PairingInstances is not { } saved)
            return ids.ToDictionary(id => id, _ => (Guid?)null, StringComparer.Ordinal);
        var assigned = saved.Values.Where(value => value.HasValue).ToArray();
        if (!ids.SetEquals(saved.Keys) || assigned.Contains(Guid.Empty) || assigned.Distinct().Count() != assigned.Length)
            throw new InvalidDataException("Device pairing instances do not match the stored approvals.");
        return new(saved, StringComparer.Ordinal);
    }

    private Dictionary<string, Guid?> NextInstances(IEnumerable<RemoteControlPairingMaterial> members) =>
        members.Select(p => p.DeviceId).Distinct(StringComparer.Ordinal)
            .ToDictionary(id => id, id => _instances.TryGetValue(id, out var saved) ? saved : Guid.NewGuid(),
                StringComparer.Ordinal);

    internal RememberedPeer RequireEnrollment(string deviceId, string fingerprint)
    {
        var id = RemoteControlHandshakeBinding.CanonicalDeviceId(deviceId);
        return RememberedPeers().SingleOrDefault(p => p.Id == id &&
            string.Equals(p.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
            ?? throw new UnauthorizedAccessException("The selected device is no longer paired.");
    }

    internal void RequireEnrollment(RememberedPeer snapshot)
    {
        if (RequireEnrollment(snapshot.Id, snapshot.Fingerprint) != snapshot)
            throw new UnauthorizedAccessException("The selected device pairing has changed.");
    }

    private CancellationToken LifetimeFor(string id)
    {
        if (!_lifetimes.TryGetValue(id, out var owner))
        {
            owner = new CancellationTokenSource();
            _lifetimes.Add(id, owner);
        }
        return owner.Token;
    }

    // Only called while creating a snapshot under _gate.
    private RemoteControlTrustedPeer SessionPeer(RemoteControlPairingMaterial peer) =>
        new(peer.DeviceId, peer.ProtocolPublicKeyFingerprint) { Retirement = LifetimeFor(peer.DeviceId) };

    // A transport subscribes before starting a handshake. Only a successful
    // durable removal cancels its exact membership, never a failed save or repair.
    internal CancellationToken Retirement(string deviceId, string fingerprint)
    {
        lock (_gate)
        {
            var current = RequireEnrollment(deviceId, fingerprint);
            return LifetimeFor(current.Id);
        }
    }

    // Capture the same enrollment used by six-digit comparison. A peer
    // admitted just for this room may have no saved enrollment at all.
    internal sealed class WebRtcReview : IDisposable
    {
        private readonly RemoteControlIdentityStore _store;
        private readonly string _id;
        private readonly string _fingerprint;
        private readonly Action _stop;
        private CancellationToken _retirement;
        private CancellationTokenRegistration _registration;
        internal bool Compared { get; }
        internal bool PreviouslyTrusted { get; }

        internal WebRtcReview(RemoteControlIdentityStore store, string deviceId, string fingerprint, Action stop)
        {
            _store = store;
            _id = RemoteControlHandshakeBinding.CanonicalDeviceId(deviceId);
            _fingerprint = fingerprint;
            _stop = stop;
            lock (store._gate)
            {
                var trust = store.FindWebRtcIdentity(_id, fingerprint);
                Compared = trust.Compared is not null;
                PreviouslyTrusted = trust.PreviouslyTrusted is not null;
                SubscribeIfPaired();
            }
        }

        private void SubscribeIfPaired()
        {
            if (_retirement.CanBeCanceled || !_store._instances.ContainsKey(_id)) return;
            _retirement = _store.LifetimeFor(_id);
            _registration = _retirement.Register(_stop);
        }

        internal void RequireCurrent()
        {
            lock (_store._gate)
            {
                _store.ThrowIfDisposed();
                _store.CheckKnownSigner(_id, _fingerprint);
                _retirement.ThrowIfCancellationRequested();
                var current = _store._instances.ContainsKey(_id) ? _store.LifetimeFor(_id) : CancellationToken.None;
                if (current != _retirement)
                    throw new UnauthorizedAccessException("The reviewed pairing has changed.");
            }
        }

        internal void Remember(RemoteControlPairingMaterial verified, CancellationToken token)
        {
            lock (_store._gate)
            {
                RequireCurrent();
                if (verified.DeviceId != _id || verified.ProtocolPublicKeyFingerprint != _fingerprint)
                    throw new UnauthorizedAccessException("A different device completed the comparison.");
                _store.RememberComparedWebRtcPeer(verified, token);
                SubscribeIfPaired();
            }
        }

        public void Dispose() => _registration.Dispose();
    }

    internal void MaintainPairing(RememberedPeer selected, PairingAction action,
        Action requireCurrent, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(requireCurrent);
        if (action is not (PairingAction.Repair or PairingAction.Forget))
            throw new ArgumentOutOfRangeException(nameof(action));
        CancellationTokenSource? retired = null;
        lock (_gate)
        {
            ThrowIfDisposed();
            token.ThrowIfCancellationRequested();
            requireCurrent();
            RequireEnrollment(selected);
            List<RemoteControlPairingMaterial> Update(List<RemoteControlPairingMaterial> original)
            {
                var result = new List<RemoteControlPairingMaterial>(original.Count);
                foreach (var peer in original)
                {
                    if (peer.DeviceId != selected.Id)
                    {
                        result.Add(peer);
                        continue;
                    }
                    if (peer.ProtocolPublicKeyFingerprint != selected.Fingerprint)
                        throw new InvalidDataException("Conflicting signing identity in paired device roles.");
                    if (action == PairingAction.Repair)
                        result.Add(peer.IsProtocolIdentityOnly ? peer :
                            RemoteControlPairingMaterial.CreateProtocolIdentity(peer.DeviceId, peer.DeviceName, peer.ProtocolPublicKey.Span));
                }
                return result;
            }

            var trusted = Update(_trusted);
            var compared = Update(_webRtcCompared);
            var files = Update(_filePaired);
            Persist(trusted, token, requireCurrent, compared, files);
            _trusted.Clear();
            _trusted.AddRange(trusted);
            _webRtcCompared.Clear();
            _webRtcCompared.AddRange(compared);
            _filePaired.Clear();
            _filePaired.AddRange(files);
            if (action == PairingAction.Forget) _lifetimes.Remove(selected.Id, out retired);
        }

        // Cancellation handlers may re-enter this store or the workspace.
        try { retired?.Cancel(); }
        finally
        {
            retired?.Dispose();
            RememberedPeersChanged?.Invoke();
        }
    }
}
