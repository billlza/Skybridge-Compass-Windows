using System.Security.Cryptography;

namespace Skybridge.WinClient.Services.RemoteControl;

internal sealed record RemoteClipboardRequest(RemoteClipboardHub Hub, CancellationToken Permission);

/// <summary>One desktop, one owner across both roles. A settings change retires every outstanding request.</summary>
internal sealed class RemoteClipboardHub(IRemoteClipboardPort port, bool enabled, Func<bool>? currentAccount = null)
{
    private CancellationTokenSource? _permission = enabled ? new() : null;
    internal IRemoteClipboardPort Port { get; } = port;
    internal object Gate { get; } = new();
    private RemoteClipboardSession? _owner;
    internal long OwnershipVersion { get; private set; }
    internal RemoteClipboardSession? Owner
    {
        get => _owner;
        set
        {
            if (!ReferenceEquals(_owner, value)) ++OwnershipVersion;
            _owner = value;
        }
    }
    internal bool HasOwner { get { lock (Gate) return Owner is not null; } }
    internal bool Enabled { get { lock (Gate) return _permission is not null && currentAccount?.Invoke() != false; } }
    internal event Action? Changed;

    internal RemoteClipboardRequest Request()
    {
        lock (Gate)
        {
            if (_permission is null || currentAccount?.Invoke() == false) throw new NotSupportedException("Clipboard sharing is disabled on this device.");
            return new(this, _permission.Token);
        }
    }

    internal bool Allows(RemoteClipboardRequest request)
    {
        lock (Gate) return request.Hub == this && _permission?.Token == request.Permission && currentAccount?.Invoke() != false;
    }

    internal void SetEnabled(bool value)
    {
        CancellationTokenSource? retired;
        lock (Gate)
        {
            if (value == (_permission is not null)) return;
            retired = _permission;
            _permission = value ? new() : null;
            ++OwnershipVersion;
            Owner = null;
        }
        try { retired?.Cancel(); }
        finally { retired?.Dispose(); }
        Changed?.Invoke();
    }
}

