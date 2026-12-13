using Skybridge.WinClient.Services.Audio;
using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.Services;

internal sealed record RecentDeviceConnection(string DeviceId, string Fingerprint, string Name, DateTimeOffset ConnectedAt);

internal sealed class RecentDeviceConnections
{
    private sealed record Visit(AccountAudioAuthorization Account, RecentDeviceConnection Device, Task Ended);
    private const int Capacity = 64;
    private readonly List<Visit> _visits = [];
    private readonly object _gate = new();
    internal event Action? Changed;

    internal void Observe(AccountAudioAuthorization? account, string id, string signer, string name, Task ended)
    {
        if (account is not { IsCurrent: true }) return;
        lock (_gate)
        {
            _visits.RemoveAll(entry => !entry.Account.IsCurrent);
            if (_visits.Any(entry => ReferenceEquals(entry.Ended, ended))) return;
            _visits.Insert(0, new(account, new(id, signer, name, DateTimeOffset.UtcNow), ended));
            if (_visits.Count > Capacity) _visits.RemoveAt(Capacity);
        }
        Changed?.Invoke();
        _ = ended.ContinueWith(_ => Changed?.Invoke(), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default);
    }

    internal void Forget(RemoteControlIdentityStore.RememberedPeer selected)
    {
        int removed;
        lock (_gate)
            removed = _visits.RemoveAll(v => v.Device.DeviceId == selected.Id &&
                string.Equals(v.Device.Fingerprint, selected.Fingerprint, StringComparison.OrdinalIgnoreCase));
        if (removed != 0) Changed?.Invoke();
    }

    private static string DeviceKey(string id) => RemoteControlHandshakeBinding.CanonicalDeviceIdOrNull(id) ?? id;

    private static (string, string) Key(RecentDeviceConnection device) =>
        (DeviceKey(device.DeviceId), device.Fingerprint.ToLowerInvariant());

    internal IReadOnlyList<RecentDeviceConnection> Read(AccountAudioAuthorization? account,
        IReadOnlyList<RemoteControlIdentityStore.RememberedPeer> remembered, IEnumerable<string>? present = null)
    {
        if (account is not { IsCurrent: true }) return [];
        lock (_gate)
        {
            var visits = _visits.Where(entry => ReferenceEquals(entry.Account, account));
            var protectedIds = remembered.Select(peer => DeviceKey(peer.Id)).ToHashSet(StringComparer.Ordinal);
            if (present is not null) protectedIds.UnionWith(present.Select(DeviceKey));
            foreach (var active in visits.Where(entry => !entry.Ended.IsCompleted))
                protectedIds.Add(DeviceKey(active.Device.DeviceId));
            return visits.Where(entry => entry.Ended.IsCompleted && !protectedIds.Contains(DeviceKey(entry.Device.DeviceId)))
                .Select(entry => entry.Device).DistinctBy(Key).ToArray();
        }
    }

    // Remove only the displayed history from the current account. A new
    // connection, even with identical metadata, supersedes the displayed visit.
    internal int ClearOffline(AccountAudioAuthorization account, IReadOnlyList<RecentDeviceConnection> shown,
        IReadOnlyList<RemoteControlIdentityStore.RememberedPeer> remembered, IEnumerable<string> present)
    {
        int count;
        lock (_gate)
        {
            account.RequireCurrent();
            var keys = Read(account, remembered, present).Where(row => shown.Any(r => ReferenceEquals(r, row)))
                .Select(Key).ToHashSet();
            count = keys.Count;
            _visits.RemoveAll(v => ReferenceEquals(v.Account, account) && v.Ended.IsCompleted && keys.Contains(Key(v.Device)));
        }
        if (count > 0) Changed?.Invoke();
        return count;
    }
}
