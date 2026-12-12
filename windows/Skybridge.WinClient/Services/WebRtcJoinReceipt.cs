using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.Services;

internal static class WebRtcJoinReceipt
{
    internal static byte[] Transcript(string room, string issuer, string receiver,
        RemoteControlPairingMaterial installed, CurrentPathWebRtcSignalingPayload join)
    {
        if (RemoteControlHandshakeBinding.CanonicalDeviceId(issuer) != installed.DeviceId ||
            RemoteControlHandshakeBinding.CanonicalDeviceId(receiver) == installed.DeviceId ||
            join.JoinReceiptNonce is not { Length: 32 } nonce || join.JoinReceiptSignature is not null ||
            join.ProtocolSigningAlgorithm != "ML-DSA-65" ||
            join.ProtocolPublicKeyFingerprint != installed.ProtocolPublicKeyFingerprint ||
            join.ProtocolPublicKeyBytes is not { } signer || !signer.AsSpan().SequenceEqual(installed.ProtocolPublicKey.Span) ||
            join.KemPublicKeys is not { Count: > 0 and <= 8 } keys)
            throw new InvalidDataException("JOIN receipt does not match the installed peer identity.");

        using var bytes = new MemoryStream();
        bytes.Write("SkyBridge/WebRTC/JoinReceipt/v1\0"u8);
        Span<byte> u32 = stackalloc byte[4];
        foreach (string text in new[] { room, issuer, receiver, join.ProtocolSigningAlgorithm, join.ProtocolPublicKeyFingerprint })
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            if (utf8.Length is < 1 or > 160) throw new InvalidDataException("Invalid JOIN receipt binding length.");
            BinaryPrimitives.WriteUInt32BigEndian(u32, (uint)utf8.Length);
            bytes.Write(u32); bytes.Write(utf8);
        }
        bytes.Write(nonce);
        Span<byte> u16 = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(u16, (ushort)keys.Count); bytes.Write(u16);
        ushort? previous = null;
        bool sawMlKem = false, sawQPeriapt = false, sawXWing = false;
        foreach (var key in keys.OrderBy(key => key.SuiteWireId))
        {
            var admitted = key.SuiteWireId switch {
                WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65 or WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65ForwardSecure => installed.MlKem768PublicKey,
                WebRtcProductHandshakeCodec.SuiteXWingMldsa65 => installed.XWingPublicKey,
                WebRtcProductHandshakeCodec.SuiteQPeriaptPolicyBound => installed.QPeriaptPublicKey,
                _ => throw new InvalidDataException("JOIN receipt includes an uninstalled KEM suite.")
            };
            if (previous == key.SuiteWireId || admitted.IsEmpty || !admitted.Span.SequenceEqual(key.PublicKey))
                throw new InvalidDataException("JOIN receipt includes a duplicate or replaced KEM key.");
            previous = key.SuiteWireId;
            if (key.SuiteWireId == WebRtcProductHandshakeCodec.SuiteQPeriaptPolicyBound) sawQPeriapt = true;
            else if (key.SuiteWireId == WebRtcProductHandshakeCodec.SuiteXWingMldsa65) sawXWing = true;
            else sawMlKem = true;
            BinaryPrimitives.WriteUInt16BigEndian(u16, key.SuiteWireId);
            bytes.Write(u16); bytes.Write(SHA256.HashData(key.PublicKey));
        }
        if (sawMlKem != !installed.MlKem768PublicKey.IsEmpty || sawQPeriapt != installed.HasQPeriaptKey || sawXWing != installed.HasXWingKey)
            throw new InvalidDataException("JOIN receipt omits an installed KEM key.");
        return bytes.ToArray();
    }
}
