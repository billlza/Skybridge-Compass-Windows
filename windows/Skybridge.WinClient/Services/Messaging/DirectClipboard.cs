using System.Text.Json.Serialization;
using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.Services.Messaging;

// The authenticated P2P carrier has a smaller budget and different date and
// field names than the remote-desktop channel. No URLs or file lists here.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DirectClipboardPayload(string MimeType,
    [property: JsonPropertyName("dataBase64")] byte[] Data, double SentAt)
{
    internal const int MaximumBytes = 750 * 1024;
    public override string ToString() => "Direct clipboard";

    internal static DirectClipboardPayload FromLocal(RemoteClipboardPayload local)
    {
        local.Validate();
        if (local.Data.Length > MaximumBytes || local.MimeType == "text/uri-list")
            throw new InvalidDataException("Unsupported direct clipboard type or size.");
        return new(local.MimeType, local.Data, LanProductControlMessages.Timestamp(DateTimeOffset.UtcNow));
    }

    internal static RemoteClipboardPayload Decode(LanControlMessage frame)
    {
        if (frame.Kind != LanControlMessageKind.Clipboard) throw new InvalidDataException("Expected a clipboard payload.");
        var wire = LanProductControlMessages.Payload<DirectClipboardPayload>(frame);
        var data = new RemoteClipboardPayload(wire.MimeType, wire.Data, wire.SentAt);
        try
        {
            data.Validate();
            if (data.Data.Length > MaximumBytes || data.MimeType == "text/uri-list" ||
                frame.Payload.GetProperty("dataBase64").GetString() != Convert.ToBase64String(data.Data))
                throw new InvalidDataException("Invalid direct clipboard payload.");
            return data;
        }
        catch
        {
            data.Dispose();
            throw;
        }
    }
}

// One native port per desktop. Remote-control ownership always preempts direct
// sharing. On every change of owner, baseline the current generation without
// exporting it. Only subsequent local changes can leave this machine.
internal sealed class DirectClipboard : IAsyncDisposable
{
    internal sealed record Route(LanProductControlSession Session, FollowApproval Approval)
    {
        internal bool Current => Session.IsReady && !Session.IsUsb &&
            Approval.Mode == FollowMode.ConnectWithClipboard && Approval.Current && Session.OwnsMessages(Approval.Mailbox);
    }

    private readonly RemoteClipboardHub _hub;
    private readonly Func<bool> _localSource;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Task _worker;
    private Route[] _routes = [];
    private readonly Queue<(Route Source, LanControlMessage Frame, long Version, uint Sequence)> _pending = new();
    private long _version;
    private long _desktopVersion;
    private uint _sequence;
    private uint? _remoteSequence;
    private byte[]? _last;
    private int _attempts;
    private uint _attempted;

    internal DirectClipboard(RemoteClipboardHub hub, Func<bool> localSource)
    {
        _hub = hub;
        _localSource = localSource;
        _worker = Task.Run(RunAsync);
    }

    private void Baseline()
    {
        ++_version;
        _desktopVersion = _hub.OwnershipVersion;
        _pending.Clear();
        _remoteSequence = null;
        _last = null;
        _attempts = 0;
        _sequence = _routes.Length == 0 ? 0 : _hub.Port.Sequence;
    }

    internal void Replace(IEnumerable<Route> routes)
    {
        lock (_hub.Gate)
        {
            Route[] next = _hub.Enabled ? routes.Where(r => r.Current).OrderBy(r => r.Session.SessionId).ToArray() : [];
            if (_routes.Length == next.Length && _routes.Zip(next).All(pair =>
                pair.First.Session == pair.Second.Session && pair.First.Approval.Version == pair.Second.Approval.Version &&
                ReferenceEquals(pair.First.Approval.Mailbox.Owner, pair.Second.Approval.Mailbox.Owner))) return;
            foreach (var route in _routes) route.Session.UseDirectClipboard(null);
            _routes = next;
            Baseline();
            foreach (var route in next) route.Session.UseDirectClipboard(this);
            if (_wake.CurrentCount == 0) _wake.Release();
        }
    }

    private bool Admitted(long version) => _version == version && !_lifetime.IsCancellationRequested &&
        _desktopVersion == _hub.OwnershipVersion && _hub.Enabled && !_hub.HasOwner;

