using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.Services.Messaging;

// A profile preference can request an authenticated connection. It cannot
// enroll a signer, publish a file port or grant remote desktop control.
internal sealed record FollowApproval(DeviceMailbox Mailbox, long Version, FollowMode Mode)
{
    internal MessagePeer Peer => Mailbox.Peer;
    internal void RequireCurrent()
    {
        if (Mode is not (FollowMode.Connect or FollowMode.ConnectWithClipboard))
            throw new UnauthorizedAccessException("No current background connection approval.");
        Mailbox.RequireSubmission(Version);
    }

    internal bool Current
    {
        get
        {
            try { RequireCurrent(); return true; }
            catch (Exception error) when (error is UnauthorizedAccessException or Audio.AudioAccountRevokedException or ObjectDisposedException)
            {
                return false;
            }
        }
    }

    internal bool Matches(DiscoveryBrowserPeerCandidate candidate) =>
        RemoteControlHandshakeBinding.CanonicalDeviceIdOrNull(candidate.Peer.DeviceId) == Peer.Id &&
        string.Equals(candidate.Peer.PublicKeyFingerprint, Peer.Fingerprint, StringComparison.OrdinalIgnoreCase) &&
        candidate.Routes.Control is
        {
            Service: SkyBridgeProtocolConstants.TcpControlDnsSdService,
            Provenance: "resolved-dns-sd-endpoint", Port: > 0
        } route && !string.IsNullOrWhiteSpace(route.HostName);
}

internal sealed class FollowSchedule(TimeProvider clock)
{
    private readonly Dictionary<string, (long At, int Seconds)> _failures = new(StringComparer.Ordinal);
    private readonly HashSet<string> _connecting = new(StringComparer.Ordinal);

    internal static TimeSpan Interval(bool onAc, bool conserve, double jitter)
    {
        if (!double.IsFinite(jitter) || jitter is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(jitter));
        int seconds = conserve ? 90 : onAc ? 15 : 45;
        return TimeSpan.FromSeconds(seconds * (0.8 + 0.4 * jitter));
    }

    internal DiscoveryBrowserPeerCandidate? Select(FollowApproval approval, DiscoveryBrowserSnapshot? snapshot)
    {
        if (snapshot is null || !approval.Current) return null;
        var age = clock.GetUtcNow() - snapshot.CapturedAt;
        if (age < TimeSpan.Zero || age > TimeSpan.FromMinutes(2)) return null;
        var observed = snapshot.Peers.Where(c => c.Routes.Control is not null &&
            RemoteControlHandshakeBinding.CanonicalDeviceIdOrNull(c.Peer.DeviceId) == approval.Peer.Id).ToArray();
        if (observed.Length == 0 || !observed.All(approval.Matches) ||
            observed.Any(c => c.Routes.Control != observed[0].Routes.Control)) return null;
        return observed[0];
    }

    internal bool Begin(MessagePeer peer)
    {
        if (_failures.TryGetValue(peer.Digest, out var delay) &&
            clock.GetElapsedTime(delay.At) < TimeSpan.FromSeconds(delay.Seconds)) return false;
        return _connecting.Add(peer.Digest);
    }

    internal void End(MessagePeer peer, bool ready)
    {
        if (!_connecting.Remove(peer.Digest)) throw new InvalidOperationException("Unexpected follow-along completion.");
        if (ready) _failures.Remove(peer.Digest);
        else
        {
            var previous = _failures.GetValueOrDefault(peer.Digest);
            _failures[peer.Digest] = (clock.GetTimestamp(), Math.Clamp(previous.Seconds * 2, 30, 300));
        }
    }
}
