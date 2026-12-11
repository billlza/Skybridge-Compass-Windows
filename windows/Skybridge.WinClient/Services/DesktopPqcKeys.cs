using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Skybridge.WinClient.Services;

// Select a provider only at key import. A native import, signature or KEM failure
// is final. Both backends consume the same FIPS 204 and FIPS 203 encodings.
internal sealed class DesktopSigningKey : IDisposable
{
    private static readonly MLDsaParameters Parameters = MLDsaParameters.ml_dsa_65;
    private readonly MLDsa? _native;
    private readonly byte[]? _private;
    private readonly MLDsaPublicKeyParameters? _public;
    private bool _disposed;

    private DesktopSigningKey(MLDsa native) => _native = native;
    private DesktopSigningKey(MLDsaPublicKeyParameters key) => _public = key;
    private DesktopSigningKey(MLDsaPrivateKeyParameters key)
    {
        _public = key.GetPublicKey();
        _private = key.GetEncoded();
    }

    internal static DesktopSigningKey Generate()
    {
        if (MLDsa.IsSupported) return new(MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65));
        byte[] seed = RandomNumberGenerator.GetBytes(MLDsaAlgorithm.MLDsa65.PrivateSeedSizeInBytes);
        try { return new(MLDsaPrivateKeyParameters.FromSeed(Parameters, seed)); }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    internal static DesktopSigningKey ImportPrivate(ReadOnlySpan<byte> bytes, bool portable = false)
    {
        var algorithm = MLDsaAlgorithm.MLDsa65;
        bool seed = bytes.Length == algorithm.PrivateSeedSizeInBytes;
        if (!seed && bytes.Length != algorithm.PrivateKeySizeInBytes)
            throw new CryptographicException("Invalid ML-DSA-65 private key length.");
        if (!portable && MLDsa.IsSupported)
            return new(seed ? MLDsa.ImportMLDsaPrivateSeed(algorithm, bytes) : MLDsa.ImportMLDsaPrivateKey(algorithm, bytes));
        var raw = bytes.ToArray();
        try { return new(seed ? MLDsaPrivateKeyParameters.FromSeed(Parameters, raw) : MLDsaPrivateKeyParameters.FromEncoding(Parameters, raw)); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    internal static DesktopSigningKey ImportPublic(ReadOnlySpan<byte> bytes, bool portable = false)
    {
        if (bytes.Length != MLDsaAlgorithm.MLDsa65.PublicKeySizeInBytes)
            throw new CryptographicException("Invalid ML-DSA-65 public key length.");
        return !portable && MLDsa.IsSupported
            ? new(MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa65, bytes))
            : new(MLDsaPublicKeyParameters.FromEncoding(Parameters, bytes.ToArray()));
    }

    internal byte[] ExportMLDsaPrivateKey()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _native?.ExportMLDsaPrivateKey() ?? _private?.ToArray() ?? throw new CryptographicException("A signing key is required.");
    }

    internal byte[] ExportMLDsaPublicKey()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _native?.ExportMLDsaPublicKey() ?? _public!.GetEncoded();
    }

    internal byte[] SignData(ReadOnlySpan<byte> data, ReadOnlySpan<byte> context = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_native is not null) return _native.SignData(data.ToArray(), context.ToArray());
        if (_private is null) throw new CryptographicException("A signing key is required.");
        var signer = new MLDsaSigner(Parameters, false);
        signer.Init(true, new ParametersWithContext(MLDsaPrivateKeyParameters.FromEncoding(Parameters, _private), context));
        signer.BlockUpdate(data);
        return signer.GenerateSignature();
    }

    internal bool VerifyData(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> context = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (signature.Length != MLDsaAlgorithm.MLDsa65.SignatureSizeInBytes) return false;
        if (_native is not null) return _native.VerifyData(data, signature, context);
        var verifier = new MLDsaSigner(Parameters, false);
        verifier.Init(false, new ParametersWithContext(_public!, context));
        verifier.BlockUpdate(data);
        return verifier.VerifySignature(signature.ToArray());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_private is not null) CryptographicOperations.ZeroMemory(_private);
        _native?.Dispose();
    }
}