    internal void Offer(LanProductControlSession session, LanControlMessage frame)
    {
        lock (_hub.Gate)
        {
            if (!Admitted(_version)) return;
            var match = Array.Find(_routes, r => r.Session == session);
            if (match is null || !match.Current) return;
            if (_pending.Count == 4)
            {
                WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "clipboard", "Direct clipboard queue full. Update declined.");
                return;
            }
            _pending.Enqueue((match, frame, _version, _hub.Port.Sequence));
            if (_wake.CurrentCount == 0) _wake.Release();
        }
    }

    private async Task RunAsync()
    {
        var token = _lifetime.Token;
        while (!token.IsCancellationRequested)
        {
            int wait;
            lock (_hub.Gate) wait = _routes.Length == 0 ? Timeout.Infinite : _pending.Count == 0 ? 500 : 0;
            await _wake.WaitAsync(wait, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                budget.CancelAfter(TimeSpan.FromSeconds(5));
                await TransferAsync(budget.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                (DeviceMailbox.IsStoreFailure(error) || error is OperationCanceledException or TimeoutException or
                    System.Net.Sockets.SocketException or System.Runtime.InteropServices.COMException or ArgumentException))
            {
                WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "clipboard", $"Direct clipboard transfer stopped ({error.GetType().Name}).");
            }
        }
    }

    private async Task TransferAsync(CancellationToken token)
    {
        (Route Source, LanControlMessage Frame, long Version, uint Sequence)? incoming = null;
        long version;
        uint sequence;
        Route[] destinations;
        lock (_hub.Gate)
        {
            if (_desktopVersion != _hub.OwnershipVersion) Baseline();
            if (_routes.Length == 0 || !Admitted(_version)) return;
            if (_pending.TryDequeue(out var item)) incoming = item;
            version = _version;
            sequence = _hub.Port.Sequence;
            destinations = _routes;
            if (incoming is null)
            {
                if (sequence == _sequence || sequence == 0) return;
                _remoteSequence = null;
                if (_attempted != sequence) { _attempted = sequence; _attempts = 0; }
                if (_attempts >= 3 || _localSource() || !destinations.Any(d => d.Current))
                {
                    _sequence = sequence;
                    _last = null;
                    return;
                }
                ++_attempts;
            }
        }

        if (incoming is { } received)
        {
            using var payload = DirectClipboardPayload.Decode(received.Frame);
            byte[] hash = payload.Digest();
            lock (_hub.Gate)
                if ((received.Sequence != sequence && sequence != _remoteSequence) || !received.Source.Current ||
                    (sequence == _sequence && _last is not null && hash.AsSpan().SequenceEqual(_last))) return;
            await _hub.Port.WriteAsync(payload, write =>
            {
                lock (_hub.Gate)
                {
                    if (token.IsCancellationRequested || !Admitted(received.Version) ||
                        !received.Source.Current || sequence != _hub.Port.Sequence) return false;
                    write();
                    _sequence = _hub.Port.Sequence;
                    _remoteSequence = _sequence;
                    _last = hash;
                    return true;
                }
            }, token).ConfigureAwait(false);
            return;
        }

        bool Current()
        {
            lock (_hub.Gate) return !token.IsCancellationRequested && Admitted(version) && sequence == _hub.Port.Sequence &&
                !_localSource() && destinations.Any(d => d.Current);
        }
        using var local = await _hub.Port.ReadAsync(sequence, Current, token).ConfigureAwait(false);
        if (!Current()) return;
        var digest = local?.Digest();
        if (local is not null && digest is not null)
        {
            lock (_hub.Gate)
            {
                if (!Current()) return;
                if (_last is not null && digest.AsSpan().SequenceEqual(_last))
                {
                    _sequence = sequence;
                    return;
                }
            }
            var message = DirectClipboardPayload.FromLocal(local);
            await Task.WhenAll(destinations.Where(d => d.Current).Select(d =>
                d.Session.SubmitClipboardAsync(d.Approval, this, message, Current, token))).ConfigureAwait(false);
        }
        lock (_hub.Gate)
        {
            if (!Current()) return;
            _sequence = sequence;
            _last = digest;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Replace([]);
        _lifetime.Cancel();
        try { await _worker.ConfigureAwait(false); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        finally
        {
            _wake.Dispose();
            _lifetime.Dispose();
        }
    }
}
