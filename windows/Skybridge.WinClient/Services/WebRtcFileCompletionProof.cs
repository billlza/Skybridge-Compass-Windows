using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Skybridge.WinClient.Services;

internal sealed record WebRtcFileCompletionProof(byte[] Root, byte[] Tag)
{
    private const string Algorithm = "hmac-sha256-session-v1";

    internal static WebRtcFileCompletionProof? Read(JsonElement message)
    {
        bool root = message.TryGetProperty("merkleRoot", out var rootValue);
        bool tag = message.TryGetProperty("merkleRootSignature", out var tagValue);
        bool algorithm = message.TryGetProperty("merkleRootSignatureAlg", out var name);
        if (!root && !tag && !algorithm) return null;
        if (!root || !tag || !algorithm || name.ValueKind != JsonValueKind.String || name.GetString() != Algorithm)
            throw new InvalidDataException("Incomplete or unsupported file completion proof.");
        return new(ReadDigest(rootValue), ReadDigest(tagValue));
    }

    private static byte[] ReadDigest(JsonElement field)
    {
        if (field.ValueKind != JsonValueKind.String || field.GetString()?.Length != 44 ||
            !field.TryGetBytesFromBase64(out var bytes) || bytes.Length != SHA256.HashSizeInBytes)
            throw new InvalidDataException("Invalid digest in the file completion proof.");
        return bytes;
    }

    internal static bool Same(WebRtcFileCompletionProof? left, WebRtcFileCompletionProof? right) =>
        left is null ? right is null : right is not null && CryptographicOperations.FixedTimeEquals(left.Root, right.Root)
            && CryptographicOperations.FixedTimeEquals(left.Tag, right.Tag);

    internal async Task VerifySavedFileAsync(FileStream source, string transferId, int chunkSize, int validatedChunkCount,
        byte[] fileHash, ReadOnlyMemory<byte> receiveKey, CancellationToken token)
    {
        if (validatedChunkCount is < 1 or > 65_536 || receiveKey.Length != SHA256.HashSizeInBytes)
            throw new InvalidDataException("Invalid chunk count or session key for the file completion proof.");
        const int width = SHA256.HashSizeInBytes;
        // At most 2 MiB of digests. Re-read the stored chunks in wire order before committing the file.
        byte[] level = new byte[validatedChunkCount * width];
        byte[] chunk = new byte[chunkSize];
        using var storedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int i = 0; i < validatedChunkCount; i++)
        {
            int size = (int)Math.Min(chunk.Length, source.Length - source.Position);
            if (size <= 0) throw new InvalidDataException("A stored chunk is missing.");
            await source.ReadExactlyAsync(chunk.AsMemory(0, size), token).ConfigureAwait(false);
            storedHash.AppendData(chunk, 0, size);
            SHA256.HashData(chunk.AsSpan(0, size), level.AsSpan(i * width, width));
        }
        if (source.Position != source.Length || !CryptographicOperations.FixedTimeEquals(storedHash.GetHashAndReset(), fileHash))
            throw new IOException("The saved file did not match the authenticated digest.");
        Reduce(level, validatedChunkCount);
        if (!CryptographicOperations.FixedTimeEquals(level.AsSpan(0, width), Root))
            throw new InvalidDataException("The stored chunks do not match the signed Merkle root.");

        using var preimage = new MemoryStream();
        using var writer = new BinaryWriter(preimage, Encoding.UTF8, leaveOpen: true);
        writer.Write("SkyBridge-MerkleRoot|v1|"u8);
        foreach (byte[] field in new[] { Encoding.UTF8.GetBytes(transferId), Root, fileHash })
        {
            writer.Write(checked((ushort)field.Length));
            writer.Write(field);
        }
        var expected = HMACSHA256.HashData(receiveKey.Span, preimage.GetBuffer().AsSpan(0, (int)preimage.Length));
        if (!CryptographicOperations.FixedTimeEquals(expected, Tag))
            throw new InvalidDataException("The file completion proof does not match the authenticated receive direction.");
    }

    private static void Reduce(byte[] level, int nodes)
    {
        const int width = SHA256.HashSizeInBytes;
        Span<byte> pair = stackalloc byte[2 * width];
        while (nodes > 1)
        {
            for (int left = 0; left < nodes; left += 2)
            {
                int right = Math.Min(left + 1, nodes - 1);
                level.AsSpan(left * width, width).CopyTo(pair);
                level.AsSpan(right * width, width).CopyTo(pair[width..]);
                SHA256.HashData(pair, level.AsSpan(left / 2 * width, width));
            }
            nodes = (nodes + 1) / 2;
        }
    }
}
