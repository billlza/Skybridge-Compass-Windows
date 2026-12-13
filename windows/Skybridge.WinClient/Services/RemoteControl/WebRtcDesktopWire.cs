using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Skybridge.WinClient.Services.RemoteControl;

/// The WebRTC data channel carries SBWC with Codable RemoteMessageWire.
/// Only an acknowledged HID namespace authorizes input. LAN SBRC leases
/// and pixel coordinates do not cross this boundary.
internal static class WebRtcDesktopWire
{
    internal const string Keyboard = "usb-hid-keyboard-v1";
    internal const string Transport = "webrtc";
    private static double Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;

    internal static RemoteStreamConfiguration Request(RemoteControlSecurityIdentity identity, bool clipboard,
        DesktopStreamPreferences? preferences = null)
    {
        identity.Validate();
        return (preferences ?? DesktopStreamPreferences.Default).VideoRequest() with
        {
            ClipboardSyncEnabled = clipboard, KeyboardCodeNamespace = Keyboard,
            ScreenFrameTransport = Transport, ScreenDataChannelEnabled = false, NativeVideoTrackReady = false,
            NativeAudioTrackEnabled = false, CompatibilityAudioFallbackEnabled = false,
            RemoteControlSecurityIdentity = identity
        };
    }

    internal static RemoteStreamConfiguration Stop() => new()
    {
        TargetFrameRate = 0, KeyFrameInterval = 30, RefreshStrategy = "stop", ScreenFrameTransport = "stopped",
        AudioRedirectionEnabled = false, AudioTransport = "disabled",
        StreamConfigurationTransaction = new(Guid.NewGuid()), SentAt = Now
    };

    internal static bool IsNewRequest(byte[] payload)
    {
        if (payload.Length > RemoteControlWire.MaximumInboundFrameBytes) return false;
        var message = RemoteControlWire.Decode<RemoteControlMessage>(payload);
        if (message.Payload is null) throw new InvalidDataException("Missing WebRTC desktop body.");
        try
        {
            if (message.Type != "streamConfiguration" || message.InputControlLease is not null) return false;
            var config = RemoteControlWire.Decode<RemoteStreamConfiguration>(message.Payload);
            return !config.IsStop && config.StreamConfigurationTransaction is not null &&
                config.StreamConfigurationTransaction.Id != Guid.Empty;
        }
        finally { CryptographicOperations.ZeroMemory(message.Payload); }
    }

    internal static void Validate(RemoteStreamConfiguration request, string device)
    {
        request.ValidateVideo(Transport);
        if (request.RemoteControlSecurityIdentity is { } identity)
        {
            identity.Validate();
            if (RemoteControlHandshakeBinding.CanonicalDeviceId(identity.DeviceId) != device)
                throw new InvalidDataException("The WebRTC desktop request does not match the authenticated device.");
        }
        if (request.IsStop) return;
        if (request.KeyboardCodeNamespace is not (null or Keyboard) || request.RemoteControlAccessVersion is not null ||
            request.SessionTerminationVersion is not null || request.FramePresentationAckVersion is not null ||
            request.NativeVideoTrackReady == true || request.NativeAudioTrackEnabled == true)
            throw new NotSupportedException("This room requires the authenticated H.264 control channel.");
        if (request.AudioRedirectionEnabled == true)
        {
            if (request.AudioTransport != "pqc-media-v1" || request.AudioMode is not ("low-latency" or "high-fidelity") ||
                request.PreferredAudioEncoding is not (null or "opus") ||
                request.AudioSampleRate != 48_000 || request.AudioChannelCount != 2 ||
                request.MediaFallbackPolicy is not (null or "fail-fast") ||
                !Guid.TryParseExact(request.MediaSessionId, "D", out var media) || media == Guid.Empty ||
                request.MediaAudioEndpoint is not { Host: { Length: > 0 and <= 253 }, Port: >= 1 and <= 65535 } hint ||
                !DesktopMediaLease.ValidHost(hint.Host) || hint.RelayToken?.Length > 4096 ||
                (hint.ExpiresAt is { } expires && (!double.IsFinite(expires) || expires <= 0)))
                throw new InvalidDataException("The desktop requires a fresh media identity and 48 kHz stereo Opus.");
        }
        else if (request.MediaAudioEndpoint is not null || request.AudioTransport is not (null or "disabled") ||
            request.MediaSessionId is not null)
            throw new InvalidDataException("A silent room cannot offer an audio endpoint.");
    }

    internal static RemoteStreamAcknowledgement Accept(RemoteStreamConfiguration request, bool control)
    {
        if (request.IsStop || (control && request.KeyboardCodeNamespace != Keyboard))
            throw new InvalidOperationException("The current stream did not negotiate physical input.");
        return new(Now, request.StreamConfigurationTransaction, request.StreamRefreshToken,
            request.AudioRedirectionEnabled == true, Transport, null, new RemoteControlAccess(1, 1, control ? "controller" : "observer",
                control ? Guid.NewGuid() : null), KeyboardCodeNamespace: control ? Keyboard : null);
    }

