using System.Net.Sockets;

namespace Skybridge.WinClient.Services.FileTransfer;

internal sealed record ClassicFileTransferProgress(string TransferId, string FileName, long Bytes, long TotalBytes, bool IsIncoming, string? Phase = null);
internal sealed record ClassicFileTransferResult(string TransferId, string FileName, long Bytes, string FileHash, string? SavedPath = null);

internal sealed class ClassicFileTransferRejectedException(string message, Exception? cause = null) : IOException(message, cause);
internal sealed class FileDeliveryUnconfirmedException(Exception cause)
    : IOException("File delivery is unconfirmed. Check the receiver before sending again.", cause);

/// <summary>Deadline policy for the existing classic transfer framing. A failed frame is never retried.</summary>
internal static class ClassicFileTransferOperation
{
    // Classify only network operations at the stream boundary. File I/O, decompression,
    // invalid MACs, user refusal, cancellation and uncertain commits cannot request a retry.
    internal static bool Interrupted(Exception error) => error switch
    {
        ClassicStreamInterruptedException => true,
        AggregateException group => group.InnerExceptions.Count > 0 && group.InnerExceptions.All(Interrupted),
        _ => false
    };

    internal static bool LostStream(Exception error) => error switch
    {
        EndOfStreamException => true,
        SocketException socket => socket.SocketErrorCode is SocketError.ConnectionAborted or SocketError.ConnectionReset
            or SocketError.NetworkReset or SocketError.NetworkDown or SocketError.TimedOut or SocketError.Shutdown
            or SocketError.NotConnected or SocketError.HostUnreachable or SocketError.NetworkUnreachable,
        IOException { InnerException: SocketException socket } => LostStream(socket),
        _ => false
    };

    internal static async Task WriteAsync(Stream stream, ClassicFileFrameType type, ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try { await ClassicFileTransferFrames.WriteAsync(stream, type, payload, deadline.Token).ConfigureAwait(false); }
        catch (Exception failure) when (LostStream(failure) && !cancellationToken.IsCancellationRequested)
        { throw new ClassicStreamInterruptedException(failure); }
        catch (OperationCanceledException failure) when (!cancellationToken.IsCancellationRequested)
        { throw new ClassicStreamInterruptedException(new TimeoutException($"File-transfer {type} write exceeded 30 seconds.", failure)); }
    }

    internal static async Task<ClassicFileFrame> ReadAsync(Stream stream, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try { return await ClassicFileTransferFrames.ReadAsync(stream, deadline.Token).ConfigureAwait(false); }
        catch (Exception failure) when (LostStream(failure) && !cancellationToken.IsCancellationRequested)
        { throw new ClassicStreamInterruptedException(failure); }
        catch (OperationCanceledException failure) when (!cancellationToken.IsCancellationRequested)
        { throw new ClassicStreamInterruptedException(new TimeoutException($"File-transfer frame was not received within {timeout.TotalSeconds:F0} seconds.", failure)); }
    }

    internal static async Task SendReceiptAsync(Stream stream, ClassicFileReceipt receipt, ReadOnlyMemory<byte> key,
        CancellationToken cancellationToken) => await WriteAsync(stream, ClassicFileFrameType.Receipt,
            ClassicFileTransferWire.Encode(ClassicFileTransferWire.Authenticate(receipt, key.Span)), cancellationToken).ConfigureAwait(false);

    internal static string Hash(ReadOnlySpan<byte> digest) => Convert.ToHexStringLower(digest);
}

internal sealed class ClassicStreamInterruptedException(Exception cause)
    : IOException("The classic file stream was interrupted.", cause);
internal sealed class ClassicFilePausedException(long offset, Exception? cause = null)
    : IOException($"Transfer paused at {offset:N0} bytes. Choose Continue with the same device to resume.", cause);

/// <summary>Retained by the original draft. No socket, secret or session authorization survives a disconnect.</summary>
internal sealed class ClassicSendAttempt
{
    private int _pause;
    internal string Id { get; } = Guid.NewGuid().ToString("D");
    internal ClassicFileMetadata? Original { get; private set; }
    internal long Offered { get; private set; }
    internal long? LastAccepted { get; private set; }
    internal bool HasPrefix => Offered > 0;
    internal bool PauseRequested => Volatile.Read(ref _pause) != 0;
    internal void Pause() => Interlocked.Exchange(ref _pause, 1);
    internal void Begin() => Interlocked.Exchange(ref _pause, 0);

    internal void CheckSource(ClassicFileMetadata metadata)
    {
        if (metadata.TransferId != Id || (Original is { } first && (first.SenderDeviceId != metadata.SenderDeviceId ||
            first.FileName != metadata.FileName || first.FileSize != metadata.FileSize || first.FileHash != metadata.FileHash ||
            first.ChunkSize != metadata.ChunkSize || first.Compression != metadata.Compression)))
            throw new InvalidDataException("Choose the original unchanged file to continue this transfer.");
        Original ??= metadata with { MetadataAuthTag = null };
    }

    internal void RecordProgress(long offset) => Offered = offset;
    internal void Accepted(long offset) { LastAccepted = offset; Offered = offset; }
}