/// <summary>Clipboard authority follows the same acknowledged lease as desktop input.</summary>
internal sealed class RemoteClipboardSession(
    Func<RemoteClipboardPayload, Guid, Action, CancellationToken, Task> publish,
    Func<Guid, Action?, bool> withAuthority)
{
    internal RemoteClipboardSession(IProductHandshakeTransport transport, RemoteControlSecureSession secure,
        Func<Guid, Action?, bool> authority) : this(async (data, lease, requireCurrent, token) =>
    {
        var plaintext = RemoteControlWire.EncodeMessage("clipboard", data, lease);
        try
        {
            ReadOnlyMemory<byte> Prepare()
            {
                requireCurrent();
                var packet = secure.Seal(plaintext, RemoteControlSecurePacketType.Control);
                requireCurrent();
                return packet;
            }
            if (transport is TcpProductControlTransport tcp)
                await tcp.SendAdmittedAsync(Prepare, token).ConfigureAwait(false);
            else
                await transport.SendAsync(Prepare(), token).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }, authority) { }

    internal RemoteClipboardSession(WebRtcDesktopLink link, Func<Guid, Action?, bool> authority)
        : this((data, _, requireCurrent, token) => link.SendControlAsync("clipboard", data, token, requireCurrent), authority) { }

    private sealed class Grant(Guid lease, uint sequence)
    {
        internal readonly Guid Lease = lease;
        internal uint Sequence = sequence;
        internal byte[]? LastDigest;
    }

    private static readonly TimeSpan IoLimit = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _io = new(1, 1);
    private RemoteClipboardRequest? _request;
    private Grant? _grant;
    private CancellationTokenSource? _lifetime;
    private Task? _worker;

    internal async Task RunAsync(Func<CancellationToken, Task> receive, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _lifetime = lifetime;
        Exception? readError = null;
        try { await receive(lifetime.Token).ConfigureAwait(false); }
        catch (Exception error)
        {
            readError = error;
            throw;
        }
        finally
        {
            Suspend();
            await lifetime.CancelAsync().ConfigureAwait(false);
            if (_worker is not null)
            {
                try { await _worker.ConfigureAwait(false); }
                catch (Exception failure) when (readError is not null and not OperationCanceledException)
                { throw new AggregateException("The desktop reader and clipboard both failed.", readError, failure); }
            }
        }
    }

    internal void Request(RemoteClipboardRequest request)
    {
        if (_request is not null || !request.Hub.Allows(request))
            throw new InvalidOperationException("Start a new connection to authorize clipboard sharing.");
        _request = request;
        _worker = WatchAsync(request, _lifetime ?? throw new InvalidOperationException("The session has not started."));
    }

    internal void Activate(Guid lease)
    {
        if (_request is not { } request) return;
        var hub = request.Hub;
        lock (hub.Gate)
        {
            if (!hub.Allows(request) || _lifetime?.IsCancellationRequested != false)
                throw new InvalidOperationException("Clipboard sharing permission has expired.");
            if (_grant?.Lease == lease) return;
            if (hub.Owner is not null && hub.Owner != this)
                throw new InvalidOperationException("Another session is sharing this clipboard.");
            // Establish the baseline at the actual grant, never on window open,
            // authentication, observer approval or the first timer tick.
            if (!withAuthority(lease, () => Volatile.Write(ref _grant, new(lease, hub.Port.Sequence))))
                throw new InvalidOperationException("Clipboard sharing requires the current input lease.");
            hub.Owner = this;
        }
    }

    internal void Suspend()
    {
        if (_request is not { } request) return;
        lock (request.Hub.Gate)
        {
            if (request.Hub.Owner == this) request.Hub.Owner = null;
            Volatile.Write(ref _grant, null);
        }
    }

    private bool Current(Grant grant, Action? action = null)
    {
        if (_request is not { } request) return false;
        lock (request.Hub.Gate)
        {
            return _grant == grant && request.Hub.Owner == this && request.Hub.Allows(request) &&
                _lifetime?.IsCancellationRequested == false && withAuthority(grant.Lease, action);
        }
    }

    internal bool Active => Volatile.Read(ref _grant) is { } grant && Current(grant);

    internal async Task ReceiveAsync(ReadOnlyMemory<byte> payload, Guid lease, CancellationToken token)
    {
        if (_request is not { } request || Volatile.Read(ref _grant) is not { } grant ||
            lease != grant.Lease || !Current(grant)) return;
        using var data = RemoteControlWire.Decode<RemoteClipboardPayload>(payload);
        data.Validate();
        var digest = data.Digest();
        await _io.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!Current(grant) || (grant.LastDigest is { } last && digest.AsSpan().SequenceEqual(last))) return;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(IoLimit);
            await request.Hub.Port.WriteAsync(data, write => Current(grant, () =>
            {
                budget.Token.ThrowIfCancellationRequested();
                write();
                grant.Sequence = request.Hub.Port.Sequence;
                grant.LastDigest = digest;
            }), budget.Token).ConfigureAwait(false);
        }
        finally { _io.Release(); }
    }

    private async Task WatchAsync(RemoteClipboardRequest request, CancellationTokenSource lifetime)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, request.Permission);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(linked.Token).ConfigureAwait(false))
            {
                if (Volatile.Read(ref _grant) is not { } grant || !Current(grant)) continue;
                await _io.WaitAsync(linked.Token).ConfigureAwait(false);
                try { await PublishChangeAsync(request.Hub.Port, grant, linked.Token).ConfigureAwait(false); }
                finally { _io.Release(); }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            // A disabled setting or failed native operation must not leave the UI
            // advertising a live clipboard. Wake and join the sole receive loop.
            await lifetime.CancelAsync().ConfigureAwait(false);
            if (request.Permission.IsCancellationRequested)
                throw new InvalidOperationException("Clipboard sharing was disabled. Reconnect without sharing.", error);
            throw new IOException("The shared clipboard stopped. Reconnect to authorize sharing again.", error);
        }
    }

    private async Task PublishChangeAsync(IRemoteClipboardPort port, Grant grant, CancellationToken token)
    {
        uint sequence = 0;
        if (!Current(grant, () => sequence = port.Sequence) || sequence == grant.Sequence) return;
        if (sequence == 0 || grant.Sequence == 0)
        {
            grant.Sequence = sequence;
            return;
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(IoLimit);
        using var data = await port.ReadAsync(sequence, () => Current(grant), budget.Token).ConfigureAwait(false);
        if (!Current(grant) || sequence != port.Sequence) return;
        grant.Sequence = sequence;
        if (data is null) return; // Excluded or unsupported native format.
        data.Validate();
        var digest = data.Digest();
        if (grant.LastDigest is { } last && last.AsSpan().SequenceEqual(digest)) return;
        try
        {
            await publish(data, grant.Lease, () =>
            {
                if (!Current(grant) || sequence != port.Sequence) throw new ClipboardGrantChangedException();
            }, token).ConfigureAwait(false);
            grant.LastDigest = digest;
        }
        catch (ClipboardGrantChangedException)
        {
            // Admission ran before any frame bytes were written. Discard the
            // superseded change. The next owner starts with its own baseline.
            return;
        }
    }

    private sealed class ClipboardGrantChangedException : Exception;
}
