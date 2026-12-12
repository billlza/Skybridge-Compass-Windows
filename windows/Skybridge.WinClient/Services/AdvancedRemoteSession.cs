using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Skybridge.WinClient.Services;

internal enum AdvancedProtocol { Rdp, Vnc, Ssh, Camera }

// Captured only by an explicit check in this dialog. A checked control alone
// cannot authorize a connection if the target changed during submission.
internal sealed class AdvancedEndpointConsent(AdvancedProtocol protocol, string address, string port)
{
    internal static bool Required(AdvancedProtocol kind, string target) =>
        kind == AdvancedProtocol.Vnc || (kind == AdvancedProtocol.Camera &&
            target.Trim().StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase));

    internal bool Matches(AdvancedProtocol kind, string target, string number) =>
        protocol == kind && address == target && port == number && Required(kind, target);
}

internal static class AdvancedTarget
{
    internal static int DefaultPort(AdvancedProtocol protocol) => protocol switch
    {
        AdvancedProtocol.Rdp => 3389,
        AdvancedProtocol.Vnc => 5900,
        AdvancedProtocol.Ssh => 22,
        AdvancedProtocol.Camera => 0,
        _ => throw new InvalidDataException("Unsupported remote protocol.")
    };

    internal static ushort Port(string value) =>
        ushort.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port > 0
            ? port : throw new InvalidDataException("Enter a port from 1 through 65535.");

    internal static string Host(string host)
    {
        if (host.Length is 0 or > 253 || host.Trim() != host || host.Contains('%'))
            throw new InvalidDataException("Invalid host name or IP address.");
        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.AddressFamily == AddressFamily.InterNetwork && ip.ToString() != host)
                throw new InvalidDataException("Use a complete dotted IPv4 address.");
            return ip.ToString();
        }
        if (host.All(c => char.IsAsciiDigit(c) || c == '.') ||
            host.Split('.').Any(label => label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' ||
                !label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))
            throw new InvalidDataException("Use an IP address or DNS name without credentials, scheme or port.");
        return host.ToLowerInvariant();
    }

    internal static string HostKeyId(string host, ushort port)
    {
        if (port == 0) throw new InvalidDataException("Invalid SSH port.");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"ssh/{Host(host)}/{port}"))));
    }

    internal static string RdpSettings(string host, ushort port, string user)
    {
        host = Host(host);
        if (port == 0 || string.IsNullOrWhiteSpace(user) || user.Length > 255 ||
            user.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw new InvalidDataException("Invalid RDP username or port.");
        var address = host.Contains(':') ? $"[{host}]" : host;
        // Credentials are requested exclusively by Remote Desktop Connection.
        return string.Join("\r\n", new[]
        {
            FormattableString.Invariant($"full address:s:{address}:{port}"), $"username:s:{user}",
            "authentication level:i:1", "enablecredsspsupport:i:1", "negotiate security layer:i:1",
            "prompt for credentials:i:1", "prompt for credentials on client:i:1",
            "redirectclipboard:i:0", "redirectprinters:i:0", "redirectcomports:i:0", "redirectsmartcards:i:0",
            "redirectdrives:i:0", "drivestoredirect:s:", "devicestoredirect:s:", "usbdevicestoredirect:s:",
            "audiocapturemode:i:0", "dynamic resolution:i:1", "screen mode id:i:1", ""
        });
    }
}

// Blittable counters from this exact display frame. The native zero value
// means that no interval has been measured, including the first picture.
[StructLayout(LayoutKind.Sequential)]
internal readonly struct RemotePictureStats(ulong payloadBytes, ulong intervalUs, ulong updates, ulong decodeUs)
{
    internal readonly ulong PayloadBytes = payloadBytes;
    internal readonly ulong IntervalUs = intervalUs;
    internal readonly ulong Updates = updates;
    internal readonly ulong DecodeUs = decodeUs;

    internal RemotePictureStats? Validated()
    {
        if ((PayloadBytes | IntervalUs | Updates | DecodeUs) == 0) return null;
        if (PayloadBytes == 0 || IntervalUs == 0 || Updates == 0 || Updates > uint.MaxValue ||
            PayloadBytes > Updates * (64UL * 1024 * 1024))
            throw new InvalidDataException("Invalid remote picture measurements.");
        return this;
    }

    internal double Mbps => PayloadBytes * 8.0 / IntervalUs;
    internal double FrameMilliseconds => IntervalUs / (1000.0 * Updates);
    internal double DecodeMilliseconds => DecodeUs / (1000.0 * Updates);
    internal string Bitrate => Mbps >= 0.1 ? $"{Mbps:F2} Mbps" :
        Mbps >= 0.001 ? $"{Mbps * 1000:F2} kbps" : $"{Mbps * 1_000_000:F2} bps";
}

internal sealed record RemoteDisplayEvent(string Kind, string? Error = null, string? Fingerprint = null,
    string[]? Lines = null, int Row = 0, int Column = 0, bool HideCursor = false, bool ApplicationCursor = false,
    int Width = 0, int Height = 0, ReadOnlyMemory<byte> Pixels = default)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal RemotePictureStats? Stats { get; init; }
}