    internal static RemoteControlAccess ValidateReceipt(RemoteStreamConfiguration request, RemoteStreamAcknowledgement ack)
    {
        if (ack.Transaction != request.StreamConfigurationTransaction || ack.Transaction is null ||
            ack.Transaction.Id == Guid.Empty || ack.StreamRefreshToken != request.StreamRefreshToken ||
            ack.ScreenFrameTransport != Transport || ack.AudioEndpointPresent != (request.AudioRedirectionEnabled == true) ||
            ack.FramePresentationAckVersion is not null || ack.SessionTerminationVersion is not null ||
            !double.IsFinite(ack.AcceptedAt) || ack.AcceptedAt <= 0 ||
            ack.KeyboardCodeNamespace is not (null or Keyboard))
            throw new InvalidDataException("The acknowledgement does not match this WebRTC screen request.");
        bool input = ack.KeyboardCodeNamespace == Keyboard;
        if (input && request.KeyboardCodeNamespace != Keyboard)
            throw new InvalidDataException("The host added an input namespace that was not requested.");
        if (ack.ControlAccess is { } access)
        {
            access.Validate();
            if (access.AllowsInput != input)
                throw new InvalidDataException("The host sent contradictory control and keyboard grants.");
            return access;
        }
        // Linux acknowledges the HID namespace only after input approval.
        // Its transaction scopes the local UI and clipboard. The desktop wire
        // never transmits this local owner as an SBRC input lease.
        return new(1, 1, input ? "controller" : "observer", input ? ack.Transaction.Id : null);
    }

    internal static RemoteControlMessage DecodeMessage(WebRtcDesktopLink.Packet packet)
    {
        var message = RemoteControlWire.Decode<RemoteControlMessage>(packet.Payload);
        if (message.Payload is null || message.Payload.Length == 0 || message.InputControlLease is not null ||
            (packet.Type == WebRtcAppSecurePacketType.RemoteDesktop) != (message.Type == "screenData") ||
            (packet.Payload.Length > RemoteControlWire.MaximumInboundFrameBytes && message.Type is not ("screenData" or "clipboard")))
        {
            if (message.Payload is not null) CryptographicOperations.ZeroMemory(message.Payload);
            throw new InvalidDataException("The message does not belong to the authenticated WebRTC desktop channel.");
        }
        return message;
    }

    private sealed record Picture(int Width, int Height, byte[] ImageData, double Timestamp, string Format,
        [property: JsonRequired] bool IsSyncFrame, ulong SequenceNumber);

