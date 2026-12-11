namespace Skybridge.WinClient.Services.FileTransfer;

// Shared by ordinary LAN and WebRTC transfers in one product window. Changing the limit
// affects admission of new operations. An already admitted operation owns its slot until disposal.
internal sealed class FileTransferSlots
{
    internal const int Maximum = SkyBridgeSettings.MaximumConcurrentFileTransfers;
    private const int MaximumPending = 32;
    private readonly object _gate = new();
    private readonly LinkedList<TaskCompletionSource<IDisposable>> _waiting = new();
    private int _limit = SkyBridgeSettings.DefaultConcurrentFileTransfers, _active;

    internal void SetLimit(int value)
    {
        if (value is < 1 or > Maximum) throw new ArgumentOutOfRangeException(nameof(value));
        lock (_gate) { _limit = value; AdmitWaiting(); }
    }

    internal Task<IDisposable> AcquireAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        LinkedListNode<TaskCompletionSource<IDisposable>> entry;
        lock (_gate)
        {
            if (_active < _limit)
            {
                _active++;
                return Task.FromResult<IDisposable>(new Lease(this));
            }
            if (_waiting.Count == MaximumPending) throw new IOException("The file-transfer queue is full.");
            entry = _waiting.AddLast(new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        return WaitAsync(entry, token);
    }

    private async Task<IDisposable> WaitAsync(LinkedListNode<TaskCompletionSource<IDisposable>> entry, CancellationToken token)
    {
        using var registration = token.Register(() =>
        {
            lock (_gate)
            {
                if (entry.List is null) return;
                _waiting.Remove(entry);
                entry.Value.SetCanceled(token);
            }
        });
        return await entry.Value.Task.ConfigureAwait(false);
    }

    private void Release()
    {
        lock (_gate) { _active--; AdmitWaiting(); }
    }

    private void AdmitWaiting()
    {
        while (_active < _limit && _waiting.First is { } entry)
        {
            _waiting.RemoveFirst();
            _active++;
            entry.Value.SetResult(new Lease(this));
        }
    }

    private sealed class Lease(FileTransferSlots slots) : IDisposable
    {
        private FileTransferSlots? _owner = slots;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
    }
}
