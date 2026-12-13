using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Skybridge.WinClient.Services.Messaging;

// The Apple AppMessage envelope uses a Swift reference-date timestamp and capital ID suffixes.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DeviceText(Guid Id, string Text, double SentAt,
    [property: JsonPropertyName("deliveryAttemptID")] Guid? Attempt = null)
{
    public override string ToString() => "Device text";
    private static readonly UTF8Encoding Strict = new(false, true);

    internal static string Normalize(string text)
    {
        var value = text.Trim();
        int count;
        try { count = Strict.GetByteCount(value); }
        catch (EncoderFallbackException error) { throw new InvalidDataException("Invalid message characters.", error); }
        if (count == 0 || count > 64 * 1024 ||
            new StringInfo(value).LengthInTextElements > 8_000)
            throw new InvalidDataException("Message outside device text limits.");
        return value;
    }

    internal DateTimeOffset Timestamp()
    {
        if (!double.IsFinite(SentAt)) throw new InvalidDataException("Invalid message timestamp.");
        try { return DateTimeOffset.UnixEpoch.AddSeconds(978_307_200).AddSeconds(SentAt); }
        catch (ArgumentOutOfRangeException error) { throw new InvalidDataException("Message date out of range.", error); }
    }

    internal DeviceText Checked()
    {
        Timestamp();
        if (string.IsNullOrEmpty(Text)) throw new InvalidDataException("Invalid device text.");
        return this with { Text = Normalize(Text) };
    }

    internal static string Digest(params string[] values) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DeviceTextReceipt(
    [property: JsonPropertyName("messageID")] Guid Message,
    [property: JsonPropertyName("deliveryAttemptID")] Guid Attempt,
    double ReceivedAt);

internal sealed class MessagePeer
{
    internal string Id { get; }
    internal string Fingerprint { get; }
    internal string Digest { get; }
    internal Guid? Instance { get; }

    internal MessagePeer(RemoteControl.RemoteControlIdentityStore.RememberedPeer selected)
        : this(selected.Id, selected.Fingerprint)
    {
        if (selected.Instance is not { } instance) return;
        if (instance == Guid.Empty) throw new InvalidDataException("Invalid device pairing instance.");
        Instance = instance;
        Digest = DeviceText.Digest("device-text/peer/2", Id, Fingerprint, instance.ToString("D"));
    }

    internal MessagePeer(string id, string fingerprint)
    {
        id = id.Trim();
        fingerprint = fingerprint.Trim().ToLowerInvariant();
        if (id.Length == 0 || new UTF8Encoding(false, true).GetByteCount(id) > 512 ||
            id.Any(char.IsControl) || fingerprint.Length != 64 || !fingerprint.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid trusted message destination.");
        Id = id;
        Fingerprint = fingerprint;
        Digest = DeviceText.Digest("device-text/peer/1", Id, Fingerprint);
    }
}

internal enum DeviceTextState { Received, Queued, AwaitingReceipt, Delivered, Failed, Expired }
internal sealed record ConversationRow(DeviceText Letter, DeviceTextState State);
internal enum FollowMode { Manual, Connect, ConnectWithClipboard }
internal sealed record DeviceConversation(bool Allowed, FollowMode Follow, long Revision, IReadOnlyList<ConversationRow> Items);
