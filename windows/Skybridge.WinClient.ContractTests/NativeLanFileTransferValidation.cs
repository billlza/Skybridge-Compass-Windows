using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.FileTransfer;
using Skybridge.WinClient.Services.RemoteControl;

internal static class NativeLanFileTransferValidation
{
    [SupportedOSPlatform("windows10.0.19041")]
    internal static async Task RunAsync(string configurationPath)
    {
        var options = JsonSerializer.Deserialize<Options>(await File.ReadAllTextAsync(configurationPath))
            ?? throw new InvalidDataException("Missing native transfer validation configuration.");
        var peerMaterial = RemoteControlPairingMaterial.Parse(await File.ReadAllTextAsync(options.PairingPath));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var browser = new WindowsDiscoveryBrowserClient(new CoreDiscoveryClient(new CoreBridge()), new NativeWindowsDnsSdBrowseClient());
        var snapshot = await browser.BuildReadOnlySnapshotAsync(new(DiscoveryBrowserAction.Start,
            SkyBridgeProtocolConstants.TcpControlDnsSdService, "", "", false, 5));
        Console.WriteLine(JsonSerializer.Serialize(snapshot.Peers.Select(peer => new {
            peer.Peer.DeviceId, peer.Peer.DisplayName, peer.Peer.PublicKeyFingerprint, peer.Routes })));
        var files = snapshot.Peers.Where(peer => RemoteControlHandshakeBinding.CanonicalDeviceId(peer.Peer.DeviceId) == peerMaterial.DeviceId &&
            peer.Peer.PublicKeyFingerprint == peerMaterial.ProtocolPublicKeyFingerprint && peer.Routes.FileTransfer is not null).ToArray();
        if (files.Length != 1) throw new InvalidOperationException("Native discovery did not resolve exactly one selected file-transfer service.");
        var candidate = DiscoveryPeerRoutes.JoinFileTransferServices(files[0], snapshot.Peers);
        await using var workspace = new WindowsDeviceWorkspace();
        var stored = new SessionStore().Load();
        if (!stored.Succeeded || stored.Session?.DisplayName is not { } displayName || stored.Session.NebulaId is not { } nebulaId)
            throw new InvalidOperationException("Native validation requires the current signed-in account.");
        using var authority = await workspace.PrepareControlAuthenticationAsync(candidate,
            new RemoteControlViewerAccount(displayName, nebulaId), deadline.Token);
        await using var session = await LanProductControlSession.ConnectAsync(authority, null, deadline.Token);
        Console.WriteLine("Authenticated LAN admission completed.");
        session.RequireFileTransferRoute(candidate);
        var recipient = session.CurrentFileRecipient() ?? throw new IOException("The peer did not offer a file channel.");
        if (recipient.IsUsb || recipient.Port != candidate.Routes.FileTransfer!.Port)
            throw new InvalidDataException("The authenticated route differs from the selected LAN service.");
        var attempt = new ClassicSendAttempt();
        var result = await ClassicFileTransferSender.SendToRecipientAsync(session, recipient, attempt.Id, options.SourcePath, null,
            deadline.Token, continuation: recipient.SupportsResume ? attempt : null);
        await File.WriteAllTextAsync(options.ReceiptPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }), deadline.Token);
        Console.WriteLine("PASS native file sender received the peer's authenticated complete-file receipt.");
    }

    private sealed record Options(string PairingPath, string SourcePath, string ReceiptPath);
}
