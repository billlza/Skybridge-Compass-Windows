using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Skybridge.WinClient.Services;

/// <summary>Local platform boundaries for manual targets. Only the SSH public
/// host pin is retained, DPAPI-bound to this account and the exact endpoint.</summary>
internal static class AdvancedRemotePlatform
{
    private static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SkyBridgeCompass", "Remote");

    private static string PathFor(string host, ushort port) =>
        Path.Combine(Root, "Hosts", AdvancedTarget.HostKeyId(host, port) + ".pin");

    internal static string? ReadHost(string host, ushort port)
    {
        var path = PathFor(host, port);
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is <= 0 or > 2048) throw new InvalidDataException("Invalid SSH host record.");
            byte[] protectedBytes = new byte[checked((int)file.Length)];
            file.ReadExactly(protectedBytes);
            var record = Encoding.ASCII.GetString(new DpapiSessionProtector().Unprotect(protectedBytes));
            var prefix = AdvancedTarget.HostKeyId(host, port) + "\n";
            if (!record.StartsWith(prefix, StringComparison.Ordinal) ||
                !record.AsSpan(prefix.Length).StartsWith("SHA256:", StringComparison.Ordinal) || record.Length != prefix.Length + 50)
                throw new InvalidDataException("SSH host identity does not match the selected address.");
            return record[prefix.Length..];
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static void RememberHost(string host, ushort port, string fingerprint)
    {
        var path = PathFor(host, port);
        var record = Encoding.ASCII.GetBytes(AdvancedTarget.HostKeyId(host, port) + "\n" + fingerprint);
        var bytes = new DpapiSessionProtector().Protect(record);
        Directory.CreateDirectory(Path.Combine(Root, "Hosts"));
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: false);
            if (!string.Equals(ReadHost(host, port), fingerprint, StringComparison.Ordinal))
                throw new CryptographicException("SSH host pin could not be verified after saving.");
        }
        finally { File.Delete(temporary); }
    }

    internal static async Task RunRdpAsync(string host, ushort port, string user, Action opened, CancellationToken token)
    {
        string settings = AdvancedTarget.RdpSettings(host, port, user);
        string executable = Path.Combine(Environment.SystemDirectory, "mstsc.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("Install Microsoft Remote Desktop Connection to use RDP.");
        var root = Directory.CreateDirectory(Path.Combine(Root, "Rdp"));
        var file = Path.Combine(root.FullName, $"{Guid.NewGuid():N}.rdp");
        try
        {
            await File.WriteAllTextAsync(file, settings, Encoding.Unicode, token);
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory,
                ArgumentList = { file, "/prompt", "/public" }
            };
            token.ThrowIfCancellationRequested();
            using var desktop = Process.Start(start) ?? throw new IOException("Could not start Remote Desktop Connection.");
            try
            {
                opened();
                await desktop.WaitForExitAsync(token);
                if (desktop.ExitCode != 0) throw new IOException($"Remote Desktop Connection exited with status {desktop.ExitCode}.");
            }
            finally
            {
                if (!desktop.HasExited)
                {
                    desktop.CloseMainWindow();
                    try { await desktop.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4)); }
                    catch (TimeoutException)
                    {
                        if (!desktop.HasExited) desktop.Kill(entireProcessTree: false);
                        await desktop.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                    }
                }
            }
        }
        finally { File.Delete(file); }
    }
}
