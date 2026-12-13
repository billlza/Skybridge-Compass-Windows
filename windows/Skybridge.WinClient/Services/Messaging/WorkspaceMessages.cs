using Skybridge.WinClient.Services.Audio;
using Skybridge.WinClient.Services.Messaging;
using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.Services;

internal sealed partial class WindowsDeviceWorkspace
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, MessagePermission> _messagePermissions = new();

    internal async Task<DeviceMailbox> OpenMessagesAsync(AccountAudioAuthorization epoch,
        RemoteControlIdentityStore.RememberedPeer selected, CancellationToken token)
    {
        epoch.RequireCurrent();
        var identity = await GetConnectionIdentityAsync(token).ConfigureAwait(false);
        return Mailbox(identity, epoch, new MessagePeer(selected.Id, selected.Fingerprint));
    }

    private DeviceMailbox Mailbox(RemoteControlIdentityStore identity, AccountAudioAuthorization owner, MessagePeer peer)
    {
        bool Check()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            owner.RequireCurrent();
            if (!ReferenceEquals(identity, _identity)) throw new UnauthorizedAccessException("Retired device workspace.");
            var approved = identity.RememberedPeers().SingleOrDefault(p => p.Id == peer.Id &&
                p.Fingerprint.Equals(peer.Fingerprint, StringComparison.OrdinalIgnoreCase) && (p.LanFiles || p.RemoteControl));
            if (approved is null) throw new UnauthorizedAccessException("Device approval is no longer current.");
            return approved.RemoteControl;
        }

        bool fullTrust = Check();
        return new DeviceMailbox(_stateDirectory, owner, peer, fullTrust, () =>
        {
            if (Check() != fullTrust) throw new UnauthorizedAccessException("Device scope changed.");
        }, new DpapiSessionProtector(), _messagePermissions.GetOrAdd(peer.Digest, static _ => new()));
    }

    internal void AttachMessages(AccountAudioAuthorization epoch, LanProductControlSession session)
    {
        if (!session.IsReady) return;
        var identity = _identity ?? throw new InvalidOperationException("Missing authenticated device identity.");
        session.AttachMessages(Mailbox(identity, epoch, new MessagePeer(session.PeerDeviceId,
            session.PeerHandshakeIdentity.Fingerprint)));
    }

    internal void WakeMessages(DeviceMailbox mailbox)
    {
        mailbox.RequireCurrent();
        lock (_stateGate)
        {
            if (_controlSessions.TryGetValue(mailbox.Peer.Id, out var session)) session.WakeMessages(mailbox);
        }
    }
}