internal sealed class DesktopKemKey : IDisposable
{
    private static readonly MLKemParameters Parameters = MLKemParameters.ml_kem_768;
    private readonly MLKem? _native;
    private readonly byte[]? _private;
    private readonly MLKemPublicKeyParameters? _public;
    private bool _disposed;

    private DesktopKemKey(MLKem native) => _native = native;
    private DesktopKemKey(MLKemPublicKeyParameters key) => _public = key;
    private DesktopKemKey(MLKemPrivateKeyParameters key)
    {
        _public = key.GetPublicKey();
        _private = key.GetEncoded();
    }

    internal static DesktopKemKey Generate()
    {
        if (MLKem.IsSupported) return new(MLKem.GenerateKey(MLKemAlgorithm.MLKem768));
        byte[] seed = RandomNumberGenerator.GetBytes(64);
        try { return new(MLKemPrivateKeyParameters.FromSeed(Parameters, seed)); }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    internal static DesktopKemKey ImportPrivate(ReadOnlySpan<byte> bytes, bool portable = false)
    {
        if (bytes.Length != MLKemAlgorithm.MLKem768.DecapsulationKeySizeInBytes)
            throw new CryptographicException("Invalid ML-KEM-768 decapsulation key length.");
        if (!portable && MLKem.IsSupported) return new(MLKem.ImportDecapsulationKey(MLKemAlgorithm.MLKem768, bytes));
        var raw = bytes.ToArray();
        try { return new(MLKemPrivateKeyParameters.FromEncoding(Parameters, raw)); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    internal static DesktopKemKey ImportPublic(ReadOnlySpan<byte> bytes, bool portable = false)
    {
        if (bytes.Length != MLKemAlgorithm.MLKem768.EncapsulationKeySizeInBytes)
            throw new CryptographicException("Invalid ML-KEM-768 encapsulation key length.");
        return !portable && MLKem.IsSupported
            ? new(MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem768, bytes))
            : new(MLKemPublicKeyParameters.FromEncoding(Parameters, bytes.ToArray()));
    }

    internal byte[] ExportDecapsulationKey()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _native?.ExportDecapsulationKey() ?? _private?.ToArray() ?? throw new CryptographicException("A decapsulation key is required.");
    }

    internal byte[] ExportEncapsulationKey()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _native?.ExportEncapsulationKey() ?? _public!.GetEncoded();
    }

    internal void Encapsulate(out byte[] ciphertext, out byte[] secret)
    {
        ciphertext = new byte[MLKemAlgorithm.MLKem768.CiphertextSizeInBytes];
        secret = new byte[MLKemAlgorithm.MLKem768.SharedSecretSizeInBytes];
        Encapsulate(ciphertext, secret);
    }

    internal void Encapsulate(Span<byte> ciphertext, Span<byte> secret)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_native is not null) { _native.Encapsulate(ciphertext, secret); return; }
        var kem = new MLKemEncapsulator(Parameters);
        kem.Init(_public!);
        kem.Encapsulate(ciphertext, secret);
    }

    internal byte[] Decapsulate(ReadOnlySpan<byte> ciphertext)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_native is not null) return _native.Decapsulate(ciphertext.ToArray());
        if (_private is null) throw new CryptographicException("A decapsulation key is required.");
        if (ciphertext.Length != MLKemAlgorithm.MLKem768.CiphertextSizeInBytes)
            throw new CryptographicException("Invalid ML-KEM-768 ciphertext length.");
        var kem = new MLKemDecapsulator(Parameters);
        kem.Init(MLKemPrivateKeyParameters.FromEncoding(Parameters, _private));
        byte[] secret = new byte[kem.SecretLength];
        kem.Decapsulate(ciphertext, secret);
        return secret;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_private is not null) CryptographicOperations.ZeroMemory(_private);
        _native?.Dispose();
    }
}
