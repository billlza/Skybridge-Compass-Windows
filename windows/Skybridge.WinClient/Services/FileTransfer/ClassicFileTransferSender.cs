using System.Buffers;
using System.Security.Cryptography;

namespace Skybridge.WinClient.Services.FileTransfer;

internal static class ClassicFileTransferSender
{
    internal static async Task<ClassicFileTransferResult> SendToRecipientAsync(LanProductControlSession session,
        LanFileRecipient recipient, string transferId, string path, IProgress<ClassicFileTransferProgress>? progress, CancellationToken token,
        FileSendSettings? settings = null, ClassicSendAttempt? continuation = null)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, session.Lifetime, session.RequireFileRecipient(recipient));
        if (continuation is { HasPrefix: true } && !recipient.SupportsResume)
            throw new InvalidOperationException("The selected connection cannot resume this transfer.");
        var key = session.AuthorizeFileTransfer(recipient, transferId);
        try
        {
            var options = settings ?? new FileSendSettings(ClassicFileTransferWire.MaximumChunkBytes, 0);
            var retries = recipient.SupportsResume && continuation != null ? options.AutomaticResumeAttempts : 0;
            for (var retry = 0; ; retry++)
            {
                operation.Token.ThrowIfCancellationRequested();
                session.RequireFileRecipient(recipient);
                if (continuation?.Original is { } original && original.ChunkSize != options.ChunkBytes)
                    options = new FileSendSettings(original.ChunkSize, options.BytesPerSecond / (1024 * 1024), false);
                await using var prepared = await PrepareAsync(path, transferId, session.LocalIdentity, key,
                    operation.Token, options, recipient.SupportsApproval, continuation).ConfigureAwait(false);
                try
                {
                    using var connecting = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
                    connecting.CancelAfter(TimeSpan.FromSeconds(10));
                    await using var channel = await session.OpenFileChannelAsync(recipient, connecting.Token).ConfigureAwait(false);
                    session.RequireFileRecipient(recipient);
                    return await SendAsync(channel, prepared, key, progress, operation.Token).ConfigureAwait(false);
                }
                catch (Exception failure) when (retry < retries && CanResume(failure, continuation, prepared.Metadata, operation.Token))
                {
                    // The receiver must finish suspending its prefix before the new connection claims it.
                    progress?.Report(new(transferId, prepared.Metadata.FileName, continuation!.Offered, prepared.Metadata.FileSize, false,
                        $"Reconnecting · {retry + 1}/{retries}"));
                    await Task.Delay(TimeSpan.FromMilliseconds(500 << Math.Min(retry, 3)), operation.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException failure) when (session.TransportInterrupted && continuation is { HasPrefix: true })
        {
            // A new MAIN session needs explicit selection. Never reconnect with retired keys.
            throw new ClassicFilePausedException(continuation.Offered, failure);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static bool CanResume(Exception error, ClassicSendAttempt? attempt, ClassicFileMetadata metadata, CancellationToken token) =>
        !token.IsCancellationRequested && attempt is { HasPrefix: true, PauseRequested: false } &&
        attempt.Offered < metadata.FileSize && ClassicFileTransferOperation.Interrupted(error);

    internal static async Task<PreparedFile> PrepareAsync(string sourcePath, string transferId,
        LanProductIdentity localIdentity, ReadOnlyMemory<byte> key, CancellationToken cancellationToken, FileSendSettings? settings = null,
        bool requireApproval = false, ClassicSendAttempt? continuation = null)
    {
        // Keep this descriptor for hashing and transmission. Windows denies writers
        // for its lifetime; the second digest also detects changed Unix test sources.
        var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            var length = source.Length;
            if (length > ClassicFileTransferWire.MaximumFileBytes)
                throw new InvalidDataException("This file exceeds the supported 2 GiB transfer limit.");
            var hash = ClassicFileTransferOperation.Hash(await SHA256.HashDataAsync(source, cancellationToken).ConfigureAwait(false));
            if (source.Position != length || source.Length != length) throw new IOException("The selected file changed during preparation.");
            source.Position = 0;
            var metadata = ClassicFileTransferWire.Authenticate(new ClassicFileMetadata(transferId, Path.GetFileName(sourcePath),
                length, hash, settings?.ChunkBytes ?? ClassicFileTransferWire.MaximumChunkBytes, ClassicFileTransferWire.SecurityVersion,
                SenderDeviceId: localIdentity.DeviceId, SenderDeviceName: localIdentity.DeviceName,
                SenderPlatform: localIdentity.Platform, SenderOSVersion: localIdentity.OsVersion,
                SenderModelName: localIdentity.ModelName, SenderChip: localIdentity.Chip,
                ApprovalProtocol: requireApproval ? ClassicFileTransferWire.ApprovalProtocol : null), key.Span);
            continuation?.CheckSource(metadata);
            return new(source, metadata, settings?.BytesPerSecond ?? 0, continuation);
        }
        catch (Exception failure)
        {
            try { await source.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException("File preparation and descriptor cleanup failed.", failure, cleanup); }
            throw;
        }
    }

    internal static async Task<ClassicFileTransferResult> SendAsync(Stream network, PreparedFile prepared,
        ReadOnlyMemory<byte> key, IProgress<ClassicFileTransferProgress>? progress, CancellationToken cancellationToken)
    {
        prepared.BeginSending();
        var source = prepared.Source;
        var metadata = prepared.Metadata;
        ClassicFileTransferWire.Verify(metadata, key.Span);
        long offset = 0;
        if (prepared.Attempt is { HasPrefix: true } checkpoint)
        {
            var request = ClassicFileTransferWire.ResumeRequest(metadata, checkpoint.Offered, key.Span);
            await ClassicFileTransferOperation.WriteAsync(network, ClassicFileFrameType.ResumeRequest,
                ClassicFileTransferWire.Encode(request), cancellationToken).ConfigureAwait(false);
            var response = await ClassicFileTransferOperation.ReadAsync(network, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            if (response.Type != ClassicFileFrameType.ResumeAck) throw new InvalidDataException("Expected a resume acknowledgement.");
            offset = ClassicFileTransferWire.Verify(ClassicFileTransferWire.Decode<ClassicResumeAck>(response.Payload),
                metadata, checkpoint.Offered, key.Span);
            checkpoint.Accepted(offset);
            progress?.Report(new(metadata.TransferId, metadata.FileName, offset, metadata.FileSize, false, $"Resumed · {offset:N0} B"));
        }
        else
        {
            await ClassicFileTransferOperation.WriteAsync(network, ClassicFileFrameType.Metadata,
                ClassicFileTransferWire.Encode(metadata), cancellationToken).ConfigureAwait(false);
            if (metadata.ApprovalProtocol != null)
            {
                var response = await ClassicFileTransferOperation.ReadAsync(network, TimeSpan.FromSeconds(90), cancellationToken).ConfigureAwait(false);
                if (response.Type != ClassicFileFrameType.Approval) throw new InvalidDataException("Expected file approval before sending content.");
                ClassicFileTransferWire.Verify(ClassicFileTransferWire.Decode<ClassicFileApproval>(response.Payload), metadata, key.Span);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int attemptedCompletion = 0;
        var replyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt = ReadReceiptAsync(network, metadata, key, lifetime.Token, replyStarted,
            () => Volatile.Read(ref attemptedCompletion) != 0);
        async Task SettlePauseAsync()
        {
            // Give an in-flight rejection a bounded opportunity to arrive before EOF.
            // Silence never confirms a prefix. Only the next authenticated ResumeAck can.
            var window = Task.Delay(TimeSpan.FromMilliseconds(250), lifetime.Token);
            await Task.WhenAny(replyStarted.Task, receipt, window).ConfigureAwait(false);
            lifetime.Token.ThrowIfCancellationRequested();
            if (replyStarted.Task.IsCompleted || receipt.IsCompleted)
            {
                await receipt.WaitAsync(TimeSpan.FromSeconds(5), lifetime.Token).ConfigureAwait(false);
                throw new InvalidDataException("Received a successful receipt before completion.");
            }
        }
        var sending = SendChunksAsync(network, source, metadata, key, progress, new(prepared.BytesPerSecond),
            () => Interlocked.Exchange(ref attemptedCompletion, 1), SettlePauseAsync, lifetime.Token, prepared.Attempt, offset);
        try
        {
            var first = await Task.WhenAny(sending, receipt).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            await sending.ConfigureAwait(false);
            lifetime.CancelAfter(TimeSpan.FromMinutes(2));
            try { return await receipt.ConfigureAwait(false); }
            catch (OperationCanceledException failure) when (!cancellationToken.IsCancellationRequested)
            { throw new TimeoutException("The receiver did not confirm the saved file within two minutes of sending completion.", failure); }
        }
        catch (Exception failure)
        {
            lifetime.Cancel();
            var failures = new List<Exception> { failure };
            foreach (var worker in new Task[] { sending, receipt })
            {
                try { await worker.ConfigureAwait(false); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (Exception secondary) { if (!failures.Contains(secondary)) failures.Add(secondary); }
            }
            var cause = failures.Count > 1 ? new AggregateException("File transmission and peer receipt failed.", failures) : failure;
            if (Volatile.Read(ref attemptedCompletion) != 0 && !failures.Any(error => error is ClassicFileTransferRejectedException))
                throw new FileDeliveryUnconfirmedException(cause);
            if (failures.Count > 1) throw cause;
            throw;
        }
    }

    /// <summary>Owns the selected descriptor across hashing and sending, prepared before opening the peer's timed file connection.</summary>
    internal sealed class PreparedFile(FileStream source, ClassicFileMetadata metadata, double bytesPerSecond = 0, ClassicSendAttempt? attempt = null) : IAsyncDisposable
    {
        private int _sending;
        internal ClassicSendAttempt? Attempt { get; } = attempt;
        internal FileStream Source { get; } = source;
        internal double BytesPerSecond { get; } = bytesPerSecond;
        internal void BeginSending()
        {
            if (Interlocked.Exchange(ref _sending, 1) != 0) throw new InvalidOperationException("A prepared file can be transmitted only once.");
        }
        internal ClassicFileMetadata Metadata { get; } = metadata;
        public ValueTask DisposeAsync() => Source.DisposeAsync();
    }

    private static async Task SendChunksAsync(Stream network, FileStream source, ClassicFileMetadata metadata,
        ReadOnlyMemory<byte> key, IProgress<ClassicFileTransferProgress>? progress, FileSendSettings.Pacer pacer,
        Action attemptingCompletion, Func<Task> settlePause, CancellationToken cancellationToken, ClassicSendAttempt? attempt, long offset)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(metadata.ChunkSize);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            // The second digest includes the prefix, even though only the suffix goes over the wire.
            for (long cursor = 0; cursor < offset;)
            {
                var bytes = (int)Math.Min(metadata.ChunkSize, offset - cursor);
                await source.ReadExactlyAsync(buffer.AsMemory(0, bytes), cancellationToken).ConfigureAwait(false);
                digest.AppendData(buffer, 0, bytes);
                cursor += bytes;
            }
            long sent = offset;
            var index = checked((int)(offset / metadata.ChunkSize));
            while (sent < metadata.FileSize)
            {
                if (sent > 0 && attempt?.PauseRequested == true)
                {
                    await settlePause().ConfigureAwait(false);
                    throw new ClassicFilePausedException(sent);
                }
                var count = checked((int)Math.Min(metadata.ChunkSize, metadata.FileSize - sent));
                await pacer.WaitAsync(count, cancellationToken).ConfigureAwait(false);
                await source.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                digest.AppendData(buffer, 0, count);
                var chunk = ClassicFileTransferWire.SealChunk(index++, buffer.AsSpan(0, count), key.Span);
                await ClassicFileTransferOperation.WriteAsync(network, ClassicFileFrameType.Chunk,
                    ClassicFileTransferWire.Encode(chunk), cancellationToken).ConfigureAwait(false);
                sent += count;
                attempt?.RecordProgress(sent);
                progress?.Report(new(metadata.TransferId, metadata.FileName, sent, metadata.FileSize, false));
            }
            if (source.Length != metadata.FileSize || ClassicFileTransferOperation.Hash(digest.GetHashAndReset()) != metadata.FileHash)
                throw new IOException("The selected file changed during transmission; completion was withheld.");
            cancellationToken.ThrowIfCancellationRequested();
            attemptingCompletion();
            await ClassicFileTransferOperation.WriteAsync(network, ClassicFileFrameType.Complete,
                ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static async Task<ClassicFileTransferResult> ReadReceiptAsync(Stream network, ClassicFileMetadata metadata,
        ReadOnlyMemory<byte> key, CancellationToken cancellationToken, TaskCompletionSource started, Func<bool> completionAttempted)
    {
        // The peer may be waiting for its local user to accept the file. This is
        // separate from each data-frame deadline, and never substitutes for a receipt.
        ClassicFileFrame frame;
        bool early = false;
        try
        {
            frame = await ClassicFileTransferFrames.ReadAsync(network, cancellationToken, () =>
            {
                early = !completionAttempted();
                started.SetResult();
            }).ConfigureAwait(false);
        }
        catch (Exception failure) when (ClassicFileTransferOperation.LostStream(failure) && !cancellationToken.IsCancellationRequested)
        {
            if (early) throw new InvalidDataException("Incomplete receipt before completion.", failure);
            throw new ClassicStreamInterruptedException(failure);
        }
        if (frame.Type != ClassicFileFrameType.Receipt) throw new InvalidDataException("The receiver did not send a file receipt.");
        var receipt = ClassicFileTransferWire.Decode<ClassicFileReceipt>(frame.Payload);
        ClassicFileTransferWire.Verify(receipt, metadata, key.Span);
        if (!receipt.Success) throw new ClassicFileTransferRejectedException(receipt.Error ?? "The receiver rejected this transfer.");
        if (early) throw new InvalidDataException("Received a successful receipt before completion.");
        return new(metadata.TransferId, metadata.FileName, receipt.ReceivedBytes, metadata.FileHash);
    }
}
