using System.Diagnostics.CodeAnalysis;

namespace Skybridge.WinClient.Services;

internal static class IceServerAddress
{
    // RFC 7064 / 7065 use an opaque host[:port], not a hierarchical URI with userinfo.
    // Credentials travel separately. The only supported query selects the TURN transport.
    internal static bool TryParse(string? address, [NotNullWhen(true)] out Uri? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(address) || address.Length > 2048 || address.Any(char.IsWhiteSpace) ||
            address.Any(char.IsControl) || address.IndexOfAny(['@', '/', '\\', '#', '%', ';', '|']) >= 0 ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("stun" or "stuns" or "turn" or "turns"))
            return false;

        int hostStart = address.IndexOf(':') + 1;
        int query = address.IndexOf('?', hostStart);
        if (query >= 0 && (uri.Scheme is not ("turn" or "turns") ||
            !(address.AsSpan(query).Equals("?transport=udp", StringComparison.OrdinalIgnoreCase) ||
              address.AsSpan(query).Equals("?transport=tcp", StringComparison.OrdinalIgnoreCase))))
            return false;
        string authority = query < 0 ? address[hostStart..] : address[hostStart..query];
        if (authority.Length == 0 || authority.EndsWith(':') ||
            !Uri.TryCreate("http://" + authority + "/", UriKind.Absolute, out var host) ||
            host.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) || host.Port <= 0)
            return false;
        result = uri;
        return true;
    }
}
