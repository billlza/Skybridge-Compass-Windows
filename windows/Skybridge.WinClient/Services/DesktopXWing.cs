using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Skybridge.WinClient.Services;

/// <summary>Fixed-size bindings to the product Core's X-Wing KEM.</summary>
internal static class DesktopXWing
{
    internal const int SeedSize = 32;
    internal const int PublicSize = 1216;
    internal const int CiphertextSize = 1120;
    private const int SecretSize = 32;

    internal static byte[] PublicKey(byte[] seed)
    {
        if (seed.Length != SeedSize) throw new CryptographicException("Invalid X-Wing seed size.");
        SkybridgeNativeLibraryResolver.Register();
        var key = new byte[PublicSize];
        if (ExportPublic(seed, SeedSize, key, PublicSize) != 0)
            throw new CryptographicException("Could not derive the X-Wing public key.");
        return key;
    }

    internal static void Encapsulate(byte[] peer, byte[] message, byte[] secret)
    {
        if (peer.Length != PublicSize || message.Length != CiphertextSize || secret.Length != SecretSize)
            throw new CryptographicException("Invalid X-Wing encapsulation buffers.");
        SkybridgeNativeLibraryResolver.Register();
        if (EncapsulateNative(peer, PublicSize, message, CiphertextSize, secret, SecretSize) != 0)
            throw new CryptographicException("X-Wing encapsulation failed.");
    }

    internal static byte[] Decapsulate(byte[] seed, byte[] message)
    {
        if (seed.Length != SeedSize || message.Length != CiphertextSize)
            throw new CryptographicException("Invalid X-Wing decapsulation buffers.");
        SkybridgeNativeLibraryResolver.Register();
        var secret = new byte[SecretSize];
        try
        {
            if (DecapsulateNative(seed, SeedSize, message, CiphertextSize, secret, SecretSize) != 0)
                throw new CryptographicException("X-Wing decapsulation failed.");
            return secret;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(secret);
            throw;
        }
    }

    [DllImport("skybridge_core", EntryPoint = "skybridge_xwing_public_key", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ExportPublic([In] byte[] seed, nuint seedSize, [Out] byte[] key, nuint keySize);

    [DllImport("skybridge_core", EntryPoint = "skybridge_xwing_encapsulate", CallingConvention = CallingConvention.Cdecl)]
    private static extern int EncapsulateNative([In] byte[] key, nuint keySize, [Out] byte[] ciphertext,
        nuint ciphertextSize, [Out] byte[] secret, nuint secretSize);

    [DllImport("skybridge_core", EntryPoint = "skybridge_xwing_decapsulate", CallingConvention = CallingConvention.Cdecl)]
    private static extern int DecapsulateNative([In] byte[] seed, nuint seedSize, [In] byte[] ciphertext,
        nuint ciphertextSize, [Out] byte[] secret, nuint secretSize);
}
