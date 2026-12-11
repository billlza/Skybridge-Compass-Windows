using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Skybridge.WinClient.Services.FileTransfer;

[SupportedOSPlatform("windows")]
internal static class WindowsReceivedFileScan
{
    private const long MaximumScannedBytes = 256L * 1024 * 1024;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(22);

    internal static async Task<string> PublishAsync(string partial, string root, string name, string sha256, string level,
        Action<Action> authorize, CancellationToken token)
    {
        if (level is not ("quick" or "standard" or "deep")) throw new InvalidDataException("Unknown file scan level.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(Deadline);
        try
        {
            return await InspectAndPublishAsync(partial, root, name, sha256, level, authorize, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new TimeoutException("File scanning timed out before the file could be saved.", e); }
    }

    private static async Task<string> InspectAndPublishAsync(string partial, string root, string name, string sha256,
        string level, Action<Action> authorize, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Deny other writers and renames. DELETE access lets the final rename operate on this same handle.
        using var handle = CreateFileW(partial, GenericRead | DeleteAccess, FileShare.Read, 0, FileMode.Open,
            OpenReparsePoint, 0);
        if (handle.IsInvalid) throw NativeFailure("Could not lock the file for scanning.");
        if ((File.GetAttributes(handle) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new InvalidDataException("File scanning requires a regular staging file.");
        using var source = new FileStream(handle, FileAccess.Read);
        if (source.Length > MaximumScannedBytes) throw new InvalidDataException("The file exceeds the 256 MiB local scan limit.");
        var digest = await SHA256.HashDataAsync(source, token).ConfigureAwait(false);
        if (!string.Equals(Convert.ToHexStringLower(digest), sha256, StringComparison.Ordinal))
            throw new InvalidDataException("The staged file differs from the authenticated digest.");
        await RunDefenderAsync(partial, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (level != "quick")
        {
            source.Position = 0;
            bool portableExecutable = source.ReadByte() == 'M' && source.ReadByte() == 'Z';
            if (portableExecutable || Path.GetExtension(name).ToLowerInvariant() is ".exe" or ".dll" or ".sys" or ".scr" or ".ocx" or ".cpl" or ".msi" or ".msp")
                VerifySignature(partial, handle, level == "deep");
        }
        string? saved = null;
        authorize(() =>
        {
            token.ThrowIfCancellationRequested();
            saved = ClassicFileTransferReceiver.CommitWithoutOverwrite(partial, root, name, path => RenameHeld(handle, path));
        });
        return saved ?? throw new InvalidOperationException("The scanned file commit was not authorized.");
    }

    private static async Task RunDefenderAsync(string path, CancellationToken token)
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!Path.IsPathFullyQualified(programFiles)) throw new IOException("Windows Defender could not be located.");
        var executable = Path.Combine(programFiles, "Windows Defender", "MpCmdRun.exe");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        // Custom, file-only, no remediation. Defender scans archives, ignores file exclusions and
        // cannot turn a detection into a successful exit by repairing the file.
        foreach (var arg in new[] { "-Scan", "-ScanType", "3", "-File", path, "-DisableRemediation" })
            start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        token.ThrowIfCancellationRequested();
        try { if (!process.Start()) throw new IOException("Windows Defender could not start."); }
        catch (Win32Exception e) { throw new IOException("Windows Defender is unavailable for local file scanning.", e); }
        var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
        var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        finally { await Task.WhenAll(output, error).ConfigureAwait(false); }
        if (process.ExitCode != 0)
            throw new IOException($"Windows Defender blocked the file or could not complete the scan (exit {process.ExitCode}).");
    }

    private static void VerifySignature(string path, SafeFileHandle handle, bool requireRevocation)
    {
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Handle = handle.DangerousGetHandle() };
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        try
        {
            file.Path = Marshal.StringToHGlobalUni(path);
            Marshal.StructureToPtr(file, pointer, false);
            var policy = new TrustData
            {
                Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = WtdUiNone, UnionChoice = WtdChoiceFile, File = pointer,
                RevocationChecks = requireRevocation ? 1u : 0u,
                ProviderFlags = CacheOnlyUrlRetrieval | (requireRevocation ? CheckRevocationChainExceptRoot : NoRevocationCheck)
            };
            var genericVerify = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
            int status = WinVerifyTrust(-1, ref genericVerify, ref policy);
            if (status != 0) throw new InvalidDataException($"Windows could not verify the file's Authenticode trust (0x{status:X8}).");
        }
        finally { Marshal.FreeHGlobal(file.Path); Marshal.FreeHGlobal(pointer); }
    }

    private static void RenameHeld(SafeFileHandle handle, string destination)
    {
        var name = Encoding.Unicode.GetBytes(destination);
        int nameOffset = Marshal.OffsetOf<RenameInfo>(nameof(RenameInfo.Name)).ToInt32();
        var buffer = new byte[Math.Max(Marshal.SizeOf<RenameInfo>(), nameOffset + name.Length + sizeof(char))];
        BitConverter.TryWriteBytes(buffer.AsSpan(Marshal.OffsetOf<RenameInfo>(nameof(RenameInfo.NameLength)).ToInt32()), name.Length);
        name.CopyTo(buffer, nameOffset);
        if (!SetFileInformationByHandle(handle, FileRenameInfoClass, buffer, (uint)buffer.Length))
            throw NativeFailure("Could not publish the scanned file.");
    }

    private static IOException NativeFailure(string message) => new(message, new Win32Exception(Marshal.GetLastPInvokeError()));
    private const uint GenericRead = 0x80000000, DeleteAccess = 0x10000, OpenReparsePoint = 0x00200000;
    private const uint WtdUiNone = 2, WtdChoiceFile = 1, CacheOnlyUrlRetrieval = 0x1000,
        NoRevocationCheck = 0x10, CheckRevocationChainExceptRoot = 0x80;
    private const int FileRenameInfoClass = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct RenameInfo { public uint Flags; public nint Root; public uint NameLength; public ushort Name; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustFile { public uint Size; public nint Path, Handle, Subject; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public nint PolicyData, SipData;
        public uint UiChoice, RevocationChecks, UnionChoice;
        public nint File;
        public uint StateAction;
        public nint StateData, Url;
        public uint ProviderFlags, UiContext;
        public nint SignatureSettings;
    }
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security, FileMode mode, uint flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int type, byte[] info, uint size);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WinVerifyTrust(nint owner, ref Guid action, ref TrustData data);
}
