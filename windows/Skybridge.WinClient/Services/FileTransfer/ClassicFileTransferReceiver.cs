using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Skybridge.WinClient.Services.FileTransfer;

internal delegate Task<string> PublishReceivedFile(string partial, string root, string name, string sha256,
    Action<Action> authorize, CancellationToken token);

/// <summary>Only the approved receiving service may preserve progress after MAIN transport loss.</summary>
internal sealed record ClassicReceiveOwner(CancellationToken Lifetime, Func<bool> TransportInterrupted, Action? RequireOwner)
{
    internal bool CanSuspend => !Lifetime.IsCancellationRequested && TransportInterrupted();
}

internal static class ClassicFileTransferReceiver
{
    internal static async Task<ClassicFileTransferResult> ReceiveAsync(Stream network, ClassicFileMetadata metadata,
        ReadOnlyMemory<byte> key, string destinationDirectory, IProgress<ClassicFileTransferProgress>? progress,
        CancellationToken cancellationToken, Action? requireCurrent = null, PublishReceivedFile? publish = null,
        ClassicFileCheckpoints.Lease? checkpoint = null, ClassicPrefixRecord? retained = null, long accepted = 0,
        ClassicReceiveOwner? owner = null)
    {
        ClassicFileTransferWire.Verify(metadata, key.Span);
        requireCurrent?.Invoke();
        string? partial = null;
        string? savedPath = null;
        bool ownsPartial = false;
        bool answered = retained is null && metadata.ApprovalProtocol is null;
        bool suspended = false;
        long received = 0;
        try
        {
            ValidateWindowsFileName(metadata.FileName);
            var root = ValidateReceiveDirectory(destinationDirectory);
            partial = Path.Combine(root, $".skybridge-{Guid.NewGuid():N}.part");
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                ownsPartial = true;
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                if (retained != null)
                {
                    if (checkpoint is null || metadata with { MetadataAuthTag = null } != retained.Metadata)
                        throw new InvalidDataException("Resume has no matching file contract.");
                    await checkpoint.RestoreAsync(retained, accepted, output, digest, cancellationToken).ConfigureAwait(false);
                    received = accepted;
                    requireCurrent?.Invoke();
                    await SendResumeDecisionAsync(network, metadata.TransferId, accepted, null, key, cancellationToken).ConfigureAwait(false);
                    answered = true;
                    progress?.Report(new(metadata.TransferId, metadata.FileName, accepted, metadata.FileSize, true, $"Resumed · {accepted:N0} B"));
                }
                else if (metadata.ApprovalProtocol != null)
                {
                    requireCurrent?.Invoke();
                    await SendApprovalAsync(network, metadata, null, key, cancellationToken).ConfigureAwait(false);
                    answered = true;
                }
                try
                {
                    await ReceiveChunksAsync(network, metadata, key, async (plaintext, token) =>
                    {
                        await output.WriteAsync(plaintext, token).ConfigureAwait(false);
                        received += plaintext.Length;
                        progress?.Report(new(metadata.TransferId, metadata.FileName, received, metadata.FileSize, true));
                    }, () => { cancellationToken.ThrowIfCancellationRequested(); requireCurrent?.Invoke(); },
                    digest, received, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception interruption) when (checkpoint != null && received > 0 &&
                    ((interruption is ClassicStreamInterruptedException && !cancellationToken.IsCancellationRequested) ||
                     (owner?.CanSuspend == true && (interruption is OperationCanceledException or ClassicStreamInterruptedException ||
                         ClassicFileTransferOperation.LostStream(interruption)))))
                {
                    // MAIN may go away during the disk copy. Keep the receiving
                    // service as owner and recheck authorization at the atomic move.
                    void RequireSuspensionAuthority()
                    {
                        if (owner is { CanSuspend: true })
                        {
                            owner.RequireOwner?.Invoke();
                            return;
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        requireCurrent?.Invoke();
                    }
                    RequireSuspensionAuthority();
                    try
                    {
                        using var saving = CancellationTokenSource.CreateLinkedTokenSource(owner?.Lifetime ?? cancellationToken);
                        saving.CancelAfter(TimeSpan.FromMinutes(2));
                        await output.FlushAsync(saving.Token).ConfigureAwait(false);
                        // A cancelled local write may leave the start of the next chunk.
                        // Only whole authenticated writes count towards the resumable prefix.
                        if (owner is { CanSuspend: true } && output.Length > received) output.SetLength(received);
                        await checkpoint.SaveAsync(metadata, output, received, saving.Token, RequireSuspensionAuthority).ConfigureAwait(false);
                        suspended = true;
                    }
                    catch (Exception persistence) { throw new AggregateException("Could not retain the verified file prefix.", interruption, persistence); }
                    throw;
                }
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
                output.Position = 0;
                var readback = await SHA256.HashDataAsync(output, cancellationToken).ConfigureAwait(false);
                if (output.Length != metadata.FileSize || Convert.ToHexStringLower(readback) != metadata.FileHash)
                    throw new IOException("The file on disk differs from the authenticated file.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            requireCurrent?.Invoke();
            if (retained != null) checkpoint!.Remove();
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
            if (suspended) throw new ClassicFilePausedException(received, failure);
            if (savedPath is not null) throw new IOException("The file was saved, but its receipt could not be delivered: " + savedPath, failure);
            if (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (!answered && retained != null)
                        await SendResumeDecisionAsync(network, metadata.TransferId, 0, "resume_state_invalid", key, cancellationToken).ConfigureAwait(false);
                    else if (!answered)
                        await SendApprovalAsync(network, metadata, "unavailable", key, cancellationToken).ConfigureAwait(false);
                    else
                        await ClassicFileTransferOperation.SendReceiptAsync(network,
                            new(metadata.TransferId, false, received, 2, Error: "The receiver could not validate and save the complete file."),
                            key, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception receiptFailure) { throw new AggregateException("Receive and failure-receipt delivery failed.", failure, receiptFailure); }
            }
            throw;
        }
    }

    internal static Task SendResumeDecisionAsync(Stream stream, string id, long offset, string? error,
        ReadOnlyMemory<byte> key, CancellationToken token) => ClassicFileTransferOperation.WriteAsync(stream,
            ClassicFileFrameType.ResumeAck, ClassicFileTransferWire.Encode(ClassicFileTransferWire.ResumeAck(id, offset, error, key.Span)), token);

    internal static Task SendApprovalAsync(Stream stream, ClassicFileMetadata metadata, string? refusal,
        ReadOnlyMemory<byte> key, CancellationToken token) => ClassicFileTransferOperation.WriteAsync(stream,
            ClassicFileFrameType.Approval, ClassicFileTransferWire.Encode(ClassicFileTransferWire.Approval(metadata, refusal, key.Span)), token);

    // Shared classic framing/crypto/hash path. The sink owns storage and must retain
    // any admitted write until actual completion. No receipt or pathname is created here.
    internal static async Task ReceiveContentAsync(Stream network, ClassicFileMetadata metadata,
        ReadOnlyMemory<byte> key, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write,
        Action requireAuthorization, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write); ArgumentNullException.ThrowIfNull(requireAuthorization);
        cancellationToken.ThrowIfCancellationRequested();
        requireAuthorization();
        ClassicFileTransferWire.Verify(metadata, key.Span);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await ReceiveChunksAsync(network, metadata, key, write, requireAuthorization, digest, 0, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ReceiveChunksAsync(Stream network, ClassicFileMetadata metadata, ReadOnlyMemory<byte> key,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write, Action requireAuthorization, IncrementalHash digest,
        long received, CancellationToken cancellationToken)
    {
        int index = checked((int)(received / metadata.ChunkSize));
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

    // Leave room for the entire suffix and the original extension. A dotfile
    // or an extension that cannot fit with a single stem character is treated
    // as one name. Never cut a UTF-8 sequence or invent a shorter extension.
    private static string CollisionName(string original, int index)
    {
        var suffix = FormattableString.Invariant($" ({index})");
        var available = ClassicFileTransferWire.MaximumFileNameBytes - Encoding.UTF8.GetByteCount(suffix);
        var extension = Path.GetExtension(original);
        var stem = original[..(original.Length - extension.Length)];
        var capacity = available - Encoding.UTF8.GetByteCount(extension);
        if (stem.Length == 0 || capacity < Rune.GetRuneAt(stem, 0).Utf8SequenceLength)
        {
            stem = original;
            extension = string.Empty;
            capacity = available;
        }
        int end = 0;
        foreach (var rune in stem.EnumerateRunes())
        {
            if (rune.Utf8SequenceLength > capacity) break;
            capacity -= rune.Utf8SequenceLength;
            end += rune.Utf16SequenceLength;
        }
        var name = stem[..end] + suffix + extension;
        ValidateWindowsFileName(name);
        return name;
    }

    internal static string CommitWithoutOverwrite(string partial, string root, string fileName, Action<string>? moveHeld = null)
    {
        for (var index = 0; index < 1000; index++)
        {
            var name = index == 0 ? fileName : CollisionName(fileName, index);
            var destination = Path.Combine(root, name);
            if (moveHeld is null && !OperatingSystem.IsWindows())
            {
                if (PublishExclusive(partial, destination)) return destination;
                continue;
            }
            try
            {
                if (moveHeld is null) File.Move(partial, destination, overwrite: false);
                else moveHeld(destination);
                return destination;
            }
            catch (IOException) when (File.Exists(destination) || Directory.Exists(destination)) { continue; }
        }
        throw new IOException("The receive folder contains too many files with the same name.");
    }

    // The portable file worker also runs on Unix. File.Move(..., false) there
    // can check for absence before renaming over a concurrent delivery.
    // Both endpoints are in the same folder. Only a name collision may retry.
    private static bool PublishExclusive(string partial, string destination)
    {
        const int atFdcwd = -100;
        const uint renameNoReplace = 1;
        const uint renameExclusive = 4;
        const int alreadyExists = 17; // EEXIST on Linux and Darwin
        int result;
        if (OperatingSystem.IsLinux())
            result = RenameAt2(atFdcwd, partial, atFdcwd, destination, renameNoReplace);
        else if (OperatingSystem.IsMacOS())
            result = RenameExclusive(partial, destination, renameExclusive);
        else
            throw new PlatformNotSupportedException("Atomic file publication is unavailable on this system.");
        if (result == 0) return true;
        int error = Marshal.GetLastPInvokeError();
        if (error == alreadyExists) return false;
        throw new IOException("Could not publish the verified file without replacement.", new Win32Exception(error));
    }

    [DllImport("libc.so.6", EntryPoint = "renameat2", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int RenameAt2(int oldFolder, [MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        int newFolder, [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "renamex_np", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int RenameExclusive([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);
}
