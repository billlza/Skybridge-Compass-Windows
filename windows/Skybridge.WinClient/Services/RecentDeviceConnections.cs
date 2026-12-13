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

    internal IReadOnlyList<RecentDeviceConnection> Read(AccountAudioAuthorization? account,
        IReadOnlyList<RemoteControlIdentityStore.RememberedPeer> remembered)
    {
        if (account is not { IsCurrent: true }) return [];
        lock (_gate)
        {
            var visits = _visits.Where(entry => ReferenceEquals(entry.Account, account));
            var represented = remembered.Select(peer => (peer.Id, peer.Fingerprint)).ToHashSet();
            foreach (var active in visits.Where(entry => !entry.Ended.IsCompleted))
                represented.Add((active.Device.DeviceId, active.Device.Fingerprint));
            return visits.Where(entry => entry.Ended.IsCompleted)
                .Select(entry => entry.Device).Where(peer => represented.Add((peer.DeviceId, peer.Fingerprint))).ToArray();
        }
    }
}
