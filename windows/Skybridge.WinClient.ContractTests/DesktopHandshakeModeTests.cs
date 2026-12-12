using System.Security.Cryptography;
using Skybridge.WinClient.ContractTests;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.RemoteControl;

internal static class DesktopHandshakeModeTests
{
    internal static readonly (string Name, Func<Task> Run)[] Cases =
    [
        ("X-Wing completes signed MAIN and WebRTC JOIN with a stable protected identity", Hybrid),
        ("strict desktop modes reject incompatible and stale offers before authentication", Strict),
        ("a saved Q requirement cannot turn into another mode after moving a profile", SavedMode)
    ];

    private static ISessionProtector Protection() => OperatingSystem.IsWindows()
        ? new DpapiSessionProtector() : new ClassicFileTransferOperationTests.IsolatedProtector();

    private static void Require(bool ok, string failure)
    {
        if (!ok) throw new InvalidOperationException(failure);
    }

    private static Task<RemoteControlIdentityStore> Open(string root, ISessionProtector protection, Func<string> read) =>
        RemoteControlIdentityStore.LoadOrCreateAsync(root, "Current device", protection,
            AtomicSessionFileCommitter.Instance, default, read);

    private static async Task Handshake(RemoteControlIdentityStore left, RemoteControlIdentityStore right, ushort wire)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var sender = left.PublicMaterial;
        var receiver = right.PublicMaterial;
        var joined = new WebRtcRoomIdentity(receiver.DeviceId, receiver.DeviceName, WindowsWebRtcPairing.JoinPayload(receiver));
        Require(joined.Material.HasSameAuthority(receiver), "A room lost the selected key.");
        using var initiator = left.CreateWebRtcInitiator(joined.Material, joined);
        using var responder = right.CreateCryptoProvider();
        var (a, b) = RemoteControlProtocolContractTests.TestTransport.Pair();
        var sending = new ProductHandshakeCore(initiator).StartInitiatorAsync(a,
            new(receiver.DeviceId, receiver.ProtocolPublicKeyFingerprint), token);
        var first = await b.ReadAsync(token);
        var candidate = RemoteControlHandshakeBinding.ValidateAndResolveMessageA(first, receiver.DeviceId,
            [new RemoteControlTrustedPeer(sender.DeviceId, sender.ProtocolPublicKeyFingerprint)]);
        var offer = WebRtcProductHandshakeCodec.DecodeMessageA(first.Span);
        Require(offer.SupportedSuiteWireIds.SequenceEqual(new ushort[] { wire }) &&
            offer.KeyShares.Single().SuiteWireId == wire && offer.InitiatorContribution.IsEmpty,
            "An incompatible wire offer was published.");
        var accepting = new ProductHandshakeCore(responder).AcceptResponderAsync(b, candidate.Peer,
            candidate.MessageAFrame, token);
        await Task.WhenAll(sending, accepting);
        using var origin = await sending;
        using var accepted = await accepting;
        Require(origin.SuiteWireId == wire && accepted.SuiteWireId == wire &&
            origin.Keys.SendKey.Span.SequenceEqual(accepted.Keys.ReceiveKey.Span) &&
            origin.Keys.ReceiveKey.Span.SequenceEqual(accepted.Keys.SendKey.Span) &&
            origin.Keys.SessionId == accepted.Keys.SessionId, "The signed handshake or Finished did not bind this suite.");
        var identity = LanProductControlMessages.LocalIdentity(
            new("Account", "account", receiver.DeviceId, receiver.DeviceName), receiver, 32123, DateTimeOffset.UtcNow);
        joined.RequireEcho(receiver, identity.KemPublicKeys);
        LanProductControlMessages.ValidateIdentity(identity, new(receiver.DeviceId, receiver.ProtocolPublicKeyFingerprint), wire);
    }

    private static async Task Hybrid()
    {
        var root = Directory.CreateTempSubdirectory("desktop-hybrid-");
        try
        {
            var protect = Protection();
            var path = Path.Combine(root.FullName, "first");
            using var remote = await Open(Path.Combine(root.FullName, "other"), Protection(), () => DesktopPqcMode.XWing);
            RemoteControlPairingMaterial original;
            using (var local = await Open(path, protect, () => DesktopPqcMode.Automatic))
            {
                original = local.PublicMaterial;
                Require(original.HasXWingKey && original.MlKem768PublicKey.Length == 1184 &&
                    remote.PublicMaterial.ExportKemKeys() is [{ Suite: 1, PublicKey.Length: 1216 }],
                    "Unexpected advertised inventory for automatic or strict X-Wing mode.");
                Require(RemoteControlPairingMaterial.Parse(original.ToJson()).HasSameAuthority(original), "X-Wing disappeared on export.");
                Require(await local.ImportTrustedPeerAsync(remote.PublicMaterial), "The X-Wing authority was not committed.");
                await Handshake(local, remote, 1);
                await Handshake(remote, local, 1);
            }

            using (var reopened = await Open(path, protect, () => DesktopPqcMode.XWing))
            {
                Require(reopened.PublicMaterial.HasSameProtocolIdentity(original) &&
                    reopened.PublicMaterial.XWingPublicKey.Span.SequenceEqual(original.XWingPublicKey.Span)
                    && reopened.TrustedMaterials.Single().HasSameAuthority(remote.PublicMaterial),
                    "Changing suites or reopening the protected store lost identity continuity.");
                await Handshake(reopened, remote, 1);
            }

            var record = Path.Combine(path, "remote-control-xwing.bin");
            var corrupt = await File.ReadAllBytesAsync(record);
            corrupt[^1] ^= 1;
            await File.WriteAllBytesAsync(record, corrupt);
            bool rejected = false;
            try { using var unexpected = await Open(path, protect, () => DesktopPqcMode.Automatic); }
            catch (Exception e) when (e is CryptographicException or InvalidDataException) { rejected = true; }
            Require(rejected && (await File.ReadAllBytesAsync(record)).SequenceEqual(corrupt),
                "The application regenerated or ignored an unreadable X-Wing seed.");
        }
        finally { root.Delete(true); }
    }

    private static async Task Strict()
    {
        var root = Directory.CreateTempSubdirectory("desktop-strict-");
        try
        {
            var mode = DesktopPqcMode.MlKem;
            using var left = await Open(Path.Combine(root.FullName, "one"), Protection(), () => mode);
            using var right = await Open(Path.Combine(root.FullName, "two"), Protection(), () => DesktopPqcMode.Automatic);
            using var incompatible = await Open(Path.Combine(root.FullName, "three"), Protection(), () => DesktopPqcMode.XWing);
            Require(left.PublicMaterial.ExportKemKeys() is [{ Suite: 257, PublicKey.Length: 1184 }], "Strict ML-KEM was expanded.");
            await Handshake(left, right, 257);
            await Handshake(right, left, 257);
            bool rejected = false;
            try { using var other = left.CreateWebRtcInitiator(incompatible.PublicMaterial); }
            catch (PlatformNotSupportedException) { rejected = true; }
            Require(rejected, "The incompatible peer established an initiator.");
            using var before = left.CreateWebRtcInitiator(right.PublicMaterial);
            mode = DesktopPqcMode.XWing;
            rejected = false;
            try
            {
                await before.CreateInitiatorMessageAAsync(new(right.PublicMaterial.DeviceId, right.PublicMaterial.ProtocolPublicKeyFingerprint));
            }
            catch (InvalidOperationException e) when (e.Message.Contains("mode changed", StringComparison.Ordinal)) { rejected = true; }
            Require(rejected, "An old initiator survived a policy change.");
        }
        finally { root.Delete(true); }
    }

    private static async Task SavedMode()
    {
        var root = Directory.CreateTempSubdirectory("desktop-pqc-settings-");
        try
        {
            var store = new SettingsStore(root.FullName);
            using (var settings = new SettingsService(store))
            {
                settings.PqcMode = DesktopPqcMode.QPeriapt;
                Require(store.Load().Settings.PqcMode == DesktopPqcMode.QPeriapt,
                    "The strict selection was published before storage.");
            }
            using var after = new SettingsService(store);
            var path = Path.Combine(root.FullName, "owner");
            var protect = Protection();
            if (QPeriaptPeerPlatform.SupportsLocalQ)
            {
                using var owner = await Open(path, protect, after.RequirePqcMode);
                Require(owner.PublicMaterial.ExportKemKeys() is [{ Suite: 18, PublicKey.Length: 1216 }],
                    "An admitted Q requirement offered another suite.");
            }
            else
            {
                bool stopped = false;
                try { using var unexpected = await Open(path, protect, after.RequirePqcMode); }
                catch (PlatformNotSupportedException) { stopped = true; }
                Require(stopped && after.RequirePqcMode() == DesktopPqcMode.QPeriapt &&
                    !File.Exists(Path.Combine(path, "remote-control-identity.bin")), "An unavailable Q requirement changed identity or policy.");
            }
            after.PqcMode = DesktopPqcMode.MlKem;
            using var manual = await Open(path, protect, after.RequirePqcMode);
            Require(manual.PublicMaterial.ExportKemKeys() is [{ Suite: 257 }], "Explicit ML-KEM mode failed.");
            File.WriteAllText(store.FilePath, "{\"PqcMode\":\"unsupported\"}");
            using var unknown = new SettingsService(store);
            Require(!unknown.RuntimeTruth.Trusted, "An unknown policy was treated as automatic.");
        }
        finally { root.Delete(true); }
    }
}
