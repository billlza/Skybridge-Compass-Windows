using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.Services;

// Admission and relay lifetimes are distinct. An invitation can remain valid
// through many short-lived UDP leases. Neither credential is a peer address.
internal sealed class DesktopMediaLease
{
    internal const int PacketLimit = RealtimeMediaPacketCodec.HeaderLength +
        RealtimeMediaPacketCodec.MaximumPayloadBytes + RealtimeMediaPacketCodec.TagLength;
    internal string Session { get; }
    internal string Role { get; }
    internal string Host { get; }
    internal int Port { get; }
    internal int MaximumPacket { get; }
    internal long ExpiresAt { get; }
    private readonly string _token;
    private readonly long _received;
    private readonly TimeSpan _budget;

    private DesktopMediaLease(string session, string role, string host, int port, int maximum,
        long expires, TimeSpan budget, string token)
    {
        Session = session;
        Role = role;
        Host = host;
        Port = port;
        MaximumPacket = maximum;
        ExpiresAt = expires;
        _budget = budget;
        _received = Stopwatch.GetTimestamp();
        _token = token;
    }

    // Only describe the receiver. Each role obtains its own bind credential.
    internal RemoteMediaEndpoint Signal => new(Host, Port, ExpiresAt: ExpiresAt);
    internal TimeSpan Remaining => TimeSpan.FromMilliseconds(Math.Min(
        (_budget - Stopwatch.GetElapsedTime(_received)).TotalMilliseconds,
        ExpiresAt * 1000 - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    internal TimeSpan RenewalMargin => TimeSpan.FromSeconds(Math.Min(15, _budget.TotalSeconds / 4));

    private static bool Owns(JsonElement response, string session, string role) =>
        CurrentPathSignalServerClient.UniqueObject(response) && role is "initiator" or "responder" &&
        response.TryGetProperty("sessionId", out var room) && room.ValueKind == JsonValueKind.String && room.GetString() == session &&
        response.TryGetProperty("role", out var owner) && owner.ValueKind == JsonValueKind.String && owner.GetString() == role;

    private static bool Integer(JsonElement response, string name, out int number)
    {
        number = 0;
        return response.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out number);
    }

    private static long Expiration(JsonElement response)
    {
        if (!response.TryGetProperty("expiresAt", out var raw) || raw.ValueKind != JsonValueKind.Number ||
            !raw.TryGetInt64(out var deadline) || deadline < 1)
            throw new InvalidDataException("A media relay expiry was missing or invalid.");
        // The control API uses seconds and the relay bind reply uses milliseconds.
        return deadline >= 1_000_000_000_000L ? deadline / 1000 : deadline;
    }

    private static string Credential(JsonElement response, string name)
    {
        if (!response.TryGetProperty(name, out var raw) || raw.ValueKind != JsonValueKind.String ||
            raw.GetString() is not { Length: > 0 and <= 4096 } value || value.Any(c => c < '!' || c > '~'))
            throw new InvalidDataException("The local media credential was missing or invalid.");
        return value;
    }

    internal static string Admission(JsonElement response, string session, string role)
    {
        if (!Owns(response, session, role) || !Integer(response, "expiresIn", out var lifetime) ||
            lifetime is < 1 or > CurrentPathSignalServerClient.MaxConnectionCodeTtlSeconds)
            throw new InvalidDataException("Media admission does not belong to the current room and role.");
        return Credential(response, "mediaAdmissionToken");
    }

    internal static DesktopMediaLease Decode(JsonElement response, string session, string role)
    {
        if (!Owns(response, session, role) ||
            !response.TryGetProperty("mode", out var mode) || mode.ValueKind != JsonValueKind.String ||
            mode.GetString() != "skybridge-pqc-media-v1" ||
            !response.TryGetProperty("endpoint", out var endpoint) || !CurrentPathSignalServerClient.UniqueObject(endpoint) ||
            !endpoint.TryGetProperty("host", out var raw) || raw.ValueKind != JsonValueKind.String ||
            raw.GetString() is not { Length: > 0 and <= 253 } host || !ValidHost(host) ||
            !Integer(endpoint, "port", out var port) || port is < 1 or > 65535 ||
            !Integer(response, "maxPacketBytes", out var limit) || limit is < PacketLimit or > 65507 ||
            !Integer(response, "ttl", out int ttl) || ttl is < 1 or > CurrentPathSignalServerClient.MaxConnectionCodeTtlSeconds)
            throw new InvalidDataException("Invalid local media lease or incompatible datagram limit.");
        var deadline = Expiration(response);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
        if (deadline <= now || deadline > now + ttl + 60)
            throw new InvalidDataException("The media lease is expired or has an inconsistent lifetime.");
        return new(session, role, host, port, limit, deadline, TimeSpan.FromSeconds(Math.Min(ttl, deadline - now)),
            Credential(response, "leaseToken"));
    }

    internal static bool ValidHost(string host)
    {
        if (host.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '/' or '\\' or '%' or '@' or '[' or ']'))
            return false;
        if (IPAddress.TryParse(host, out var address))
            return !address.IsIPv6Multicast && !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any) &&
                (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || address.GetAddressBytes()[0] < 224);
        return Uri.CheckHostName(host) == UriHostNameType.Dns;
    }

    internal void RequireRenewalOf(DesktopMediaLease previous)
    {
        if (previous.Session != Session || previous.Role != Role || previous.Port != Port ||
            !string.Equals(previous.Host, Host, StringComparison.OrdinalIgnoreCase) ||
            previous.ExpiresAt >= ExpiresAt || previous.Remaining <= TimeSpan.Zero)
            throw new InvalidDataException("The renewed media lease changed route or failed to extend the current lease.");
    }

    internal byte[] BindMessage()
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new { type = "bind", leaseToken = _token });
        if (data.Length <= MaximumPacket) return data;
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(data);
        throw new InvalidDataException("The relay binding exceeds the negotiated packet size.");
    }

    internal void Confirm(JsonElement result)
    {
        if (!Owns(result, Session, Role) || !result.TryGetProperty("type", out var type) ||
            type.ValueKind != JsonValueKind.String || type.GetString() != "bind-result" ||
            !result.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True ||
            Expiration(result) != ExpiresAt || Remaining <= TimeSpan.Zero)
            throw new InvalidDataException("The relay did not confirm this local role, room and lease.");
    }
}

public sealed partial class CurrentPathSignalServerClient
{
    internal async Task<DesktopMediaLease> FetchDesktopMediaAsync(string room, string role,
        string sessionCredential, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(room) || room.Length > 512 || role is not ("initiator" or "responder") ||
            string.IsNullOrWhiteSpace(sessionCredential) || sessionCredential.Length > 4096) throw new InvalidDataException("Invalid media room context.");
        var response = await PerformJsonRequestAsync<JsonElement>("/api/media/admission/refresh", HttpMethod.Post,
            new { sessionId = room, role }, false, new Dictionary<string, string>
            { ["X-SkyBridge-Session"] = RequireToken(sessionCredential, "current room") }, token).ConfigureAwait(false);
        var admission = DesktopMediaLease.Admission(response, room, role);
        var lease = await PerformJsonRequestAsync<JsonElement>("/api/media/lease", HttpMethod.Post,
            new { }, false, new Dictionary<string, string> { ["X-SkyBridge-Media-Admission"] = admission }, token)
            .ConfigureAwait(false);
        return DesktopMediaLease.Decode(lease, room, role);
    }
}
