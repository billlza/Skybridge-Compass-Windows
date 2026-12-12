using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Skybridge.WinClient.Services.RemoteControl;

/// <summary>Public protocol identity approved by an explicit pairing action. KEM
/// availability is separate: PIB can approve a signer before any KEM is refreshed.</summary>
public sealed class RemoteControlPairingMaterial
{
    private const int MaximumJsonCharacters = 32_768;
    private readonly byte[] _protocolPublicKey;
    private readonly byte[] _kemPublicKey;
    private readonly byte[] _qPublicKey;
    private readonly byte[] _xWingPublicKey;

    private RemoteControlPairingMaterial(string deviceId, string deviceName,
        ReadOnlySpan<byte> protocolPublicKey, ReadOnlySpan<byte> kemPublicKey, ReadOnlySpan<byte> qPublicKey = default,
        ReadOnlySpan<byte> xWingPublicKey = default, bool protocolIdentityOnly = false)
    {
        DeviceId = RemoteControlHandshakeBinding.CanonicalDeviceId(deviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceName);
        var name = deviceName.Trim();
        if (name.Length > 128 || name.Any(char.IsControl))
        { throw new InvalidDataException("Pairing device name must contain at most 128 printable characters."); }
        DeviceName = name;
        var identity = new WebRtcProductProtocolIdentityPublicKey(WebRtcProductSignatureAlgorithm.MlDsa65, protocolPublicKey.ToArray());
        if ((!kemPublicKey.IsEmpty && kemPublicKey.Length != 1184) ||
            (!qPublicKey.IsEmpty && qPublicKey.Length != QPeriaptKeyEncoding.PublicLength) ||
            (!xWingPublicKey.IsEmpty && xWingPublicKey.Length != DesktopXWing.PublicSize) ||
            (protocolIdentityOnly != (kemPublicKey.IsEmpty && qPublicKey.IsEmpty && xWingPublicKey.IsEmpty)))
        { throw new InvalidDataException("Pairing requires an explicit identity-only state or at least one correctly sized KEM key."); }
        _protocolPublicKey = identity.PublicKey.ToArray();
        _kemPublicKey = kemPublicKey.ToArray();
        _qPublicKey = qPublicKey.ToArray();
        _xWingPublicKey = xWingPublicKey.ToArray();
        ProtocolPublicKeyFingerprint = identity.AuthoritativeFingerprint;
    }

    public string DeviceId { get; }
    public string DeviceName { get; }
    public string ProtocolSigningAlgorithm => "ML-DSA-65";
    public string ProtocolPublicKeyFingerprint { get; }
    public ReadOnlyMemory<byte> ProtocolPublicKey => _protocolPublicKey.ToArray();
    public ReadOnlyMemory<byte> MlKem768PublicKey => _kemPublicKey.ToArray();
    public ReadOnlyMemory<byte> QPeriaptPublicKey => _qPublicKey.ToArray();
    internal ReadOnlyMemory<byte> XWingPublicKey => _xWingPublicKey.ToArray();
    internal bool HasXWingKey => _xWingPublicKey.Length != 0;
    public bool IsProtocolIdentityOnly => _kemPublicKey.Length == 0 && !HasQPeriaptKey && !HasXWingKey;
    public bool HasQPeriaptKey => _qPublicKey.Length != 0;
    public byte[] IdentityPublicKeyWire => new WebRtcProductProtocolIdentityPublicKey(
        WebRtcProductSignatureAlgorithm.MlDsa65, _protocolPublicKey).Encode();

    public static RemoteControlPairingMaterial Create(string deviceId, string deviceName,
        ReadOnlySpan<byte> protocolPublicKey, ReadOnlySpan<byte> mlKem768PublicKey) =>
        new(deviceId, deviceName, protocolPublicKey, mlKem768PublicKey);

