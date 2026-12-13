using UrlCodec = System.Buffers.Text.Base64Url;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace Skybridge.WinClient.Services;

// A v8 invitation identifies a room. Only the configured signaling authority
// can redeem it. Neither its displayed name nor its key is a pairing decision.
internal sealed class CurrentPathQrInvitation
{
    internal const string Prefix = "skybridge://connect/";
    internal const int MaxLinkLength = 2048;
    internal const int LifetimeSeconds = 300;
    private const int AppleDisplayLimit = 1800;
    private static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        MaxDepth = 2
    };

    // CompactServerBackedDynamicQRCodeInvite on Apple platforms.
    private sealed record Envelope(int V, string S, string Q, string R, string D,
        string N, string Y, string O, string A, string F, long E)
    {
        public override string ToString() => "QR invitation <redacted>";
    }

    private readonly Envelope _data;
    private CurrentPathQrInvitation(Envelope data) => _data = data;
    internal string SessionId => _data.S;
    internal string Bootstrap => _data.Q;
    internal string DeviceId => _data.D;
    internal string Name => _data.N;
    internal string Fingerprint => _data.F;
    internal long ExpiresMs => _data.E;
    public override string ToString() => "QR invitation <redacted>";

    private static InvalidDataException Invalid() => new("Invalid or expired SkyBridge QR invitation.");

    private static bool Valid(string text, int limit) =>
        !string.IsNullOrWhiteSpace(text) && text.Trim() == text && !text.Any(char.IsControl) &&
        Encoding.UTF8.GetByteCount(text) <= limit;

    internal void RequireCurrent(string expectedOrigin, long nowMs)
    {
        var d = _data;
        if (d.V != 8 || d.E <= nowMs || d.E > nowMs + CurrentPathSignalServerClient.MaxConnectionCodeTtlSeconds * 1000L ||
            !Valid(d.S, CurrentPathSignalingWebSocketPolicy.MaxSessionIdLength) ||
            d.S.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_') ||
            !Valid(d.Q, CurrentPathSignalingWebSocketPolicy.MaxSessionTokenLength) || d.Q.Contains(',') ||
            !Valid(d.R, 512) || !Valid(d.D, 512) || !Valid(d.N, 512) || !Valid(d.Y, 32) || !Valid(d.O, 128) ||
            d.A != CurrentPathProtocolSigningAlgorithms.MLDsa65WireName ||
            !CurrentPathProtocolIdentityBinding.IsLowerHex(d.F, 64) ||
            CurrentPathProtocolIdentityBinding.NormalizeDeviceId(d.D) != d.D ||
            CurrentPathOriginPolicy.CanonicalOrigin(d.R) != expectedOrigin)
            throw Invalid();
    }

    internal static CurrentPathQrInvitation Parse(string text, string expectedOrigin, long nowMs)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaxLinkLength || !text.StartsWith(Prefix, StringComparison.Ordinal))
            throw Invalid();
        try
        {
            var body = text[Prefix.Length..];
            var bytes = UrlCodec.DecodeFromChars(body);
            if (UrlCodec.EncodeToString(bytes) != body) throw Invalid();
            var data = JsonSerializer.Deserialize<Envelope>(bytes, Wire) ?? throw Invalid();
            var invitation = new CurrentPathQrInvitation(data);
            invitation.RequireCurrent(expectedOrigin, nowMs);
            return invitation;
        }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentException)
        {
            // Decoder messages can contain the invitation itself. Never surface them.
            throw Invalid();
        }
    }

    internal static byte[] Render(string link)
    {
        if (!link.StartsWith(Prefix, StringComparison.Ordinal) || link.Length > AppleDisplayLimit) throw Invalid();
        return QRCoder.PngByteQRCodeHelper.GetQRCode(link, QRCoder.QRCodeGenerator.ECCLevel.M, 6);
    }

    internal static string Encode(string room, string bootstrap, string origin, CurrentPathProtocolIdentityBinding identity,
        string name, string osVersion, long expiresMs, long nowMs)
    {
        var data = new Envelope(8, room, bootstrap, origin, identity.DeviceId, name.Normalize(), "windows",
            osVersion.Normalize(), identity.ProtocolSigningAlgorithmWireName, identity.ProtocolPublicKeyFingerprint, expiresMs);
        new CurrentPathQrInvitation(data).RequireCurrent(origin, nowMs);
        var link = Prefix + UrlCodec.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(data, Wire));
        if (link.Length > AppleDisplayLimit) throw new InvalidDataException("The invitation exceeds QR display capacity.");
        return link;
    }
}

internal sealed class CurrentPathRoomOffer
{
    internal string SessionId { get; }
    internal string SessionToken { get; }
    internal string TurnAdmissionToken { get; }
    internal int ExpiresIn { get; }
    internal string SignalingServerOrigin { get; }
    internal string WsPath { get; }
    internal string? Link { get; }
    internal string? Code { get; }

    private CurrentPathRoomOffer(string id, string session, string turn, int seconds, string origin, string path) =>
        (SessionId, SessionToken, TurnAdmissionToken, ExpiresIn, SignalingServerOrigin, WsPath) =
        (id, session, turn, seconds, origin, path);