internal sealed class AdvancedRemoteSession : IDisposable
{
    private const string Library = "skybridge_desktop_remote";
    private const int Limit = 40 * 1024 * 1024;
    private readonly Handle _owner;
    private byte[] _message = new byte[65536];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { AllowDuplicateProperties = false };

    private sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) { }
        protected override bool ReleaseHandle() { Free(handle); return true; }
    }

    [DllImport(Library, EntryPoint = "sb_remote_open", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern Handle Open([In] byte[] input, nuint size, [Out] byte[] error, nuint capacity);
    [DllImport(Library, EntryPoint = "sb_remote_send", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int Send(Handle owner, [In] byte[] data, nuint size, [Out] byte[] error, nuint capacity);
    [DllImport(Library, EntryPoint = "sb_remote_read_measured", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int Read(Handle owner, [Out] byte[] data, nuint size, [Out] byte[] error, nuint capacity,
        out RemotePictureStats stats);
    [DllImport(Library, EntryPoint = "sb_remote_stop", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern void Interrupt(Handle owner);
    [DllImport(Library, EntryPoint = "sb_remote_free", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern void Free(IntPtr owner);

    private static IOException Failure(byte[] message) =>
        new(Encoding.UTF8.GetString(message).TrimEnd('\0') is { Length: > 0 } text ? text : "Remote transport failed.");

    internal AdvancedRemoteSession(AdvancedProtocol mode, string address, ushort port, string username, string password,
        bool allowPlaintext, string? sshPin)
    {
        if (mode == AdvancedProtocol.Rdp || !Enum.IsDefined(mode))
            throw new InvalidOperationException("Unexpected remote protocol.");
        var query = JsonSerializer.SerializeToUtf8Bytes(new
        {
            protocol = mode.ToString().ToLowerInvariant(),
            address = mode == AdvancedProtocol.Camera ? address : AdvancedTarget.Host(address),
            port, username, password, allowPlaintext, sshPin
        });
        var error = new byte[1024];
        try
        {
            _owner = Open(query, (nuint)query.Length, error, (nuint)error.Length);
            if (_owner.IsInvalid) { _owner.Dispose(); throw Failure(error); }
        }
        finally { CryptographicOperations.ZeroMemory(query); }
    }

    private void Input<T>(T command)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(command);
        var error = new byte[1024];
        try { if (Send(_owner, bytes, (nuint)bytes.Length, error, (nuint)error.Length) != 1) throw Failure(error); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    internal void Trust(string fingerprint) => Input(new { kind = "trust", fingerprint });
    internal void Key(bool down, uint keysym) => Input(new { kind = "key", down, keysym });
    internal void Pointer(ushort x, ushort y, byte mask) => Input(new { kind = "pointer", x, y, mask });
    internal void Type(string data) => Input(new { kind = "terminal", data });
    internal void Resize(ushort cols, ushort rows) => Input(new { kind = "resize", cols, rows });

    // One reader. The view consumes the current frame before asking for the next.
    internal Task<RemoteDisplayEvent> NextAsync() => Task.Run(ReadEvent);
    private RemoteDisplayEvent ReadEvent()
    {
        var error = new byte[1024];
        RemotePictureStats stats = default;
        int Get() => Read(_owner, _message, (nuint)_message.Length, error, (nuint)error.Length, out stats);
        var n = Get();
        if (n is < -1 and >= -Limit && -n > _message.Length)
        {
            _message = new byte[-n];
            n = Get();
        }
        if (n == -1) throw Failure(error);
        if (n < 2 || n > _message.Length) throw new InvalidDataException("Invalid remote event length.");
        var data = _message.AsSpan(1, n - 1);
        if (_message[0] == 1)
        {
            var state = JsonSerializer.Deserialize<RemoteDisplayEvent>(data, Json);
            if (state?.Kind is not ("active" or "ended" or "starting" or "verifyHost"))
                throw new InvalidDataException("Unexpected remote state.");
            return state;
        }
        if (_message[0] == 2)
        {
            var terminal = JsonSerializer.Deserialize<RemoteDisplayEvent>(data, Json);
            if (terminal?.Lines is not { Length: >= 10 and <= 100 } lines ||
                terminal.Row < 0 || terminal.Row >= lines.Length || terminal.Column is < 0 or > 240)
                throw new InvalidDataException("Invalid remote terminal size.");
            return terminal with { Kind = "terminal" };
        }
        if (_message[0] != 3 || n < 9) throw new InvalidDataException("Unexpected remote display.");
        int width = BinaryPrimitives.ReadInt32LittleEndian(data), height = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        if (width is < 1 or > 8192 || height is < 1 or > 8192 ||
            width * height > 4096 * 2304 || width * height * 4 != n - 9)
            throw new InvalidDataException("Invalid remote frame geometry.");
        return new("picture", Width: width, Height: height, Pixels: _message.AsMemory(9, n - 9))
        {
            Stats = stats.Validated()
        };
    }

    internal void Stop() { if (!_owner.IsClosed) Interrupt(_owner); }
    public void Dispose() { Stop(); _owner.Dispose(); }
}
