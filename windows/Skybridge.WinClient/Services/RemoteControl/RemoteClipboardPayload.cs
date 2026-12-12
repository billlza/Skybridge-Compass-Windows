using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Skybridge.WinClient.Services.RemoteControl;

// Codable RemoteClipboardPayload is the inner object of the authenticated
// RemoteControlMessage. Its data and the outer payload are both base64.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RemoteClipboardPayload(
    [property: JsonRequired] string MimeType, [property: JsonRequired] byte[] Data,
    [property: JsonRequired] double SentAt) : IDisposable
{
    // Allow space for both encodings and the secure envelope in the 8 MB carrier.
    internal const int MaxBytes = 4 * 1024 * 1024;
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    internal static RemoteClipboardPayload Create(string mimeType, byte[] bytes) =>
        new(mimeType, bytes, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d);

    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];
    private static ReadOnlySpan<byte> JpegSignature => [255, 216, 255];
    private static ReadOnlySpan<byte> TiffLittleEndian => [73, 73, 42, 0];
    private static ReadOnlySpan<byte> TiffBigEndian => [77, 77, 0, 42];
    internal bool IsText => MimeType is "text/plain" or "text/plain;charset=utf-8" or "text/uri-list";

    internal void Validate()
    {
        if (!double.IsFinite(SentAt) || SentAt <= 0 || Data is not { Length: > 0 and <= MaxBytes })
            throw new InvalidDataException("Invalid clipboard timestamp or content size.");
        if (IsText)
        {
            if (Data.AsSpan().Contains((byte)0)) throw new InvalidDataException("Clipboard text contains a null character.");
            try { _ = Utf8.GetCharCount(Data); }
            catch (DecoderFallbackException) { throw new InvalidDataException("Clipboard text must be UTF-8."); }
            return;
        }
        var bytes = Data.AsSpan();
        var matches = MimeType switch
        {
            "image/png" => bytes.StartsWith(PngSignature),
            "image/jpeg" => bytes.StartsWith(JpegSignature),
            "image/tiff" => bytes.StartsWith(TiffLittleEndian) || bytes.StartsWith(TiffBigEndian),
            _ => false
        };
        if (!matches) throw new InvalidDataException("The clipboard format is unsupported or its signature does not match.");
    }

    internal byte[] Digest()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Utf8.GetBytes(MimeType));
        hash.AppendData([0]);
        hash.AppendData(Data);
        return hash.GetHashAndReset();
    }

    public void Dispose()
    {
        if (Data is not null) CryptographicOperations.ZeroMemory(Data);
    }
}

// Only the window adapter touches the native clipboard. Both dispatch callbacks
// must check the exact grant on the UI thread, including after any await.
internal interface IRemoteClipboardPort
{
    uint Sequence { get; }
    Task<RemoteClipboardPayload?> ReadAsync(uint expected, Func<bool> current, CancellationToken token);
    Task WriteAsync(RemoteClipboardPayload payload, Func<Action, bool> commit, CancellationToken token);
}
