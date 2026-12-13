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
        return Mailbox(identity, epoch, new MessagePeer(selected));
    }

    private DeviceMailbox Mailbox(RemoteControlIdentityStore identity, AccountAudioAuthorization owner, MessagePeer peer)
    {
        bool Check()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            owner.RequireCurrent();
            if (!ReferenceEquals(identity, _identity)) throw new UnauthorizedAccessException("Retired device workspace.");
            var approved = identity.RememberedPeers().SingleOrDefault(p => p.Id == peer.Id && p.Instance == peer.Instance &&
                p.Fingerprint.Equals(peer.Fingerprint, StringComparison.OrdinalIgnoreCase) && (p.LanFiles || p.RemoteControl));
            if (approved is null) throw new UnauthorizedAccessException("Device approval is no longer current.");
            return approved.RemoteControl;
        }

        bool fullTrust = Check();
        return new DeviceMailbox(_stateDirectory, owner, peer, fullTrust, () =>
        {
            if (Check() != fullTrust) throw new UnauthorizedAccessException("Device scope changed.");
        }, new DpapiSessionProtector(), _messagePermissions.GetOrAdd(DeviceMailbox.GrantScope(owner, peer), static _ => new()));
    }

    internal void AttachMessages(AccountAudioAuthorization epoch, LanProductControlSession session)
    {
        if (!session.IsReady) return;
        var identity = _identity ?? throw new InvalidOperationException("Missing authenticated device identity.");
        session.AttachMessages(Mailbox(identity, epoch, new MessagePeer(identity.RequireEnrollment(
            session.PeerDeviceId, session.PeerHandshakeIdentity.Fingerprint))));
    }

    internal async Task<IReadOnlyList<FollowApproval>> ReadFollowApprovalsAsync(
        AccountAudioAuthorization owner, CancellationToken token)
    {
        owner.RequireCurrent();
        var hints = DeviceMailbox.SavedGrants(_stateDirectory, owner);
        if (hints.Count == 0) return [];
        var peers = await ReadRememberedPeersAsync(token).ConfigureAwait(false);
        if (!peers.Any(p => p.LanFiles || p.RemoteControl)) return [];
        var identity = await GetConnectionIdentityAsync(token).ConfigureAwait(false);
        var result = new List<FollowApproval>();
        foreach (var peer in peers.Where(p => p.LanFiles || p.RemoteControl))
        {
            token.ThrowIfCancellationRequested();
            var paired = new MessagePeer(peer);
            if (!hints.Contains(DeviceMessageStore.FollowHint(paired))) continue;
            var mailbox = Mailbox(identity, owner, paired);
            if (mailbox.ReadFollow() is { } approval) result.Add(approval);
        }
        owner.RequireCurrent();
        return result;
    }

    // Capture the actual MAIN owner shown to the operator. A fresh connection to
    // the same signer must never inherit a confirmation for the previous one.
    internal LanProductControlSession? DeviceConnection(AccountAudioAuthorization account,
        RemoteControlIdentityStore.RememberedPeer selected)
    {
        lock (_stateGate)
        {
            return !_disposed && _controlSessions.TryGetValue(selected.Id, out var link) &&
                link.IsConnectionFor(account, selected) ? link : null;
        }
    }

    internal async Task DisconnectDeviceAsync(AccountAudioAuthorization account,
        RemoteControlIdentityStore.RememberedPeer selected, LanProductControlSession expected, CancellationToken token)
    {
        await _controlOperations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            account.RequireCurrent();
            ObjectDisposedException.ThrowIf(_disposed, this);
            var identity = _identity ?? throw new InvalidOperationException("Missing authenticated device identity.");
            identity.RequireEnrollment(selected);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(DeviceConnection(account, selected), expected))
                throw new UnauthorizedAccessException("The confirmed device session has changed.");
            await ReleaseControlSessionAsync(expected).ConfigureAwait(false);
            if (await expected.Completion.ConfigureAwait(false) is { } failure)
                throw new IOException("Device session ended with a transport error.", failure);
        }
        finally { _controlOperations.Release(); }
    }

    internal LanProductControlSession? ConnectedForFollow(FollowApproval approval)
    {
        approval.RequireCurrent();
        lock (_stateGate)
        {
            return _controlSessions.TryGetValue(approval.Peer.Id, out var link) && link.IsReady &&
                link.OwnsMessages(approval.Mailbox) && !link.IsUsb ? link : null;
        }
    }

    internal async Task RetireBackgroundAsync(Func<FollowApproval, bool> retire)
    {
        await _controlOperations.WaitAsync().ConfigureAwait(false);
        try { await RetireBackgroundLockedAsync(retire).ConfigureAwait(false); }
        finally { _controlOperations.Release(); }
    }

    private async Task RetireBackgroundLockedAsync(Func<FollowApproval, bool> retire)
    {
        foreach (var item in _controlSessions.Where(p => p.Value.Automatic is { } a && retire(a)).ToArray())
        {
            await item.Value.DisposeAsync().ConfigureAwait(false);
            lock (_stateGate) _controlSessions.Remove(item.Key);
        }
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
