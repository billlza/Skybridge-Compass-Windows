using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Skybridge.WinClient.Services.RemoteControl;

/// <summary>Owns the host identity and explicitly approved authorities. DPAPI protects private keys and the authorization list together.</summary>
public sealed partial class RemoteControlIdentityStore : IDisposable
{
    private const int MaximumStoredBytes = 1_048_576;
    private const int MaximumTrustedPeers = 64;
    private static readonly JsonSerializerOptions PersistenceJson = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _path;
    private readonly FileStream _fileLease;
    private readonly ISessionProtector _protector;
    private readonly ISessionFileCommitter _committer;
    private readonly byte[] _signingPrivateKey;
    private readonly byte[] _kemDecapsulationKey;
    private readonly List<RemoteControlPairingMaterial> _trusted;
    private readonly List<RemoteControlPairingMaterial> _webRtcCompared;
    private readonly List<RemoteControlPairingMaterial> _filePaired;
    private bool _disposed;

    private RemoteControlIdentityStore(string directory, FileStream fileLease, ISessionProtector protector,
        ISessionFileCommitter committer, IdentityDocument document)
    {
        _directory = directory;
        _path = Path.Combine(directory, "remote-control-identity.bin");
        _fileLease = fileLease;
        _protector = protector;
        _committer = committer;
        _signingPrivateKey = document.SigningPrivateKey;
        _kemDecapsulationKey = document.KemDecapsulationKey;
        PublicMaterial = ValidateLocalIdentity(document.DeviceId, document.DeviceName, _signingPrivateKey, _kemDecapsulationKey);
        _trusted = ReadTrustedMaterials(document, PublicMaterial);
        _webRtcCompared = ReadTrustedMaterials(document with { TrustedMaterials = document.WebRtcComparedPeers ?? [] }, PublicMaterial);
        _filePaired = ReadTrustedMaterials(document with { TrustedMaterials = document.LanFilePeers ?? [] }, PublicMaterial);
        foreach (var peer in _webRtcCompared.Concat(_filePaired)) CheckKnownSigner(peer.DeviceId, peer.ProtocolPublicKeyFingerprint);
        _instances = ReadInstances(document);
    }

    private static List<RemoteControlPairingMaterial> ReadTrustedMaterials(IdentityDocument document, RemoteControlPairingMaterial local)
    {
        var trusted = new List<RemoteControlPairingMaterial>();
        if (document.TrustedMaterials.Length > MaximumTrustedPeers)
        { throw new InvalidDataException("Stored remote-control trust exceeds the peer limit."); }
        foreach (var json in document.TrustedMaterials)
        {
            var material = RemoteControlPairingMaterial.Parse(json);
            if (CheckImport(material, local, trusted)) { trusted.Add(material); }
            else { throw new InvalidDataException("Stored remote-control trust contains duplicate records."); }
        }
        return trusted;
    }

    public RemoteControlPairingMaterial PublicMaterial { get; private set; }

    internal sealed record RememberedPeer(string Id, string Name, string Fingerprint, bool RemoteControl, bool LanFiles, bool WebRtc, Guid? Instance = null);
    internal event Action? RememberedPeersChanged;