    internal CurrentPathRoomOffer(CurrentPathConnectionCodeLease lease)
        : this(lease.SessionId, lease.SessionToken, lease.TurnAdmissionToken, lease.ExpiresIn,
               lease.SignalingServerOrigin, lease.WsPath) => Code = lease.Code;

    internal CurrentPathRoomOffer(string id, string session, string turn, int seconds, string origin, string path, string link)
        : this(id, session, turn, seconds, origin, path) => Link = link;

    public override string ToString() => "Hosted invitation <redacted>";
}

public sealed partial class CurrentPathSignalServerClient
{
    private async Task<JsonElement> SendQrRequestAsync(string path, string admission, object body, CancellationToken token)
    {
        var result = await PerformJsonRequestAsync<JsonElement>(path, HttpMethod.Post, body, false,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["X-SkyBridge-Admission"] = RequireToken(admission, "current-path admission token"),
                ["Idempotency-Key"] = Guid.NewGuid().ToString("D")
            }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (result.ValueKind != JsonValueKind.Object || result.EnumerateObject().Any(field => !keys.Add(field.Name)))
            throw new InvalidDataException("The QR response is not a single room.");
        return result;
    }

    private static string QrField(JsonElement response, string name)
    {
        if (!response.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.String ||
            item.GetString() is not { } value || string.IsNullOrWhiteSpace(value) || value.Trim() != value ||
            value.Any(char.IsControl) || value.Contains(',') || Encoding.UTF8.GetByteCount(value) > CurrentPathSignalingWebSocketPolicy.MaxSessionTokenLength)
            throw new InvalidDataException("Missing or invalid QR room field.");
        return value;
    }

    private (int Seconds, string Origin, string Path) ValidateQrRoom(JsonElement response)
    {
        if (!response.TryGetProperty("expiresIn", out var expiry) || expiry.ValueKind != JsonValueKind.Number ||
            !expiry.TryGetInt32(out int seconds) || seconds is <= 0 or > MaxConnectionCodeTtlSeconds)
            throw new InvalidDataException("Invalid QR room lifetime.");
        var origin = CurrentPathOriginPolicy.CanonicalOrigin(QrField(response, "signalingServerOrigin"));
        if (origin != _options.BaseUrl)
            throw new InvalidDataException("The invitation belongs to a different service.");
        return (seconds, origin, CurrentPathSignalingWebSocketPolicy.ValidateWebSocketPath(QrField(response, "wsPath")));
    }

    internal async Task<CurrentPathRoomOffer> RegisterQrAsync(string admission, CurrentPathProtocolIdentityBinding binding,
        string deviceName, CancellationToken token)
    {
        var start = DateTimeOffset.UtcNow;
        var result = await SendQrRequestAsync("/api/webrtc/register-session", admission,
            new { ttlSeconds = CurrentPathQrInvitation.LifetimeSeconds }, token).ConfigureAwait(false);
        var lease = ValidateQrRoom(result);
        int seconds = Math.Min(lease.Seconds, CurrentPathQrInvitation.LifetimeSeconds);
        var id = QrField(result, "sessionId");
        var session = QrField(result, "sessionToken");
        var turn = QrField(result, "turnAdmissionToken");
        var bootstrap = QrField(result, "qrBootstrapToken");
        if (bootstrap == session || bootstrap == turn || bootstrap == admission ||
            bootstrap == OptionalString(result.TryGetProperty("mediaAdmissionToken", out var media) ? media.GetString() : null))
            throw new InvalidDataException("The service did not isolate the QR invitation.");
        string link = CurrentPathQrInvitation.Encode(id, bootstrap, lease.Origin, binding, deviceName,
            Environment.OSVersion.Version.ToString(), start.AddSeconds(seconds).ToUnixTimeMilliseconds(),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return new(id, session, turn, seconds, lease.Origin, lease.Path, link);
    }

    internal async Task<CurrentPathConnectionCodeLookup> RedeemQrAsync(string admission,
        CurrentPathQrInvitation invitation, CancellationToken token)
    {
        invitation.RequireCurrent(_options.BaseUrl, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var result = await SendQrRequestAsync("/api/webrtc/redeem-session", admission,
            new { sessionId = invitation.SessionId, qrBootstrapToken = invitation.Bootstrap }, token).ConfigureAwait(false);
        var lease = ValidateQrRoom(result);
        invitation.RequireCurrent(_options.BaseUrl, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (QrField(result, "sessionId") != invitation.SessionId ||
            QrField(result, "initiatorDeviceId") != invitation.DeviceId ||
            QrField(result, "initiatorProtocolSigningAlgorithm") != CurrentPathProtocolSigningAlgorithms.MLDsa65WireName ||
            QrField(result, "initiatorProtocolPublicKeyFingerprint") != invitation.Fingerprint)
            throw new InvalidDataException("The redeemed room does not match the QR invitation.");
        return new(invitation.SessionId, QrField(result, "sessionToken"), QrField(result, "turnAdmissionToken"),
            result.TryGetProperty("mediaAdmissionToken", out var media) ? OptionalString(media.GetString()) : null,
            lease.Seconds, lease.Origin, lease.Path, invitation.DeviceId,
            CurrentPathProtocolSigningAlgorithm.MLDsa65, invitation.Fingerprint, invitation.Name);
    }
}
