using System.Security.Cryptography;

namespace Skybridge.WinClient.Services.FileTransfer;

internal delegate Task<string> PublishReceivedFile(string partial, string root, string name, string sha256,
    Action<Action> authorize, CancellationToken token);

internal static class ClassicFileTransferReceiver
{
    internal static async Task<ClassicFileTransferResult> ReceiveAsync(Stream network, ClassicFileMetadata metadata,
        ReadOnlyMemory<byte> key, string destinationDirectory, IProgress<ClassicFileTransferProgress>? progress,
        CancellationToken cancellationToken, Action? requireCurrent = null, PublishReceivedFile? publish = null)
    {
        ClassicFileTransferWire.Verify(metadata, key.Span);
        requireCurrent?.Invoke();
        string? partial = null;
        string? savedPath = null;
        bool ownsPartial = false;
        long received = 0;
        try
        {
            ValidateWindowsFileName(metadata.FileName);
            var root = ValidateReceiveDirectory(destinationDirectory);
            partial = Path.Combine(root, $".skybridge-{Guid.NewGuid():N}.part");
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                ownsPartial = true;
                await ReceiveContentAsync(network, metadata, key, async (plaintext, token) =>
                {
                    await output.WriteAsync(plaintext, token).ConfigureAwait(false);
                    received += plaintext.Length;
                    progress?.Report(new(metadata.TransferId, metadata.FileName, received, metadata.FileSize, true));
                }, () => { cancellationToken.ThrowIfCancellationRequested(); requireCurrent?.Invoke(); }, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            requireCurrent?.Invoke();
            savedPath = await (publish ?? PublishVerifiedAsync)(partial, root, metadata.FileName, metadata.FileHash,
                effect => { cancellationToken.ThrowIfCancellationRequested(); requireCurrent?.Invoke(); effect(); }, cancellationToken).ConfigureAwait(false);
            await ClassicFileTransferOperation.SendReceiptAsync(network,
                new(metadata.TransferId, true, received, 2, metadata.FileHash), key, cancellationToken).ConfigureAwait(false);
            return new(metadata.TransferId, metadata.FileName, received, metadata.FileHash, savedPath);
        }
        catch (Exception failure)
        {
            // A failed receipt after commit must preserve the user's completed file.
            // Before commit, remove only the private staging file owned by this operation.
            try { if (savedPath is null && ownsPartial && partial is not null) File.Delete(partial); }
            catch (Exception cleanup) { throw new AggregateException("Receive failed and its partial file could not be removed.", failure, cleanup); }
            if (savedPath is not null) throw new IOException("The file was saved, but its receipt could not be delivered: " + savedPath, failure);
            if (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await ClassicFileTransferOperation.SendReceiptAsync(network,
                        new(metadata.TransferId, false, received, 2, Error: "The receiver could not validate and save the complete file."),
                        key, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception receiptFailure) { throw new AggregateException("Receive and failure-receipt delivery failed.", failure, receiptFailure); }
            }
            throw;
        }
    }

    // Shared classic framing/crypto/hash path. The sink owns storage and must retain
    // any admitted write until actual completion. No receipt or pathname is created here.
    internal static async Task ReceiveContentAsync(Stream network, ClassicFileMetadata metadata,
        ReadOnlyMemory<byte> key, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write,
        Action requireAuthorization, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write); ArgumentNullException.ThrowIfNull(requireAuthorization);
        Check(); ClassicFileTransferWire.Verify(metadata, key.Span); Check();
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long received = 0; int index = 0;
        while (received < metadata.FileSize)
        {
            Check();
            var frame = await ClassicFileTransferOperation.ReadAsync(network, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            Check();
            if (frame.Type != ClassicFileFrameType.Chunk) throw new InvalidDataException("The sender ended before the declared file size.");
            var plaintext = ClassicFileTransferWire.OpenChunk(ClassicFileTransferWire.Decode<ClassicFileChunk>(frame.Payload),
                index++, metadata.FileSize - received, metadata.ChunkSize, key.Span, metadata.Compression);
            try
            {
                Check(); await write(plaintext, cancellationToken).ConfigureAwait(false); Check();
                digest.AppendData(plaintext); received = checked(received + plaintext.Length);
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        Check();
        var complete = await ClassicFileTransferOperation.ReadAsync(network, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        Check();
        if (complete.Type != ClassicFileFrameType.Complete) throw new InvalidDataException("The sender did not finish the declared file.");
        if (ClassicFileTransferOperation.Hash(digest.GetHashAndReset()) != metadata.FileHash)
            throw new InvalidDataException("The received file differs from the authenticated file digest.");
        Check();
        void Check() { cancellationToken.ThrowIfCancellationRequested(); requireAuthorization(); }
    }

    internal static string ValidateReceiveDirectory(string destinationDirectory)
    {
        var root = Path.GetFullPath(destinationDirectory);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("The selected receive folder no longer exists.");
        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The receive folder must not traverse a redirected directory.");
        return root;
    }

    internal static void ValidateWindowsFileName(string name)
    {
        if (name.EndsWith('.') || name.EndsWith(' ') || name.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) >= 0)
            throw new InvalidDataException("The file name cannot be represented safely on Windows.");
        var stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                (stem[3] is >= '0' and <= '9' or '¹' or '²' or '³')))
            throw new InvalidDataException("The file name is reserved by Windows.");
    }

    internal static Task<string> PublishVerifiedAsync(string partial, string root, string name, string sha256,
        Action<Action> authorize, CancellationToken token)
    {
        string? saved = null;
        authorize(() => { token.ThrowIfCancellationRequested(); saved = CommitWithoutOverwrite(partial, root, name); });
        return Task.FromResult(saved ?? throw new InvalidOperationException("The file commit was not authorized."));
    }

    internal static string CommitWithoutOverwrite(string partial, string root, string fileName, Action<string>? moveHeld = null)
    {
        for (var index = 0; index < 1000; index++)
        {
            var name = index == 0 ? fileName : $"{Path.GetFileNameWithoutExtension(fileName)} ({index}){Path.GetExtension(fileName)}";
            var destination = Path.Combine(root, name);
            try
            {
                if (moveHeld is null) File.Move(partial, destination, overwrite: false);
                else moveHeld(destination);
                return destination;
            }
            catch (IOException) when (File.Exists(destination) || Directory.Exists(destination)) { }
        }
        throw new IOException("The receive folder contains too many files with the same name.");
    }
}