    internal IReadOnlyList<RememberedPeer> RememberedPeers()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return _trusted.Concat(_filePaired).Concat(_webRtcCompared)
                .DistinctBy(p => (p.DeviceId, p.ProtocolPublicKeyFingerprint))
                .OrderBy(p => p.DeviceName, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.DeviceId, StringComparer.Ordinal)
                .Select(peer => new RememberedPeer(peer.DeviceId, peer.DeviceName, peer.ProtocolPublicKeyFingerprint,
                    _trusted.Any(peer.HasSameProtocolIdentity), _filePaired.Any(peer.HasSameProtocolIdentity),
                    _webRtcCompared.Any(peer.HasSameProtocolIdentity), _instances[peer.DeviceId])).ToArray();
        }
    }

    internal static Task<IReadOnlyList<RememberedPeer>> ReadSavedPeersAsync(string directory, string displayName,
        CancellationToken token, ISessionProtector? protector = null) => Task.Run<IReadOnlyList<RememberedPeer>>(() =>
    {
        using var existing = Open(directory, displayName, protector ?? new DpapiSessionProtector(),
            AtomicSessionFileCommitter.Instance, token, existingOnly: true);
        return existing?.RememberedPeers() ?? [];
    }, token);

    public IReadOnlyList<RemoteControlPairingMaterial> TrustedMaterials
    {
        get { lock (_gate) { ThrowIfDisposed(); return _trusted.ToArray(); } }
    }

    public IReadOnlyCollection<RemoteControlTrustedPeer> TrustedPeers
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                return _trusted.Select(SessionPeer).ToArray();
            }
        }
    }

    public static Task<RemoteControlIdentityStore> LoadOrCreateAsync(string stateDirectory, string displayName,
        CancellationToken cancellationToken = default, ISessionProtector? protector = null) =>
        LoadOrCreateAsync(stateDirectory, displayName, protector ?? new DpapiSessionProtector(),
            AtomicSessionFileCommitter.Instance, cancellationToken);

    internal static Task<RemoteControlIdentityStore> LoadOrCreateAsync(string stateDirectory, string displayName,
        ISessionProtector protector, ISessionFileCommitter committer, CancellationToken cancellationToken = default, Func<string>? readMode = null) =>
        Task.Run(() => Open(stateDirectory, displayName, protector, committer, cancellationToken, existingOnly: false, readMode)
            ?? throw new InvalidOperationException("Local device identity was not created."), cancellationToken);

    private static RemoteControlIdentityStore? Open(string stateDirectory, string displayName,
        ISessionProtector protector, ISessionFileCommitter committer, CancellationToken cancellationToken, bool existingOnly, Func<string>? readMode = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(committer);
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.GetFullPath(stateDirectory);
        if (existingOnly)
        {
            try
            {
                RejectLink(directory);
                RejectLink(Path.Combine(directory, "remote-control-identity.bin"));
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
        if (!existingOnly) Directory.CreateDirectory(directory);
        RejectLink(directory);
        var lockPath = Path.Combine(directory, ".remote-control-identity.lock");
        RejectLinkIfPresent(lockPath);
        var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        IdentityDocument? document = null;
        byte[] protectedPreimage = [];
        var transferred = false;
        try
        {
            var path = Path.Combine(directory, "remote-control-identity.bin");
            RejectLinkIfPresent(path);
            var created = false;
            try { document = ReadDocument(path, protector, out protectedPreimage); }
            catch (FileNotFoundException)
            {
                if (existingOnly) return null;
                cancellationToken.ThrowIfCancellationRequested();
                document = CreateDocument(displayName);
                created = true;
            }
            ValidateDocumentSchema(document);
            cancellationToken.ThrowIfCancellationRequested();
            var store = new RemoteControlIdentityStore(directory, lease, protector, committer, document);
            try
            {
                if (!existingOnly) store.PrepareHandshakeMode(readMode, document, created, protectedPreimage, cancellationToken);
                transferred = true;
                return store;
            }
            catch
            {
                store.Dispose();
                throw;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedPreimage);
            if (document?.QPeriaptPrivateKey is not null) { CryptographicOperations.ZeroMemory(document.QPeriaptPrivateKey); }
            if (!transferred)
            {
                lease.Dispose();
                if (document?.SigningPrivateKey is not null) { CryptographicOperations.ZeroMemory(document.SigningPrivateKey); }
                if (document?.KemDecapsulationKey is not null) { CryptographicOperations.ZeroMemory(document.KemDecapsulationKey); }
            }
        }
    }

    internal byte[] SignConnectionCodeChallenge(CurrentPathAdmissionChallenge challenge, CurrentPathProtocolIdentityBinding binding)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var signer = CurrentPathMldsa65AdmissionSigner.ImportPrivateKey(_signingPrivateKey);
            return signer.SignAdmissionChallenge(challenge, binding);
        }
    }

    internal byte[] SignInstalledWebRtcJoin(string room, string issuer, RemoteControlPairingMaterial installed,
        CurrentPathWebRtcSignalingPayload challenge)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            RequireCurrentMode();
            var transcript = WebRtcJoinReceipt.Transcript(room, issuer, PublicMaterial.DeviceId, installed, challenge);
            using var signer = DesktopSigningKey.ImportPrivate(_signingPrivateKey);
            return signer.SignData(transcript);
        }
    }

    public WebRtcProductPqcHandshakeCryptoProvider CreateCryptoProvider()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            RequireCurrentMode();
            var expanded = _qSession is null ? [] : QPeriaptKeyEncoding.ExportPrivate(RequirePolicyKey());
            try
            {
                var options = new WebRtcProductPqcHandshakeCryptoProviderOptions(
                    _signingPrivateKey, ReadOnlyMemory<byte>.Empty,
                    PublicMaterial.MlKem768PublicKey.IsEmpty ? ReadOnlyMemory<byte>.Empty : _kemDecapsulationKey,
                    _qSession, ReadOnlyMemory<byte>.Empty, expanded,
                    localXWingSeed: _xWingSeed ?? []);
                return new WebRtcProductPqcHandshakeCryptoProvider(options, RequireCurrentMode);
            }
            finally { CryptographicOperations.ZeroMemory(expanded); }
        }
    }

    internal WebRtcProductPqcHandshakeCryptoProvider CreateInitiatorCryptoProvider(string peerDeviceId, string fingerprint)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var canonical = RemoteControlHandshakeBinding.CanonicalDeviceId(peerDeviceId);
            var peer = _trusted.SingleOrDefault(item => item.DeviceId == canonical &&
                item.ProtocolPublicKeyFingerprint == fingerprint)
                ?? throw new InvalidOperationException("The selected device does not match a paired protocol identity.");
            return CreateWebRtcInitiator(peer);
        }
    }

    // A provisional room candidate is only an expected signer for this handshake.
    // This method neither imports an authority nor grants a remote-control capability.
    internal WebRtcProductPqcHandshakeCryptoProvider CreateWebRtcInitiator(RemoteControlPairingMaterial peer, WebRtcRoomIdentity? room = null)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var preferred = ExistingInitiatorSuite(peer);
            return CreateInitiator(peer, room is null ? preferred : room.SelectSuite(peer, preferred));
        }
    }

    internal WebRtcProductPqcHandshakeCryptoProvider CreateFileInitiator(PairedHandshakePlan plan)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (!_trusted.Concat(_filePaired).Any(p => p.HasSameProtocolIdentity(plan.Peer)))
                throw new InvalidOperationException("The file pairing ended before the handshake.");
            return CreateInitiator(plan.Peer, plan.SuiteWireId);
        }
    }

    private ushort ExistingInitiatorSuite(RemoteControlPairingMaterial peer)
    {
        RequireCurrentMode();
        peer.RequireInitiatorKem();
        if (peer.HasQPeriaptKey && PublicMaterial.HasQPeriaptKey)
            return WebRtcProductHandshakeCodec.SuiteQPeriaptPolicyBound;
        if (peer.HasXWingKey && PublicMaterial.HasXWingKey)
            return WebRtcProductHandshakeCodec.SuiteXWingMldsa65;
        if (!peer.MlKem768PublicKey.IsEmpty && !PublicMaterial.MlKem768PublicKey.IsEmpty)
            return _mode == DesktopPqcMode.MlKem ? WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65
                : WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65ForwardSecure;
        throw new PlatformNotSupportedException("No shared post-quantum suite is permitted by the current device policies.");
    }

    private WebRtcProductPqcHandshakeCryptoProvider CreateInitiator(RemoteControlPairingMaterial peer, ushort suite)
    {
        CheckKnownSigner(peer.DeviceId, peer.ProtocolPublicKeyFingerprint);
        var preferred = ExistingInitiatorSuite(peer);
        if (suite != preferred && !(preferred == WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65ForwardSecure
            && suite == WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65))
            throw new InvalidDataException("The selection does not match the current handshake authority.");
        var soa = new RemoteControlHandshakeSoa(RemoteControlHandshakeBinding.PeerId(PublicMaterial.DeviceId),
            RemoteControlHandshakeBinding.PeerId(peer.DeviceId), RandomNumberGenerator.GetBytes(16));
        bool q = suite == WebRtcProductHandshakeCodec.SuiteQPeriaptPolicyBound;
        bool xwing = suite == WebRtcProductHandshakeCodec.SuiteXWingMldsa65;
        var options = new WebRtcProductPqcHandshakeCryptoProviderOptions(
            _signingPrivateKey, q || xwing ? ReadOnlyMemory<byte>.Empty : peer.MlKem768PublicKey,
            ReadOnlyMemory<byte>.Empty, q ? RequirePolicySession() : null,
            q ? peer.QPeriaptPublicKey : ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty,
            soa.EncodeTlv(), suite, peerXWing: xwing ? peer.XWingPublicKey : ReadOnlyMemory<byte>.Empty);
        return new WebRtcProductPqcHandshakeCryptoProvider(options, RequireCurrentMode);
    }

    /// <summary>Must be invoked only for an explicit user import or a verified, locally approved PIB transaction. The returned change is published after durable commit.</summary>
    public Task<bool> ImportTrustedPeerAsync(RemoteControlPairingMaterial material, CancellationToken cancellationToken = default)
        => ImportTrustedPeerCoreAsync(material, null, cancellationToken);

    internal Task<bool> ImportApprovedPibPeerAsync(RemoteControlPairingMaterial material, Action requireCommit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requireCommit);
        return ImportTrustedPeerCoreAsync(material, requireCommit, cancellationToken);
    }

    private Task<bool> ImportTrustedPeerCoreAsync(RemoteControlPairingMaterial material, Action? requireCommit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(material);
        return Task.Run(() =>
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                requireCommit?.Invoke();
                var upgradeIndex = _trusted.FindIndex(peer => peer.CanAddKemMaterial(material));
                if (upgradeIndex >= 0)
                {
                    var upgraded = new List<RemoteControlPairingMaterial>(_trusted);
                    upgraded[upgradeIndex] = material;
                    Persist(upgraded, cancellationToken, requireCommit);
                    _trusted[upgradeIndex] = material;
                    RememberedPeersChanged?.Invoke();
                    return true;
                }
                if (!CheckImport(material)) { return false; }
                RequireLanPeerCapacity(material);
                if (_trusted.Count >= MaximumTrustedPeers) { throw new InvalidOperationException("The remote-control trusted peer limit is reached."); }
                var replacement = new List<RemoteControlPairingMaterial>(_trusted) { material };
                Persist(replacement, cancellationToken, requireCommit);
                _trusted.Add(material);
                RememberedPeersChanged?.Invoke();
                return true;
            }
        }, cancellationToken);
    }

    internal (RemoteControlPairingMaterial? Compared, RemoteControlPairingMaterial? PreviouslyTrusted) FindWebRtcIdentity(string deviceId, string? fingerprint)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var id = RemoteControlHandshakeBinding.CanonicalDeviceId(deviceId);
            CheckKnownSigner(id, fingerprint);
            return (_webRtcCompared.SingleOrDefault(p => p.DeviceId == id), _trusted.SingleOrDefault(p => p.DeviceId == id));
        }
    }

    private void CheckKnownSigner(string id, string? fingerprint)
    {
        if (PublicMaterial.DeviceId == id || PublicMaterial.ProtocolPublicKeyFingerprint == fingerprint ||
            _webRtcCompared.Concat(_trusted).Concat(_filePaired).Any(p => (p.DeviceId == id && fingerprint != null && p.ProtocolPublicKeyFingerprint != fingerprint) ||
                (p.DeviceId != id && p.ProtocolPublicKeyFingerprint == fingerprint)))
            throw new InvalidDataException("This device conflicts with an existing signed identity.");
    }

    internal void RememberComparedWebRtcPeer(RemoteControlPairingMaterial peer, CancellationToken token)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            token.ThrowIfCancellationRequested();
            CheckKnownSigner(peer.DeviceId, peer.ProtocolPublicKeyFingerprint);
            if (_webRtcCompared.Any(p => p.HasSameProtocolIdentity(peer))) return;
            if (_webRtcCompared.Count >= MaximumTrustedPeers) throw new InvalidOperationException("The remembered WebRTC device limit is reached.");
            var replacement = new List<RemoteControlPairingMaterial>(_webRtcCompared) { peer };
            Persist(_trusted, token, compared: replacement);
            _webRtcCompared.Add(peer);
            RememberedPeersChanged?.Invoke();
        }
    }

    private bool CheckImport(RemoteControlPairingMaterial material)
    {
        CheckKnownSigner(material.DeviceId, material.ProtocolPublicKeyFingerprint);
        return CheckImport(material, PublicMaterial, _trusted);
    }

    private static bool CheckImport(RemoteControlPairingMaterial material, RemoteControlPairingMaterial local,
        IReadOnlyCollection<RemoteControlPairingMaterial> trusted)
    {
        if (material.DeviceId == local.DeviceId || material.ProtocolPublicKeyFingerprint == local.ProtocolPublicKeyFingerprint)
        { throw new InvalidDataException("The local host identity cannot authorize itself as a remote controller."); }
        foreach (var existing in trusted)
        {
            if (existing.DeviceId == material.DeviceId || existing.ProtocolPublicKeyFingerprint == material.ProtocolPublicKeyFingerprint)
            {
                if (existing.HasSameAuthority(material) ||
                    (material.IsProtocolIdentityOnly && existing.HasSameProtocolIdentity(material))) { return false; }
                throw new InvalidDataException("Pairing material conflicts with an already trusted device identity or public key.");
            }
        }
        return true;
    }

    private void Persist(IReadOnlyCollection<RemoteControlPairingMaterial> trusted, CancellationToken cancellationToken,
        Action? requireCommit = null, IReadOnlyCollection<RemoteControlPairingMaterial>? compared = null,
        IReadOnlyCollection<RemoteControlPairingMaterial>? filePeers = null)
    {
        var instances = NextInstances(trusted.Concat(compared ?? _webRtcCompared).Concat(filePeers ?? _filePaired));
        var expanded = _qSession is null ? _dormantQKey?.ToArray() : QPeriaptKeyEncoding.ExportPrivate(RequirePolicyKey());
        var document = new IdentityDocument(expanded is null ? 1 : 2, PublicMaterial.DeviceId, PublicMaterial.DeviceName,
            _signingPrivateKey, _kemDecapsulationKey, trusted.Select(peer => peer.ToJson()).ToArray(), expanded, expanded is not null,
            (compared ?? _webRtcCompared).Select(peer => peer.ToJson()).ToArray(), (filePeers ?? _filePaired).Select(peer => peer.ToJson()).ToArray(), instances);
        byte[] plaintext;
        try { plaintext = JsonSerializer.SerializeToUtf8Bytes(document, PersistenceJson); }
        finally { if (expanded is not null) CryptographicOperations.ZeroMemory(expanded); }
        byte[]? encrypted = null;
        string? temporaryPath = null;
        try
        {
            encrypted = _protector.Protect(plaintext);
            if (encrypted.Length == 0 || encrypted.Length > MaximumStoredBytes)
            { throw new InvalidDataException("Protected remote-control identity exceeds the stored size limit."); }
            cancellationToken.ThrowIfCancellationRequested();
            temporaryPath = Path.Combine(_directory, $".remote-control-identity.{Guid.NewGuid():N}.tmp");
            using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough))
            {
                output.Write(encrypted);
                output.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // This is effect admission. Once atomic replacement starts, a later
            // cancellation cannot retract a durable trust commit.
            requireCommit?.Invoke();
            _committer.Commit(temporaryPath, _path);
            _instances = instances;
            temporaryPath = null;
        }
        catch (Exception failure)
        {
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                { throw new AggregateException("Remote-control identity commit and temporary-file cleanup failed.", failure, cleanup); }
            }
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (encrypted is not null) { CryptographicOperations.ZeroMemory(encrypted); }
        }
    }

    private static IdentityDocument ReadDocument(string path, ISessionProtector protector, out byte[] protectedPreimage)
    {
        protectedPreimage = [];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > MaximumStoredBytes) { throw new InvalidDataException("Stored remote-control identity has an invalid size."); }
        var encrypted = new byte[(int)stream.Length];
        stream.ReadExactly(encrypted);
        byte[]? plaintext = null;
        try
        {
            plaintext = protector.Unprotect(encrypted);
            if (plaintext.Length is <= 0 or > MaximumStoredBytes) { throw new InvalidDataException("Unprotected remote-control identity has an invalid size."); }
            var document = JsonSerializer.Deserialize<IdentityDocument>(plaintext, PersistenceJson)
                ?? throw new InvalidDataException("Stored remote-control identity is empty.");
            protectedPreimage = (byte[])encrypted.Clone();
            return document;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
            if (plaintext is not null) { CryptographicOperations.ZeroMemory(plaintext); }
        }
    }

    private static IdentityDocument CreateDocument(string displayName)
    {
        using var signing = DesktopSigningKey.Generate();
        using var kem = DesktopKemKey.Generate();
        return new IdentityDocument(1, "id:" + Guid.NewGuid().ToString("D"), displayName,
            signing.ExportMLDsaPrivateKey(), kem.ExportDecapsulationKey(), []);
    }

    private static RemoteControlPairingMaterial ValidateLocalIdentity(string deviceId, string deviceName,
        byte[] signingPrivateKey, byte[] kemDecapsulationKey)
    {
        using var signer = DesktopSigningKey.ImportPrivate(signingPrivateKey);
        using var kem = DesktopKemKey.ImportPrivate(kemDecapsulationKey);
        var publicSigningKey = signer.ExportMLDsaPublicKey();
        var publicKemKey = kem.ExportEncapsulationKey();
        using var verifier = DesktopSigningKey.ImportPublic(publicSigningKey);
        var challenge = "SkyBridge-Identity-Storage-Check"u8.ToArray();
        var signature = signer.SignData(challenge);
        if (!verifier.VerifyData(challenge, signature))
        { throw new CryptographicException("Stored protocol signing identity does not verify its own public key."); }
        using var encapsulator = DesktopKemKey.ImportPublic(publicKemKey);
        encapsulator.Encapsulate(out var ciphertext, out var secret);
        byte[]? recovered = null;
        try
        {
            recovered = kem.Decapsulate(ciphertext);
            if (!CryptographicOperations.FixedTimeEquals(secret, recovered))
            { throw new CryptographicException("Stored KEM identity does not match its public key."); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            if (recovered is not null) { CryptographicOperations.ZeroMemory(recovered); }
        }
        return RemoteControlPairingMaterial.Create(deviceId, deviceName, publicSigningKey, publicKemKey);
    }

    private static void RejectLinkIfPresent(string path)
    {
        try { RejectLink(path); }
        catch (FileNotFoundException) { return; }
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        { throw new IOException("Remote-control identity storage must not use a filesystem link."); }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        CancellationTokenSource[] lifetimes;
        lock (_gate)
        {
            if (_disposed) { return; }
            CryptographicOperations.ZeroMemory(_signingPrivateKey);
            CryptographicOperations.ZeroMemory(_kemDecapsulationKey);
            if (_dormantQKey is not null) CryptographicOperations.ZeroMemory(_dormantQKey);
            if (_xWingSeed is not null) CryptographicOperations.ZeroMemory(_xWingSeed);
            _qKey?.Dispose();
            _disposed = true;
            lifetimes = _lifetimes.Values.ToArray();
            _lifetimes.Clear();
            _fileLease.Dispose();
        }
        List<Exception>? failures = null;
        foreach (var lifetime in lifetimes)
        {
            try { lifetime.Cancel(); }
            catch (AggregateException error) { (failures ??= []).Add(error); }
            finally { lifetime.Dispose(); }
        }
        if (failures is not null) throw new AggregateException("Failed to retire paired sessions.", failures);
    }

    private sealed record IdentityDocument(int SchemaVersion, string DeviceId, string DeviceName,
        byte[] SigningPrivateKey, byte[] KemDecapsulationKey, string[] TrustedMaterials,
        byte[]? QPeriaptPrivateKey = null, bool QPeriaptEnrolled = false, string[]? WebRtcComparedPeers = null, string[]? LanFilePeers = null,
        Dictionary<string, Guid?>? PairingInstances = null);
}
