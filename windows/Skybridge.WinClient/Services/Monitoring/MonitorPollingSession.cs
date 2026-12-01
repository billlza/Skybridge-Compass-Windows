namespace Skybridge.WinClient.Services;

/// <summary>Owned by the window's synchronization context. Only one provider read can be in flight.</summary>
internal sealed class MonitorPollingSession(
    ISystemMonitorWorkspaceClient client,
    Action<SystemMonitorWorkspaceSnapshot> publish,
    Action changed,
    Action<Exception> failed)
{
    private CancellationTokenSource? _session;
    private Task _worker = Task.CompletedTask;
    private Task<SystemMonitorWorkspaceActionResult?> _transition = Task.FromResult<SystemMonitorWorkspaceActionResult?>(null);
    private bool _enabled;
    public bool IsSampling { get; private set; }
    private TimeSpan _interval;
    private SystemMonitorWorkspaceActionResult? _lastStop;

    public Task<SystemMonitorWorkspaceActionResult?> Configure(bool enabled, TimeSpan interval)
    {
        if (_enabled == enabled && (!enabled || _interval == interval)) return _transition;
        _enabled = enabled;
        _interval = interval;
        _session?.Cancel();
        var source = new CancellationTokenSource();
        _session = source;
        var ready = new TaskCompletionSource<SystemMonitorWorkspaceActionResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _transition = ready.Task;
        _worker = RunAsync(_worker, enabled, interval, source, ready);
        return ready.Task;
    }

    private async Task RunAsync(Task previous, bool enabled, TimeSpan interval, CancellationTokenSource source,
        TaskCompletionSource<SystemMonitorWorkspaceActionResult?> ready)
    {
        bool owns = false;
        try
        {
            await previous;
            if (!enabled || source.IsCancellationRequested) { ready.TrySetResult(_lastStop); return; }
            var start = await client.BuildStartMonitoringActionAsync();
            owns = client.CanStopMonitoring();
            IsSampling = owns;
            changed();
            ready.TrySetResult(start);
            while (owns && !source.IsCancellationRequested)
            {
                var snapshot = await client.BuildReadOnlySnapshotAsync();
                if (source.IsCancellationRequested) break;
                publish(snapshot);
                await Task.Delay(interval, source.Token);
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error)
        {
            ready.TrySetException(error);
            if (!source.IsCancellationRequested) failed(error);
        }
        finally
        {
            try
            {
                if (owns)
                {
                    _lastStop = await client.BuildStopMonitoringActionAsync();
                    IsSampling = false;
                    changed();
                }
            }
            catch (Exception error) { ready.TrySetException(error); failed(error); }
            finally
            {
                if (ReferenceEquals(_session, source)) { _session = null; _enabled = false; }
                source.Dispose();
                ready.TrySetResult(null);
            }
        }
    }

    public async Task StopAsync()
    {
        await Configure(false, _interval);
        await _worker;
    }
}
