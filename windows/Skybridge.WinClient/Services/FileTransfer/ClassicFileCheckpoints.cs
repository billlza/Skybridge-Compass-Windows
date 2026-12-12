using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace Skybridge.WinClient.Services.FileTransfer;

// Only a live, authenticated MAIN owner constructs this binding. A transfer ID, address
// or display name alone must never resurrect another device's previously granted file.
internal sealed record ClassicCheckpointOwner(string LocalDevice, string LocalSigner, string Peer, string PeerSigner, string Destination)
{
    internal static ClassicCheckpointOwner From(LanProductControlSession session, string root) =>
        new(session.LocalIdentity.DeviceId, session.LocalHandshakeIdentity.Fingerprint, session.PeerDeviceId,
            session.PeerHandshakeIdentity.Fingerprint, ClassicFileTransferReceiver.ValidateReceiveDirectory(root));
}

internal sealed record ClassicPrefixRecord(ClassicCheckpointOwner Owner, ClassicFileMetadata Metadata, long Bytes,
    string Sha256, DateTimeOffset SavedAt);

/// <summary>One bounded, private, atomically replaced checkpoint per grant. DPAPI protects the
/// manifest (including the prefix digest). No session keys, arbitrary paths or grants from the
/// network are deserialized as authority. Each resumed attempt writes into a new staging file.</summary>
internal sealed class ClassicFileCheckpoints(string directory, ISessionProtector protector, TimeProvider? clock = null)
{
    private const int MaximumRecords = 32;
    private const int MaximumHeader = 65536;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    internal static ClassicFileCheckpoints ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkyBridge", "ClassicTransfers"),
        new DpapiSessionProtector());

    private string Root()
    {
        var root = Path.GetFullPath(directory);
        Directory.CreateDirectory(root);
        return ClassicFileTransferReceiver.ValidateReceiveDirectory(root);
    }

    private static string Name(ClassicCheckpointOwner owner, string id)
    {
        ClassicFileTransferWire.ValidateTransferId(id);
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { owner, id })));
    }

    private static void RequirePlainPath(string path)
    {
        if (File.Exists(path) && (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("A redirected checkpoint is not permitted.");
    }

    internal Lease Acquire(ClassicCheckpointOwner owner, string id)
    {
        var root = Root();
        var path = Path.Combine(root, Name(owner, id));
        RequirePlainPath(path + ".lock");
        var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        return new(this, guard, owner, id, path + ".resume");
    }

    private ClassicPrefixRecord ReadRecord(FileStream stream)
    {
        Span<byte> size = stackalloc byte[4];
        stream.ReadExactly(size);
        var length = BinaryPrimitives.ReadInt32BigEndian(size);
        if (length is <= 0 or > MaximumHeader) throw new InvalidDataException("Invalid checkpoint header.");
        var encoded = new byte[length];
        stream.ReadExactly(encoded);
        var payload = protector.Unprotect(encoded);
        try
        {
            var record = JsonSerializer.Deserialize<ClassicPrefixRecord>(payload) ??
                throw new InvalidDataException("Invalid checkpoint payload.");
            ClassicFileTransferWire.ValidateOffset(record.Bytes, record.Metadata);
            ClassicFileTransferWire.ValidateHash(record.Sha256);
            if (record.Bytes <= 0 || stream.Length - stream.Position != record.Bytes || record.SavedAt > _clock.GetUtcNow().AddMinutes(5))
                throw new InvalidDataException("Invalid retained checkpoint size or creation date.");
            return record;
        }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    private bool Expired(ClassicPrefixRecord record) => _clock.GetUtcNow() - record.SavedAt >= TimeSpan.FromHours(24);

    private FileStream Open(string path)
    {
        RequirePlainPath(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private void Install(string temporary, string destination, long bytes, Action requireCurrent)
    {
        var root = Root();
        var gate = Path.Combine(root, "installation.lock");
        RequirePlainPath(gate);
        using var locked = new FileStream(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var count = 1;
        var inspected = 0;
        foreach (var path in Directory.EnumerateFiles(root, "*.resume"))
        {
            if (++inspected > 256) throw new IOException("Too many checkpoint directory entries.");
            if (path == destination) continue;
            ClassicPrefixRecord stored;
            using (var input = Open(path)) stored = ReadRecord(input);
            if (Path.GetFileName(path) != Name(stored.Owner, stored.Metadata.TransferId) + ".resume")
                throw new InvalidDataException("Misplaced checkpoint.");
            if (Expired(stored))
            {
                using var lease = Acquire(stored.Owner, stored.Metadata.TransferId);
                lease.Remove();
                continue;
            }
            bytes = checked(bytes + stored.Bytes);
            count++;
        }
        if (count > MaximumRecords || bytes > ClassicFileTransferWire.MaximumFileBytes)
            throw new IOException("Retained transfer checkpoints exceed the 32 file or 2 GiB limit.");
        RequirePlainPath(destination);
        requireCurrent();
        File.Move(temporary, destination, overwrite: true);
    }

    internal sealed class Lease(ClassicFileCheckpoints store, FileStream guard, ClassicCheckpointOwner owner, string transferId,
        string path) : IDisposable
    {
        internal ClassicPrefixRecord? Load()
        {
            ObjectDisposedException.ThrowIf(!guard.CanWrite, this);
            if (!File.Exists(path)) return null;
            ClassicPrefixRecord record;
            using (var stream = store.Open(path)) record = store.ReadRecord(stream);
            if (record.Owner != owner || record.Metadata.TransferId != transferId)
                throw new InvalidDataException("The retained checkpoint does not belong to this device or folder.");
            if (!store.Expired(record)) return record;
            Remove();
            return null;
        }

        internal async Task SaveAsync(ClassicFileMetadata metadata, FileStream stage, long bytes, CancellationToken token,
            Action? requireCurrent = null)
        {
            ObjectDisposedException.ThrowIf(!guard.CanWrite, this);
            ClassicFileTransferWire.ValidateOffset(bytes, metadata);
            if (bytes <= 0 || metadata.TransferId != transferId || stage.Length != bytes)
                throw new InvalidDataException("Cannot retain an unverified prefix.");
            stage.Position = 0;
            var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stage, token).ConfigureAwait(false));
            var record = new ClassicPrefixRecord(owner, metadata with { MetadataAuthTag = null }, bytes, digest, store._clock.GetUtcNow());
            var encoded = store.Encode(record);
            var temporary = path + ".new-" + Guid.NewGuid().ToString("N");
            bool created = false;
            try
            {
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    created = true;
                    var size = new byte[4];
                    BinaryPrimitives.WriteInt32BigEndian(size, encoded.Length);
                    await output.WriteAsync(size, token).ConfigureAwait(false);
                    await output.WriteAsync(encoded, token).ConfigureAwait(false);
                    stage.Position = 0;
                    await stage.CopyToAsync(output, token).ConfigureAwait(false);
                    if (output.Position != bytes + encoded.Length + 4) throw new IOException("Incomplete checkpoint write.");
                    output.Flush(true);
                }
                store.Install(temporary, path, bytes, () =>
                {
                    token.ThrowIfCancellationRequested();
                    requireCurrent?.Invoke();
                });
                created = false;
            }
            finally { if (created) File.Delete(temporary); }
        }

        internal async Task RestoreAsync(ClassicPrefixRecord expected, long accepted, FileStream stage, IncrementalHash digest,
            CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(!guard.CanWrite, this);
            ClassicFileTransferWire.ValidateOffset(accepted, expected.Metadata);
            if (accepted <= 0 || accepted > expected.Bytes || stage.Length != 0)
                throw new InvalidDataException("Invalid checkpoint restore length.");
            await using var input = store.Open(path);
            var record = store.ReadRecord(input);
            if (record != expected || record.Owner != owner || record.Metadata.TransferId != transferId || store.Expired(record))
                throw new InvalidDataException("Checkpoint changed during admission.");
            using var actual = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(131072);
            try
            {
                for (long offset = 0; offset < record.Bytes;)
                {
                    int count = (int)Math.Min(buffer.Length, record.Bytes - offset);
                    await input.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    actual.AppendData(buffer, 0, count);
                    int prefix = (int)Math.Min(count, Math.Max(0, accepted - offset));
                    if (prefix > 0)
                    {
                        digest.AppendData(buffer, 0, prefix);
                        await stage.WriteAsync(buffer.AsMemory(0, prefix), token).ConfigureAwait(false);
                    }
                    offset += count;
                }
                if (stage.Length != accepted || Convert.ToHexStringLower(actual.GetHashAndReset()) != record.Sha256)
                    throw new InvalidDataException("Retained file contents changed.");
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }

        internal void Remove()
        {
            ObjectDisposedException.ThrowIf(!guard.CanWrite, this);
            RequirePlainPath(path);
            File.Delete(path);
        }

        public void Dispose() => guard.Dispose();
    }

    private byte[] Encode(ClassicPrefixRecord record)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record);
        try
        {
            var payload = protector.Protect(bytes);
            return payload.Length is > 0 and <= MaximumHeader ? payload : throw new IOException("Oversized checkpoint header.");
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