    internal static RemoteControlPairingMaterial CreatePolicyBound(string deviceId, string name,
        ReadOnlySpan<byte> protocolKey, ReadOnlySpan<byte> legacyKemKey, ReadOnlySpan<byte> qKey,
        ReadOnlySpan<byte> xWingKey = default) =>
        new(deviceId, name, protocolKey, legacyKemKey, qKey, xWingKey);

    // Creates public material only; callers still need a verified PIB transcript and
    // explicit local approval before importing it into the durable authority store.
    internal static RemoteControlPairingMaterial CreateProtocolIdentity(string deviceId, string name,
        ReadOnlySpan<byte> protocolKey) => new(deviceId, name, protocolKey, [], protocolIdentityOnly: true);

    internal bool HasSameProtocolIdentity(RemoteControlPairingMaterial other) =>
        DeviceId == other.DeviceId && ProtocolPublicKeyFingerprint == other.ProtocolPublicKeyFingerprint &&
        _protocolPublicKey.AsSpan().SequenceEqual(other._protocolPublicKey);

    internal bool CanAddKemMaterial(RemoteControlPairingMaterial replacement) =>
        HasSameProtocolIdentity(replacement) &&
        (_kemPublicKey.Length == 0 || _kemPublicKey.AsSpan().SequenceEqual(replacement._kemPublicKey)) &&
        (_qPublicKey.Length == 0 || _qPublicKey.AsSpan().SequenceEqual(replacement._qPublicKey)) &&
        (!HasXWingKey || _xWingPublicKey.AsSpan().SequenceEqual(replacement._xWingPublicKey)) &&
        ((!HasXWingKey && replacement.HasXWingKey) ||
         (_kemPublicKey.Length == 0 && replacement._kemPublicKey.Length != 0) ||
         (_qPublicKey.Length == 0 && replacement._qPublicKey.Length != 0));

    internal void RequireInitiatorKem()
    {
        if (IsProtocolIdentityOnly)
            throw new InvalidOperationException("The paired protocol identity has no KEM public key. An authenticated key refresh is required before initiating a connection.");
    }

    /// <summary>protocolPublicKey is the raw ML-DSA-65 public key; its algorithm is explicit, and the fingerprint is recomputed.</summary>
    public string ToJson() => JsonSerializer.Serialize(new
    {
        // Version 1 holds the admitted, nonempty set of algorithm-tagged keys.
        // Version 2 explicitly represents a protocol identity without any KEM keys.
        schemaVersion = IsProtocolIdentityOnly ? 2 : 1,
        deviceId = DeviceId,
        name = DeviceName,
        protocolSigningAlgorithm = ProtocolSigningAlgorithm,
        protocolPublicKey = _protocolPublicKey,
        protocolPublicKeyFingerprint = ProtocolPublicKeyFingerprint,
        kemPublicKeys = ExportKemKeys()
    }, new JsonSerializerOptions { WriteIndented = true });

