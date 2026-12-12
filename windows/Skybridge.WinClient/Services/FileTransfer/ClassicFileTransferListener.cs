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
    private readonly ClassicFileCheckpoints _checkpoints = ClassicFileCheckpoints.ForCurrentUser();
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
                ClassicResumeRequest? request = null;
                if (first.Type == ClassicFileFrameType.ResumeRequest)
                    request = ClassicFileTransferWire.Decode<ClassicResumeRequest>(first.Payload);
                else if (first.Type == ClassicFileFrameType.Metadata)
                {
                    metadata = ClassicFileTransferWire.Decode<ClassicFileMetadata>(first.Payload);
                    ClassicFileTransferWire.ValidateMetadata(metadata);
                }
                else throw new InvalidDataException("Expected file metadata or a resume request.");
                var address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address
                    ?? throw new IOException("The incoming file connection has no IP endpoint.");
                var session = _resolveSession(request?.SenderDeviceId ?? metadata?.SenderDeviceId
                    ?? throw new InvalidDataException("The incoming file has no authenticated sender identity."));
                void RequireCurrent()
                {
                    _requireCurrent?.Invoke();
                    if (!session.IsReady || !ReferenceEquals(session, _resolveSession(session.PeerDeviceId)))
                        throw new InvalidOperationException("The incoming file session expired.");
                    if (_requireCurrent != null && (session.LocalIdentity.FileTransferPort != Port ||
                        session.LocalIdentity.Capabilities?.Contains("file_transfer", StringComparer.Ordinal) != true))
                        throw new InvalidDataException("The sender has no ordinary file session on this receiver.");
                }
                RequireCurrent();
                var key = request != null ? session.AuthorizeIncomingResume(request, address) :
                    session.AuthorizeIncomingTransfer(metadata!, address);
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, session.Lifetime);
                try
                {
                    using var approval = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
                    approval.CancelAfter(TimeSpan.FromSeconds(request == null ? 60 : 10));
                    ClassicPrefixRecord? retained = null;
                    long accepted = 0;
                    async Task Reject(string reason, bool denied = false)
                    {
                        if (request != null)
                            await ClassicFileTransferReceiver.SendResumeDecisionAsync(stream, request.TransferId, 0, reason, key, operation.Token).ConfigureAwait(false);
                        else if (metadata!.ApprovalProtocol != null)
                            await ClassicFileTransferReceiver.SendApprovalAsync(stream, metadata, denied ? "denied" : "unavailable", key, operation.Token).ConfigureAwait(false);
                        else
                            await ClassicFileTransferOperation.SendReceiptAsync(stream, new(metadata.TransferId, false, 0, 2, Error: reason),
                                key, operation.Token).ConfigureAwait(false);
                    }
                    IDisposable? admitted = null;
                    if (_slots is not null)
                    {
                        try { admitted = await _slots.AcquireAsync(approval.Token).ConfigureAwait(false); }
                        catch (Exception error) when (error is IOException || (error is OperationCanceledException && !operation.IsCancellationRequested))
                        {
                            await Reject("The receiver's transfer queue is busy.").ConfigureAwait(false);
                            throw;
                        }
                    }
                    using var slot = admitted;
                    operation.Token.ThrowIfCancellationRequested();
                    var id = request?.TransferId ?? metadata!.TransferId;
                    ClassicFileCheckpoints.Lease? lease = null;
                    try { lease = _checkpoints.Acquire(ClassicCheckpointOwner.From(session, _destination), id); }
                    catch (IOException)
                    {
                        await Reject("resume_destination_unavailable").ConfigureAwait(false);
                        throw;
                    }
                    using var checkpoint = lease;
                    try
                    {
                        retained = checkpoint.Load();
                        if (request != null)
                        {
                            if (retained == null || retained.Metadata.SenderDeviceId != request.SenderDeviceId)
                                throw new InvalidDataException("No approved file checkpoint exists for this sender.");
                            ClassicFileTransferWire.ValidateOffset(request.ResumeOffset, retained.Metadata);
                            accepted = Math.Min(request.ResumeOffset, retained.Bytes);
                            metadata = ClassicFileTransferWire.Authenticate(retained.Metadata, key);
                        }
                        else if (retained != null)
                            throw new InvalidDataException("This file already has a retained checkpoint. Resume it by ID.");
                    }
                    catch (Exception error) when (error is InvalidDataException or IOException or CryptographicException or System.Text.Json.JsonException)
                    {
                        await Reject("resume_state_unavailable").ConfigureAwait(false);
                        throw;
                    }
                    if (request == null)
                    {
                        bool approved;
                        try { approved = await _approve(metadata!, _destination, approval.Token).ConfigureAwait(false); }
                        catch (Exception) when (!operation.IsCancellationRequested)
                        {
                            await Reject("File approval is unavailable.").ConfigureAwait(false);
                            throw;
                        }
                        if (!approved)
                        {
                            await Reject("The receiver declined this file.", true).ConfigureAwait(false);
                            throw new ClassicFileTransferRejectedException("The incoming file was declined.");
                        }
                    }
                    RequireCurrent();
                    using var power = WindowsPowerKeepAwake.ForFileTransfer(_keepAwake?.Invoke() == true);
                    var result = await ClassicFileTransferReceiver.ReceiveAsync(stream, metadata!, key,
                        _destination, _progress, operation.Token, RequireCurrent, _publish, checkpoint, retained, accepted,
                        new ClassicReceiveOwner(_lifetime.Token, () => session.TransportInterrupted, _requireCurrent)).ConfigureAwait(false);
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
