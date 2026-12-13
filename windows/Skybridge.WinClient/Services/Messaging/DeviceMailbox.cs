using Microsoft.Data.Sqlite;
using Skybridge.WinClient.Services.Audio;
using Skybridge.WinClient.Services.RemoteControl;
using System.Security.Cryptography;
using System.Text.Json;

namespace Skybridge.WinClient.Services.Messaging;

// Shared by the open conversation and all MAIN sessions for this pairing.
// Never block the transport writer on an on-disk permission change.
internal sealed class MessagePermission
{
    private readonly System.Threading.Lock _gate = new();
    private long _revision;
    internal long Snapshot()
    {
        long version = Volatile.Read(ref _revision);
        if ((version & 1) != 0) throw new UnauthorizedAccessException("Message permission is changing.");
        return version;
    }

    internal void Change(Action apply)
    {
        lock (_gate)
        {
            Interlocked.Increment(ref _revision);
            try { apply(); }
            finally { Interlocked.Increment(ref _revision); }
        }
    }
}

// A mailbox is a capability for one approved identity and one account publication.
// It never chooses a destination by name, network address or the last active session.
internal sealed class DeviceMailbox
{
    private readonly DeviceMessageStore _store;
    private readonly Action _requireCurrent;
    private readonly MessagePermission _permission;
    internal MessagePeer Peer { get; }
    internal AccountAudioAuthorization Owner { get; }
    internal bool FullTrust { get; }

    internal DeviceMailbox(string directory, AccountAudioAuthorization owner, MessagePeer peer,
        bool fullTrust, Action checkPeer, ISessionProtector protector, MessagePermission permission)
    {
        _permission = permission;
        Peer = peer;
        Owner = owner;
        FullTrust = fullTrust;
        _requireCurrent = () => { owner.RequireCurrent(); checkPeer(); };
        var scope = owner.Scope;
        _store = new(directory, DeviceText.Digest(scope.Authority.Issuer, scope.Authority.Audience,
            scope.Authority.Role, scope.Subject, scope.TenantId), protector, _requireCurrent);
    }

    internal void RequireCurrent() => _requireCurrent();
    internal long PermissionVersion() => _permission.Snapshot();
    internal void RequireSubmission(long version)
    {
        RequireCurrent();
        if (PermissionVersion() != version)
            throw new UnauthorizedAccessException("Message permission changed while waiting to send.");
    }
    internal void SetPermission(bool allow)
    {
        if (FullTrust) throw new InvalidOperationException("A full pairing already establishes the device identity.");
        _permission.Change(() => _store.SetPermission(Peer, allow));
    }
    internal DeviceConversation? Read(long? revision = null) => _store.Read(Peer, FullTrust, revision);
    internal Guid Enqueue(string text) => _store.Enqueue(Peer, text, FullTrust);
    internal DeviceText? Claim()
    {
        _requireCurrent();
        // Never allocate history for an idle LAN connection.
        return _store.Exists ? _store.Claim(Peer, FullTrust) : null;
    }
    internal DeviceTextReceipt? Accept(DeviceText text) => _store.Accept(Peer, text, FullTrust);
    internal void Confirm(DeviceTextReceipt receipt) => _store.Confirm(Peer, receipt, FullTrust);

    internal static bool IsStoreFailure(Exception error) => error is SqliteException or IOException or
        UnauthorizedAccessException or CryptographicException or InvalidDataException or JsonException or
        FormatException or InvalidOperationException or PlatformNotSupportedException;
}