    internal static byte[] PictureMessage(WindowsDesktopEncodedFrame frame, ulong sequence)
    {
        if (frame.H264Bytes.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("The encoded picture is too large for the WebRTC JSON carrier.");
        var picture = new Picture(frame.Width, frame.Height, frame.H264Bytes, frame.TimestampUnixSeconds,
            "h264", frame.IsKeyFrame, sequence);
        ValidatePicture(picture);
        return RemoteControlWire.EncodeMessage("screenData", picture);
    }

    private static void ValidatePicture(Picture picture)
    {
        if (picture.Width is < 2 or > 8192 || picture.Height is < 2 or > 8192 ||
            (long)picture.Width * picture.Height > 16_777_216 || picture.Format != "h264" || picture.SequenceNumber == 0 ||
            picture.ImageData is not { Length: > 0 and <= 4 * 1024 * 1024 } ||
            !double.IsFinite(picture.Timestamp) || picture.Timestamp < 0.000001 || picture.Timestamp >= ulong.MaxValue / 1_000_000d)
            throw new InvalidDataException("Invalid WebRTC desktop dimensions, sequence, encoding or timestamp.");
        RemoteControlWire.ValidateSlices(picture.ImageData, picture.IsSyncFrame);
    }

    internal static RemoteH264ScreenFrame DecodePicture(WebRtcDesktopLink.Packet packet)
    {
        if (packet.Type != WebRtcAppSecurePacketType.RemoteDesktop)
            throw new InvalidDataException("Video must use the authenticated desktop lane.");
        if (packet.Payload.AsSpan().StartsWith("SBRF"u8)) return RemoteControlWire.DecodeH264Frame(packet.Payload);
        var message = DecodeMessage(packet);
        try
        {
            var picture = RemoteControlWire.Decode<Picture>(message.Payload);
            ValidatePicture(picture);
            return new(picture.ImageData, picture.Width, picture.Height, checked((ulong)(picture.Timestamp * 1_000_000d)),
                picture.SequenceNumber, picture.IsSyncFrame);
        }
        finally { CryptographicOperations.ZeroMemory(message.Payload); }
    }

    internal static RemotePointerEvent Normalize(RemotePointerEvent pointer, int width, int height)
    {
        if (width <= 1 || height <= 1 || !double.IsFinite(pointer.X) || !double.IsFinite(pointer.Y) ||
            pointer.X < 0 || pointer.Y < 0 || pointer.X >= width || pointer.Y >= height)
            throw new InvalidDataException("Pointer is outside the received desktop.");
        return pointer with { X = Math.Min(1d, pointer.X / (width - 1)), Y = Math.Min(1d, pointer.Y / (height - 1)), ClickCount = null };
    }

    internal static RemotePointerEvent ToPixels(RemotePointerEvent pointer, int width, int height)
    {
        if (width <= 1 || height <= 1 || !double.IsFinite(pointer.X) || !double.IsFinite(pointer.Y) ||
            pointer.X is < 0 or > 1 || pointer.Y is < 0 or > 1 || pointer.ClickCount is not null)
            throw new InvalidDataException("WebRTC pointer is outside the normalized display.");
        return pointer with { X = pointer.X * (width - 1), Y = pointer.Y * (height - 1) };
    }

    internal sealed record PhysicalKey(string Type, int KeyCode, string KeyCodeNamespace, double Timestamp);
    internal static PhysicalKey ToWire(RemoteKeyEvent key)
    {
        if (!ToHid.TryGetValue(key.KeyCode, out var usage))
            throw new InvalidDataException("The physical key is not in the negotiated keyboard layout.");
        return new(key.Type, usage, Keyboard, key.Timestamp);
    }

    internal static RemoteKeyEvent FromWire(PhysicalKey key)
    {
        if (key.KeyCodeNamespace != Keyboard || !ToMac.TryGetValue(key.KeyCode, out var mac))
            throw new InvalidDataException("The keyboard event was not in the negotiated HID namespace.");
        return new(key.Type, mac, key.Timestamp);
    }

    internal static bool SupportsKey(int mac) => ToHid.ContainsKey(mac);

    // USB HID keyboard page 0x07 usages to the shared physical key positions
    // accepted by WindowsRemoteInputPolicy. No system or consumer controls.
    private static readonly Dictionary<int, int> ToMac = new()
    {
        [0x04] = 0x00, [0x05] = 0x0b, [0x06] = 0x08, [0x07] = 0x02, [0x08] = 0x0e, [0x09] = 0x03,
        [0x0a] = 0x05, [0x0b] = 0x04, [0x0c] = 0x22, [0x0d] = 0x26, [0x0e] = 0x28, [0x0f] = 0x25,
        [0x10] = 0x2e, [0x11] = 0x2d, [0x12] = 0x1f, [0x13] = 0x23, [0x14] = 0x0c, [0x15] = 0x0f,
        [0x16] = 0x01, [0x17] = 0x11, [0x18] = 0x20, [0x19] = 0x09, [0x1a] = 0x0d, [0x1b] = 0x07,
        [0x1c] = 0x10, [0x1d] = 0x06, [0x1e] = 0x12, [0x1f] = 0x13, [0x20] = 0x14, [0x21] = 0x15,
        [0x22] = 0x17, [0x23] = 0x16, [0x24] = 0x1a, [0x25] = 0x1c, [0x26] = 0x19, [0x27] = 0x1d,
        [0x28] = 0x24, [0x29] = 0x35, [0x2a] = 0x33, [0x2b] = 0x30, [0x2c] = 0x31, [0x2d] = 0x1b,
        [0x2e] = 0x18, [0x2f] = 0x21, [0x30] = 0x1e, [0x31] = 0x2a, [0x33] = 0x29, [0x34] = 0x27,
        [0x35] = 0x32, [0x36] = 0x2b, [0x37] = 0x2f, [0x38] = 0x2c, [0x39] = 0x39, [0x3a] = 0x7a,
        [0x3b] = 0x78, [0x3c] = 0x63, [0x3d] = 0x76, [0x3e] = 0x60, [0x3f] = 0x61, [0x40] = 0x62,
        [0x41] = 0x64, [0x42] = 0x65, [0x43] = 0x6d, [0x44] = 0x67, [0x45] = 0x6f, [0x49] = 0x72,
        [0x4a] = 0x73, [0x4b] = 0x74, [0x4c] = 0x75, [0x4d] = 0x77, [0x4e] = 0x79, [0x4f] = 0x7c,
        [0x50] = 0x7b, [0x51] = 0x7d, [0x52] = 0x7e, [0x53] = 0x47, [0x54] = 0x4b, [0x55] = 0x43,
        [0x56] = 0x4e, [0x57] = 0x45, [0x58] = 0x4c, [0x59] = 0x53, [0x5a] = 0x54, [0x5b] = 0x55,
        [0x5c] = 0x56, [0x5d] = 0x57, [0x5e] = 0x58, [0x5f] = 0x59, [0x60] = 0x5b, [0x61] = 0x5c,
        [0x62] = 0x52, [0x63] = 0x41, [0x64] = 0x0a, [0x65] = 0x6e, [0x67] = 0x51, [0x68] = 0x69,
        [0x69] = 0x6b, [0x6a] = 0x71, [0x6b] = 0x6a, [0x6c] = 0x40, [0x6d] = 0x4f, [0x6e] = 0x50,
        [0x6f] = 0x5a, [0xe0] = 0x3b, [0xe1] = 0x38, [0xe2] = 0x3a, [0xe3] = 0x37, [0xe4] = 0x3e,
        [0xe5] = 0x3c, [0xe6] = 0x3d, [0xe7] = 0x36,
    };
    private static readonly Dictionary<int, int> ToHid = ToMac.ToDictionary(p => p.Value, p => p.Key);
}