    public static RemoteControlPairingMaterial Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        if (json.Length > MaximumJsonCharacters) { throw new InvalidDataException("Pairing material exceeds the supported size."); }
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        RequireFields(root, "schemaVersion", "deviceId", "name", "protocolSigningAlgorithm", "protocolPublicKey", "protocolPublicKeyFingerprint", "kemPublicKeys");
        if (root.GetProperty("schemaVersion").ValueKind != JsonValueKind.Number ||
            !root.GetProperty("schemaVersion").TryGetInt32(out var version) || version is not (1 or 2) ||
            RequireString(root, "protocolSigningAlgorithm") != "ML-DSA-65")
        { throw new InvalidDataException("Pairing material requires schema version 1 or 2 and ML-DSA-65."); }
        var kemKeys = root.GetProperty("kemPublicKeys");
        if (kemKeys.ValueKind != JsonValueKind.Array ||
            (version == 1 ? kemKeys.GetArrayLength() is < 1 or > 3 : kemKeys.GetArrayLength() != 0))
        { throw new InvalidDataException("Pairing schema 1 requires one to three KEM keys; schema 2 requires the explicit empty KEM array."); }
        byte[] legacyKey = [], qKey = [], xWingKey = [];
        var suites = new HashSet<ushort>();
        byte[] publicKey;
        try
        {
            publicKey = Convert.FromBase64String(RequireString(root, "protocolPublicKey"));
            foreach (var kem in kemKeys.EnumerateArray())
            {
                RequireFields(kem, "suiteWireId", "publicKey");
                if (kem.GetProperty("suiteWireId").ValueKind != JsonValueKind.Number ||
                    !kem.GetProperty("suiteWireId").TryGetUInt16(out var suite) ||
                    suite is not (WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65 or WebRtcProductHandshakeCodec.SuiteQPeriaptPolicyBound
                        or WebRtcProductHandshakeCodec.SuiteXWingMldsa65) ||
                    !suites.Add(suite))
                { throw new InvalidDataException("Pairing keys require distinct supported KEM suite identifiers."); }
                var key = Convert.FromBase64String(RequireString(kem, "publicKey"));
                if (suite == WebRtcProductHandshakeCodec.SuiteQPeriaptPolicyBound) { qKey = key; }
                else if (suite == WebRtcProductHandshakeCodec.SuiteXWingMldsa65) { xWingKey = key; }
                else { legacyKey = key; }
                if (key.Length == 0) throw new InvalidDataException("Pairing keys cannot be empty.");
            }
        }
        catch (FormatException ex) { throw new InvalidDataException("Pairing public keys are not valid base64.", ex); }
        var material = version == 2
            ? CreateProtocolIdentity(RequireString(root, "deviceId"), RequireString(root, "name"), publicKey)
            : CreatePolicyBound(RequireString(root, "deviceId"), RequireString(root, "name"), publicKey, legacyKey, qKey, xWingKey);
        if (!string.Equals(material.ProtocolPublicKeyFingerprint, RequireString(root, "protocolPublicKeyFingerprint"), StringComparison.Ordinal))
        { throw new InvalidDataException("Pairing protocol fingerprint does not match its algorithm and public key."); }
        return material;
    }

    internal bool HasSameAuthority(RemoteControlPairingMaterial other) =>
        HasSameProtocolIdentity(other) && _kemPublicKey.AsSpan().SequenceEqual(other._kemPublicKey) &&
        _qPublicKey.AsSpan().SequenceEqual(other._qPublicKey) &&
        _xWingPublicKey.AsSpan().SequenceEqual(other._xWingPublicKey);

    internal IReadOnlyList<KemKey> ExportKemKeys()
    {
        var result = new List<KemKey>(3);
        if (HasQPeriaptKey) { result.Add(new(WebRtcProductHandshakeCodec.SuiteQPeriaptPolicyBound, _qPublicKey.ToArray())); }
        if (HasXWingKey) { result.Add(new(WebRtcProductHandshakeCodec.SuiteXWingMldsa65, _xWingPublicKey.ToArray())); }
        if (_kemPublicKey.Length != 0) { result.Add(new(WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65, _kemPublicKey.ToArray())); }
        return result;
    }

    internal sealed record KemKey([property: JsonPropertyName("suiteWireId")] ushort Suite,
        [property: JsonPropertyName("publicKey")] byte[] PublicKey);

    private static string RequireString(JsonElement element, string name)
    {
        var value = element.GetProperty(name);
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
        { throw new InvalidDataException($"Pairing {name} must be a nonempty string."); }
        return value.GetString()!;
    }

    private static void RequireFields(JsonElement element, params string[] fields)
    {
        if (element.ValueKind != JsonValueKind.Object) { throw new InvalidDataException("Pairing material must contain an object."); }
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!names.Add(property.Name) || !fields.Contains(property.Name, StringComparer.Ordinal))
            { throw new InvalidDataException("Pairing material contains duplicate or unsupported fields."); }
        }
        if (names.Count != fields.Length) { throw new InvalidDataException("Pairing material is missing required fields."); }
    }
}
