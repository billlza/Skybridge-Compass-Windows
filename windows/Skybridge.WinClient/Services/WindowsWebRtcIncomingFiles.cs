using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Skybridge.WinClient.Services.FileTransfer;
using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.Services;

internal sealed record WindowsWebRtcReceiveOptions(Func<string> Destination,
    Func<ClassicFileMetadata, string, CancellationToken, Task<bool>> Approve,
    Action<ClassicFileTransferProgress> Progress, Action<ClassicFileMetadata, ClassicFileTransferResult?, Exception?> Completed,
    PublishReceivedFile? Publish = null, Func<bool>? KeepAwake = null, FileTransferSlots? Slots = null);

/// <summary>One approved ordinary file per secure session. The DataChannel control reader keeps processing heartbeats.</summary>
internal sealed class WindowsWebRtcIncomingFiles(Task<RemoteControlPairingMaterial> approvedPeer, WindowsWebRtcReceiveOptions options,
    SettingsService settings, Func<object, CancellationToken, Task> reply, Action<Action> authorizeCommit, ReadOnlyMemory<byte> receiveKey)
{
    // Reserve the only inbound offer before queuing it. The control reader
    // must be able to withdraw a pending dialog while the worker is awaiting it.
    private sealed class PendingOffer(string id) : IDisposable
    {
        internal string Id { get; } = id;
        private readonly CancellationTokenSource _withdrawn = new();
        internal CancellationToken Withdrawn => _withdrawn.Token;
        internal void Cancel() => _withdrawn.Cancel();
        public void Dispose() => _withdrawn.Dispose();
    }

    private PendingOffer? _active;
    private readonly record struct OfferFrame(JsonElement Message, CancellationToken Permission,
        PendingOffer? Offer, CancellationToken Withdrawn);
    private readonly Channel<OfferFrame> _messages = Channel.CreateBounded<OfferFrame>(4);
    // The single reader may observe the first new offer concurrently with
    // revocation. Keep it for the next iteration, outside the old transfer.
    private OfferFrame? _nextOffer;
    private long _lastVerifiedProgress;
    internal long LastVerifiedProgress => Interlocked.Read(ref _lastVerifiedProgress);
    internal bool TryEnqueue(JsonElement value)
    {
        var permission = settings.RemoteFilePermission;
        if (permission.IsCancellationRequested) return false;
        var op = value.GetProperty("op").GetString();
        var id = value.GetProperty("transferId").GetString() ?? throw new InvalidDataException("Missing transfer id.");
        if (op == "cancel")
        {
            if (value.EnumerateObject().Any(field => field.Name is not ("op" or "version" or "transferId" or "message")))
                throw new InvalidDataException("Unexpected cancellation fields.");
            var active = Volatile.Read(ref _active);
            if (active?.Id == id && Interlocked.CompareExchange(ref _active, null, active) == active)
            {
                using (active) active.Cancel();
            }
            // A late cancellation is not a new offer or a negative receipt.
            return true;
        }
        var offer = op == "metadata" ? new PendingOffer(id) : null;
        var frame = new OfferFrame(value.Clone(), permission, offer, offer?.Withdrawn ?? default);
        if (offer is not null && Interlocked.CompareExchange(ref _active, offer, null) is not null)
        {
            offer.Dispose();
            return false;
        }
        if (_messages.Writer.TryWrite(frame)) return true;
        Retire(offer);
        throw new InvalidDataException("Incoming file queue is full.");
    }

    private void Retire(PendingOffer? offer)
    {
        if (offer is not null && Interlocked.CompareExchange(ref _active, null, offer) == offer)
            offer.Dispose();
    }

    internal async Task RunAsync(CancellationToken token)
    {
        try { await ProcessOffersAsync(token).ConfigureAwait(false); }
        finally
        {
            _messages.Writer.TryComplete();
            Interlocked.Exchange(ref _active, null)?.Dispose();
        }
    }

    private async Task ProcessOffersAsync(CancellationToken token)
    {
        var peer = await approvedPeer.WaitAsync(token).ConfigureAwait(false);
        string? lastCompleted = null;
        long completedBytes = 0;
        byte[]? completedHash = null;
        WebRtcFileCompletionProof? completedProof = null;
        while (true)
        {
            var (first, permission, offer, withdrawn) = _nextOffer ?? await _messages.Reader.ReadAsync(token).ConfigureAwait(false);
            _nextOffer = null;
            using var transfer = CancellationTokenSource.CreateLinkedTokenSource(token, permission, withdrawn);
            var id = first.GetProperty("transferId").GetString()!;
            var op = first.GetProperty("op").GetString();
            ClassicFileMetadata? metadata = null;
            bool replyingToVerifiedFile = false;
            try
            {
                transfer.Token.ThrowIfCancellationRequested();
                if (lastCompleted == id && op == "complete" && completedHash is not null)
                {
                    if (first.GetProperty("receivedBytes").GetInt64() != completedBytes ||
                        !first.GetProperty("fileSha256").GetBytesFromBase64().AsSpan().SequenceEqual(completedHash) ||
                        !WebRtcFileCompletionProof.Same(completedProof, WebRtcFileCompletionProof.Read(first)))
                        throw new InvalidDataException("The repeated file completion differs from the verified receipt.");
                    replyingToVerifiedFile = true;
                    await reply(new { version = 1, op = "completeAck", transferId = id, receivedBytes = completedBytes, fileSha256 = completedHash }, token);
                    continue;
                }
                if (op != "metadata" || lastCompleted == id) throw new InvalidDataException("Expected a new file offer.");
                if (RemoteControlHandshakeBinding.CanonicalDeviceId(first.GetProperty("senderDeviceId").GetString()!) != peer.DeviceId)
                    throw new InvalidDataException("File sender does not match the authenticated session.");
                var name = first.GetProperty("fileName").GetString() ?? throw new InvalidDataException("Missing file name.");
                ClassicFileTransferReceiver.ValidateWindowsFileName(name);
                long size = first.GetProperty("fileSize").GetInt64();
                int chunkSize = first.GetProperty("chunkSize").GetInt32(), count = first.GetProperty("totalChunks").GetInt32();
                if (size is < 0 or > ClassicFileTransferWire.MaximumFileBytes || chunkSize is <= 0 or > ClassicFileTransferWire.MaximumChunkBytes ||
                    count is < 0 or > 65_536 || count != (size + chunkSize - 1) / chunkSize)
                    throw new InvalidDataException("Invalid incoming file dimensions.");
                byte[]? declaredHash = first.TryGetProperty("fileSha256", out var sha) ? sha.GetBytesFromBase64() : null;
                if (declaredHash is not null && declaredHash.Length != 32) throw new InvalidDataException("Invalid offered file digest.");
                if (WebRtcFileCompletionProof.Read(first) is not null)
                    throw new InvalidDataException("A Merkle proof belongs in the completion message.");
                metadata = new(id, name, size, declaredHash is null ? "" : Convert.ToHexStringLower(declaredHash),
                    chunkSize, 2, SenderDeviceId: peer.DeviceId, SenderDeviceName: peer.DeviceName);
                var destination = ClassicFileTransferReceiver.ValidateReceiveDirectory(options.Destination());
                using var approval = CancellationTokenSource.CreateLinkedTokenSource(transfer.Token);
                approval.CancelAfter(TimeSpan.FromSeconds(45));
                using var slot = options.Slots is { } slots ? await slots.AcquireAsync(approval.Token).ConfigureAwait(false) : null;
                approval.Token.ThrowIfCancellationRequested();
                if (!await options.Approve(metadata, destination, approval.Token).ConfigureAwait(false))
                    throw new ClassicFileTransferRejectedException("The receiver declined this file.");
                approval.Token.ThrowIfCancellationRequested();
                using var power = WindowsPowerKeepAwake.ForFileTransfer(options.KeepAwake?.Invoke() == true);
                var (result, proof) = await ReceiveAsync(metadata, count, destination, declaredHash, permission, transfer.Token).ConfigureAwait(false);
                completedProof = proof;
                lastCompleted = id; completedHash = Convert.FromHexString(result.FileHash); completedBytes = result.Bytes;
                replyingToVerifiedFile = true;
                Retire(offer);
                options.Completed(metadata, result, null);
                await reply(new { version = 1, op = "completeAck", transferId = id, receivedBytes = result.Bytes, fileSha256 = completedHash }, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException or
                ArgumentException or FormatException or InvalidOperationException or KeyNotFoundException or OperationCanceledException or TimeoutException)
            {
                // A peer may retry only after checking a committed file. Closing the session leaves
                // the sender's final receipt uncertain instead of reporting that the file was refused.
                if (replyingToVerifiedFile) throw new IOException("The file was saved but its final receipt could not be confirmed.", failure);
                Retire(offer);
                if (!withdrawn.IsCancellationRequested)
                    await reply(new { version = 1, op = "error", transferId = id, message = "The receiver declined or could not verify this transfer." }, token);
                if (metadata is not null && lastCompleted != id) options.Completed(metadata, null, failure);
            }
        }
    }

    private async Task<(ClassicFileTransferResult Result, WebRtcFileCompletionProof? Proof)> ReceiveAsync(
        ClassicFileMetadata meta, int count, string root, byte[]? declared, CancellationToken permission, CancellationToken token)
    {
        string partial = Path.Combine(root, ".skybridge-" + Guid.NewGuid().ToString("N") + ".part");
        bool owned = false;
        try
        {
            long received = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[]? lastChunkHash = null;
            var index = 0;
            var source = new FileStream(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            owned = true;
            byte[] digest;
            WebRtcFileCompletionProof? proof;
            await using (source)
            {
                var id = meta.TransferId;
                await reply(new { version = 1, op = "metadataAck", transferId = id }, token);
                while (true)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                    idle.CancelAfter(TimeSpan.FromSeconds(35));
                    var next = await _messages.Reader.ReadAsync(idle.Token).ConfigureAwait(false);
                    if (next.Permission != permission || next.Offer is not null)
                    {
                        _nextOffer = next;
                        throw new InvalidOperationException("WebRTC file transfer permission changed.");
                    }
                    idle.Token.ThrowIfCancellationRequested();
                    var msg = next.Message;
                    long receivedAt = Stopwatch.GetTimestamp();
                    var other = msg.GetProperty("transferId").GetString();
                    if (other != id)
                    {
                        await reply(new { version = 1, op = "error", transferId = other, message = "The receiver is busy." }, token);
                        continue;
                    }
                    var op = msg.GetProperty("op").GetString();
                    if (op == "complete")
                    {
                        proof = WebRtcFileCompletionProof.Read(msg);
                        digest = hash.GetHashAndReset();
                        if (index != count || received != meta.FileSize || msg.GetProperty("receivedBytes").GetInt64() != received ||
                            !msg.GetProperty("fileSha256").GetBytesFromBase64().AsSpan().SequenceEqual(digest) ||
                            (declared is not null && !declared.AsSpan().SequenceEqual(digest)))
                            throw new InvalidDataException("The completed file length or SHA-256 does not match.");
                        source.Flush(flushToDisk: true);
                        source.Position = 0;
                        if (proof is not null)
                            await proof.VerifySavedFileAsync(source, id, meta.ChunkSize, count, digest, receiveKey, token).ConfigureAwait(false);
                        else if (!(await SHA256.HashDataAsync(source, token)).AsSpan().SequenceEqual(digest))
                            throw new IOException("The saved file did not match the authenticated digest.");
                        Interlocked.Exchange(ref _lastVerifiedProgress, receivedAt);
                        break;
                    }
                    if (op != "chunk") throw new InvalidDataException("Unexpected file operation.");
                    int at = msg.GetProperty("chunkIndex").GetInt32();
                    var bytes = msg.GetProperty("chunkData").GetBytesFromBase64();
                    var checksum = msg.GetProperty("chunkSha256").GetBytesFromBase64();
                    if (at < 0 || at >= count || bytes.Length != Math.Min(meta.ChunkSize, meta.FileSize - (long)at * meta.ChunkSize) ||
                        bytes.Length != msg.GetProperty("rawSize").GetInt32() || !SHA256.HashData(bytes).AsSpan().SequenceEqual(checksum))
                        throw new InvalidDataException("An incoming chunk failed verification.");
                    if (at == index)
                    {
                        await source.WriteAsync(bytes, token).ConfigureAwait(false);
                        hash.AppendData(bytes); received += bytes.Length; index++; lastChunkHash = checksum;
                        Interlocked.Exchange(ref _lastVerifiedProgress, receivedAt);
                        options.Progress(new(id, meta.FileName, received, meta.FileSize, true));
                    }
                    else if (at != index - 1 || lastChunkHash is null || !checksum.AsSpan().SequenceEqual(lastChunkHash))
                        throw new InvalidDataException("An incoming chunk has the wrong index.");
                    await reply(new { version = 1, op = "chunkAck", transferId = id, chunkIndex = at, receivedBytes = received }, token);
                }
            }
            token.ThrowIfCancellationRequested();
            string sha256 = Convert.ToHexStringLower(digest);
            void Commit(Action publish) => authorizeCommit(() => settings.AuthorizeRemoteFile(permission, publish));
            var saved = await (options.Publish ?? ClassicFileTransferReceiver.PublishVerifiedAsync)(
                partial, root, meta.FileName, sha256, Commit, token).ConfigureAwait(false);
            owned = false;
            return (new(meta.TransferId, meta.FileName, received, sha256, saved), proof);
        }
        finally { if (owned) File.Delete(partial); }
    }

}
