using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Skybridge.WinClient.Services.FileTransfer;

/// <summary>Bounded receiver for peers admitted by the application's existing device-session owner.</summary>
[SupportedOSPlatform("windows10.0.19041")]
internal sealed class ClassicFileTransferListener : IAsyncDisposable
{
    private readonly Func<string, LanProductControlSession> _resolveSession;
    private readonly string _destination;
    private readonly Func<ClassicFileMetadata, string, CancellationToken, Task<bool>> _approve;
    private readonly IProgress<ClassicFileTransferProgress> _progress;
    private readonly Action<ClassicFileMetadata?, ClassicFileTransferResult?, Exception?> _completed;
    private readonly TcpListener _listener;
    private readonly Action? _requireCurrent;
    private readonly PublishReceivedFile? _publish;
    private readonly Func<bool>? _keepAwake;
    private readonly FileTransferSlots? _slots;
    private readonly CancellationTokenSource _lifetime;
    private readonly Task _run;

    internal ClassicFileTransferListener(Func<string, LanProductControlSession> resolveSession, string destination,
        Func<ClassicFileMetadata, string, CancellationToken, Task<bool>> approve, IProgress<ClassicFileTransferProgress> progress,
        Action<ClassicFileMetadata?, ClassicFileTransferResult?, Exception?> completed, CancellationToken cancellationToken, IPAddress? localAddress = null,
        Action? requireCurrent = null, PublishReceivedFile? publish = null, Func<bool>? keepAwake = null, FileTransferSlots? slots = null)
    {
        _resolveSession = resolveSession; _destination = destination; _approve = approve; _progress = progress; _completed = completed;
        _listener = new(localAddress ?? IPAddress.IPv6Any, 0);
        _requireCurrent = requireCurrent;
        _publish = publish;
        _keepAwake = keepAwake;
        _slots = slots;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            if (localAddress is null) _listener.Server.DualMode = true;
            _listener.Start(4);
            Port = checked((ushort)((IPEndPoint)_listener.LocalEndpoint).Port);
            _run = RunAsync();
        }
        catch { _listener.Stop(); _lifetime.Dispose(); throw; }
    }

    internal ushort Port { get; }
    internal TcpListener BoundListener => _listener;
    internal Task Completion => _run;

    private async Task RunAsync()
    {
        var workers = new List<Task>(FileTransferSlots.Maximum);
        try
        {
            while (true)
            {
                if (workers.Count == FileTransferSlots.Maximum)
                {
                    var finished = await Task.WhenAny(workers).ConfigureAwait(false);
                    await finished.ConfigureAwait(false);
                    workers.Remove(finished);
                }
                var client = await _listener.AcceptTcpClientAsync(_lifetime.Token).ConfigureAwait(false);
                workers.Add(ReceiveOneAsync(client));
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally
        {
            _lifetime.Cancel();
            _listener.Stop();
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
    }

    private async Task ReceiveOneAsync(TcpClient client)
    {
        using (client)
        {
            ClassicFileMetadata? metadata = null;
            try
            {
                var stream = client.GetStream();
                var first = await ClassicFileTransferOperation.ReadAsync(stream, TimeSpan.FromSeconds(5), _lifetime.Token).ConfigureAwait(false);
                if (first.Type != ClassicFileFrameType.Metadata) throw new InvalidDataException("A new file connection must start with metadata.");
                metadata = ClassicFileTransferWire.Decode<ClassicFileMetadata>(first.Payload);
                ClassicFileTransferWire.ValidateMetadata(metadata);
                var address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address
                    ?? throw new IOException("The incoming file connection has no IP endpoint.");
                var session = _resolveSession(metadata.SenderDeviceId
                    ?? throw new InvalidDataException("The incoming file has no authenticated sender identity."));
                _requireCurrent?.Invoke();
                if (_requireCurrent != null && (session.LocalIdentity.FileTransferPort != Port ||
                    session.LocalIdentity.Capabilities?.Contains("file_transfer", StringComparer.Ordinal) != true))
                    throw new InvalidDataException("The sender has no ordinary file session on this receiver.");
                var key = session.AuthorizeIncomingTransfer(metadata, address);
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, session.Lifetime);
                try
                {
                    using var approval = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
                    approval.CancelAfter(TimeSpan.FromSeconds(45));
                    IDisposable? admitted = null;
                    if (_slots is not null)
                    {
                        try { admitted = await _slots.AcquireAsync(approval.Token).ConfigureAwait(false); }
                        catch (Exception error) when (error is IOException || (error is OperationCanceledException && !operation.IsCancellationRequested))
                        {
                            await ClassicFileTransferOperation.SendReceiptAsync(stream,
                                new(metadata.TransferId, false, 0, 2, Error: "The receiver's transfer queue is busy."), key, operation.Token).ConfigureAwait(false);
                            throw;
                        }
                    }
                    using var slot = admitted;
                    operation.Token.ThrowIfCancellationRequested();
                    var accepted = await _approve(metadata, _destination, approval.Token).ConfigureAwait(false);
                    if (!accepted)
                    {
                        await ClassicFileTransferOperation.SendReceiptAsync(stream,
                            new(metadata.TransferId, false, 0, 2, Error: "The receiver declined this file."), key, operation.Token).ConfigureAwait(false);
                        throw new ClassicFileTransferRejectedException("The incoming file was declined.");
                    }
                    using var power = WindowsPowerKeepAwake.ForFileTransfer(_keepAwake?.Invoke() == true);
                    var result = await ClassicFileTransferReceiver.ReceiveAsync(stream, metadata, key,
                        _destination, _progress, operation.Token, _requireCurrent, _publish).ConfigureAwait(false);
                    _completed(metadata, result, null);
                }
                finally { CryptographicOperations.ZeroMemory(key); }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception failure) { _completed(metadata, null, failure); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        try { await _run.ConfigureAwait(false); }
        finally { _listener.Stop(); _lifetime.Dispose(); }
    }
}
