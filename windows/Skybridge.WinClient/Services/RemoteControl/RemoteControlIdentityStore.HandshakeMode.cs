using System.Security.Cryptography;

namespace Skybridge.WinClient.Services.RemoteControl;

public sealed partial class RemoteControlIdentityStore
{
    private byte[]? _xWingSeed;
    private Func<string>? _readMode;
    private string _mode = DesktopPqcMode.Automatic;

    // The policy and advertised capabilities are frozen together for the
    // lifetime of this owner. An edit suspends new handshakes until restart.
    private void PrepareHandshakeMode(Func<string>? readMode, IdentityDocument document, bool created,
        byte[] protectedPreimage, CancellationToken token)
    {
        _readMode = readMode;
        _mode = readMode is null ? DesktopPqcMode.Automatic : readMode();
        if (!DesktopPqcMode.IsValid(_mode)) throw new InvalidDataException("Unknown PQC selection.");
        if (_mode == DesktopPqcMode.QPeriapt && !QPeriaptPeerPlatform.SupportsLocalQ)
            throw new PlatformNotSupportedException("The saved Q-Periapt policy requires Windows 11 22H2 or later.");
        PreparePolicyBoundIdentity(document, created, protectedPreimage, token);
        if (_mode is DesktopPqcMode.Automatic or DesktopPqcMode.XWing)
            _xWingSeed = ReadOrCreateXWingSeed(token);
        var publicKey = _xWingSeed is null ? [] : DesktopXWing.PublicKey(_xWingSeed);
        PublicMaterial = RemoteControlPairingMaterial.CreatePolicyBound(PublicMaterial.DeviceId,
            PublicMaterial.DeviceName, PublicMaterial.ProtocolPublicKey.Span,
            _mode is DesktopPqcMode.Automatic or DesktopPqcMode.MlKem ? PublicMaterial.MlKem768PublicKey.Span : [],
            PublicMaterial.QPeriaptPublicKey.Span, publicKey);
        RequireCurrentMode();
    }

    internal void RequireCurrentMode()
    {
        if (_readMode is not null && _readMode() != _mode)
            throw new InvalidOperationException("The handshake mode changed. Restart the app before making another connection.");
    }

    // Leave the existing schema 1/2 identity and its migration preimages
    // untouched. This independent random seed is protected by the same
    // platform owner, bound to the local signing identity and opened under
    // its exclusive directory lease. An unreadable file is never replaced.
    private byte[] ReadOrCreateXWingSeed(CancellationToken token)
    {
        var path = Path.Combine(_directory, "remote-control-xwing.bin");
        var fingerprint = Convert.FromHexString(PublicMaterial.ProtocolPublicKeyFingerprint);
        const int headerBytes = 1 + 32;
        const int recordBytes = headerBytes + DesktopXWing.SeedSize;
        RejectLinkIfPresent(path);
        token.ThrowIfCancellationRequested();
        byte[] record;
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 or > 16384) throw new InvalidDataException("Invalid protected X-Wing record length.");
            var ciphertext = new byte[input.Length];
            input.ReadExactly(ciphertext);
            if (input.ReadByte() != -1) throw new InvalidDataException("X-Wing record changed while reading.");
            record = _protector.Unprotect(ciphertext);
        }
        catch (FileNotFoundException) when (!File.Exists(path))
        {
            record = new byte[recordBytes];
            var staging = Path.Combine(_directory, $".xwing-{Guid.NewGuid():N}.tmp");
            var staged = false;
            try
            {
                record[0] = 1;
                fingerprint.CopyTo(record, 1);
                RandomNumberGenerator.Fill(record.AsSpan(headerBytes));
                var encrypted = _protector.Protect(record);
                if (encrypted.Length is <= 0 or > 16384) throw new InvalidDataException("Invalid protected X-Wing record length.");
                using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    staged = true;
                    output.Write(encrypted);
                    output.Flush(flushToDisk: true);
                }
                token.ThrowIfCancellationRequested();
                File.Move(staging, path);
                staged = false;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(record);
                throw;
            }
            finally
            {
                if (staged) File.Delete(staging);
            }
        }
        try
        {
            if (record.Length != recordBytes || record[0] != 1 || !record.AsSpan(1, 32).SequenceEqual(fingerprint))
                throw new InvalidDataException("The X-Wing record does not match the existing local identity.");
            return record.AsSpan(headerBytes).ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(record); }
    }
}
