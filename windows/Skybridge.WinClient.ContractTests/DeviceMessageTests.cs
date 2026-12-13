using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.Messaging;
using Skybridge.WinClient.Services.Audio;
using Skybridge.WinClient.Services.RemoteControl;

internal static class DeviceMessageTests
{
    internal static readonly (string Name, Func<Task> Run)[] Cases =
    [
        ("device text uses Swift dates, grapheme and byte limits and exact ID fields", Wire),
        ("device text decodes exact Swift legacy boxes and rejects mixed or repeated keys", Legacy),
        ("device text survives restart and binds receipts to the signer and current claim", Retry),
        ("device text acknowledges durable duplicate deliveries and rejects conflicting IDs", Incoming),
        ("device text refuses a failed first request without damaging concurrent initialization", FirstOpen),
        ("device text rechecks permission and account at writer admission", WriterAdmission),
        ("device text expiry, revocation, queue bounds and storage failure stay visible", Expiry),
        ("device follow requires an explicit protected grant per account and signer", FollowPermissions),
        ("device follow starts manual after replacing a pairing with the same signer", Reenrollment),
        ("device trust repair retains the signer and forget retires only its sessions and permissions", Maintenance),
        ("device trust migrates approved legacy scopes and rejects malformed enrollment records", LegacyPairing),
        ("device follow skips stale or ambiguous routes, bounds retry and retires old authorities", FollowSelection),
        ("direct clipboard accepts canonical inline bytes and rejects files, malformed and oversized payloads", ClipboardWire),
        ("device text simultaneous writers claim once and keep live intents during history compaction", Concurrent)
    ];

    private static readonly MessagePeer Peer = new("desk-a", new string('a', 64));
    private static readonly MessagePeer Other = new("desk-a", new string('b', 64));

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(1750000000);
        public override DateTimeOffset GetUtcNow() => Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.UtcTicks;
        public void Advance(int seconds) => Now = Now.AddSeconds(seconds);
    }

    private sealed class Folder : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("paired-message-");
        private readonly ISessionProtector _protector = OperatingSystem.IsWindows()
            ? new DpapiSessionProtector() : new ClassicFileTransferOperationTests.IsolatedProtector();
        internal readonly Clock Clock = new();
        private string IdentityPath(string name) => Path.Combine(_dir.FullName, name, "remote-control-identity.bin");
        internal byte[] ProtectedIdentity(string name) => File.ReadAllBytes(IdentityPath(name));
        internal void EditEnrollment(string name, Action<System.Text.Json.Nodes.JsonObject> change)
        {
            var before = _protector.Unprotect(ProtectedIdentity(name));
            try
            {
                var document = System.Text.Json.Nodes.JsonNode.Parse(before)!.AsObject();
                change(document);
                var after = JsonSerializer.SerializeToUtf8Bytes(document);
                try { File.WriteAllBytes(IdentityPath(name), _protector.Protect(after)); }
                finally { CryptographicOperations.ZeroMemory(after); }
            }
            finally { CryptographicOperations.ZeroMemory(before); }
        }
        internal Task<RemoteControlIdentityStore> Identity(string name, ISessionFileCommitter? committer = null) =>
            RemoteControlIdentityStore.LoadOrCreateAsync(Path.Combine(_dir.FullName, name), name,
                _protector, committer ?? AtomicSessionFileCommitter.Instance, readMode: () => DesktopPqcMode.MlKem);
        internal DeviceMessageStore Open(string account = "sample-user", Action? check = null) =>
            new(_dir.FullName, account, _protector, check ?? (() => { }), Clock);
        internal DeviceMailbox Mailbox(AccountAudioAuthorization owner, MessagePeer peer, MessagePermission gate) =>
            new(_dir.FullName, owner, peer, false, owner.RequireCurrent, _protector, gate);
        internal string Database => _dir.EnumerateFiles("*.sqlite3", SearchOption.AllDirectories).Single().FullName;
        public void Dispose() => _dir.Delete(true);
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Device message invariant failed.");
    }

    private static void Throws<T>(Action run) where T : Exception
    {
        try { run(); }
        catch (T) { return; }
        throw new InvalidOperationException("Unexpected successful message operation.");
    }

    private static Task Wire()
    {
        Check(DeviceText.Normalize(" \t多端 \r\n") == "多端");
        Check(DeviceText.Normalize(string.Concat(Enumerable.Repeat("e\u0301", 8000))).Length == 16000);
        Throws<InvalidDataException>(() => DeviceText.Normalize(" \r\n"));
        Throws<InvalidDataException>(() => DeviceText.Normalize(new string('x', 8001)));
        Throws<InvalidDataException>(() => DeviceText.Normalize("a" + new string('\u0301', 32768)));
        Throws<InvalidDataException>(() => new MessagePeer("name\nhere", Peer.Fingerprint));
        Throws<InvalidDataException>(() => new MessagePeer("device", new string('q', 64)));
        var id = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        var message = new DeviceText(id, "hello", 0.5, attempt);
        var bytes = LanProductControlMessages.Encode(LanControlMessageKind.DeviceText, message);
        using var parsed = JsonDocument.Parse(bytes);
        Check(parsed.RootElement.GetProperty("textMessage").GetProperty("deliveryAttemptID").GetGuid() == attempt);
        Check(LanProductControlMessages.Payload<DeviceText>(LanProductControlMessages.Decode(bytes)) == message);
        var accepted = new DeviceTextReceipt(id, attempt, 10);
        var ack = LanProductControlMessages.Encode(LanControlMessageKind.TextReceipt, accepted);
        using var receipts = JsonDocument.Parse(ack);
        Check(receipts.RootElement.GetProperty("textMessageReceipt").GetProperty("messageID").GetGuid() == id);
        Check(LanProductControlMessages.Payload<DeviceTextReceipt>(LanProductControlMessages.Decode(ack)) == accepted);
        Check(LanProductControlMessages.Timestamp(DateTimeOffset.FromUnixTimeSeconds(978307200)) == 0);
        return Task.CompletedTask;
    }

    private static Task Legacy()
    {
        var id = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        var text = new DeviceText(id, "legacy", 1.5);
        var receipt = new DeviceTextReceipt(id, attempt, 2);
        string Wrap(string name, string body) => "{\"" + name + "\":{\"_0\":" + body + "}}";
        string body = $$"""{"id":"{{id}}","text":"legacy","sentAt":1.5}""";
        static T Parse<T>(string source) => LanProductControlMessages.Payload<T>(
            LanProductControlMessages.Decode(Encoding.UTF8.GetBytes(source)));
        Check(Parse<DeviceText>(Wrap("textMessage", body)) == text);
        string ack = $$"""{"messageID":"{{id}}","deliveryAttemptID":"{{attempt}}","receivedAt":2}""";
        Check(Parse<DeviceTextReceipt>(Wrap("textMessageReceipt", ack)) == receipt);
        Throws<InvalidDataException>(() => Parse<DeviceText>("{\"textMessage\":{\"other\":true,\"_0\":" + body + "}}"));
        Throws<JsonException>(() => Parse<DeviceText>(Wrap("textMessage", body.Replace("\"text\"", "\"text\":\"mixed\",\"text\""))));
        Throws<JsonException>(() => Parse<DeviceText>(Wrap("textMessage", body.Replace("\"text\"", "\"unknown\":1,\"text\""))));
        Throws<InvalidDataException>(() => (text with { SentAt = double.MaxValue }).Checked());
        Check(text.Timestamp() == new DateTimeOffset(2001, 1, 1, 0, 0, 1, 500, TimeSpan.Zero));
        return Task.CompletedTask;
    }

    private static Task Retry()
    {
        using var folder = new Folder();
        var db = folder.Open();
        var id = db.Enqueue(Peer, "private fixture: 未发送", true);
        var first = folder.Open().Claim(Peer, true)!;
        Check(first.Id == id && first.Attempt.HasValue);
        Check(folder.Open("second-owner").Claim(Peer, true) is null);
        Check(folder.Open().Claim(Other, true) is null);
        var oldReceipt = new DeviceTextReceipt(id, first.Attempt!.Value, 0);
        Throws<InvalidDataException>(() => db.Confirm(Other, oldReceipt, true));
        folder.Clock.Advance(59);
        Check(db.Claim(Peer, true) is null && db.Read(Peer, true)!.Items.Single().State == DeviceTextState.AwaitingReceipt);
        folder.Clock.Advance(1);
        Check(db.Read(Peer, true)!.Items.Single().State == DeviceTextState.Queued);
        folder.Clock.Advance(29);
        Check(db.Claim(Peer, true) is null);
        folder.Clock.Advance(1);
        var retry = folder.Open().Claim(Peer, true)!;
        Check(retry.Id == id && retry.Attempt != first.Attempt && retry.Text == first.Text && retry.SentAt == first.SentAt);
        Throws<InvalidDataException>(() => db.Confirm(Peer, oldReceipt, true));
        var receipt = oldReceipt with { Attempt = retry.Attempt!.Value };
        db.Confirm(Peer, receipt, true);
        db.Confirm(Peer, receipt, true);
        Throws<InvalidDataException>(() => db.Confirm(Peer, oldReceipt, true));
        Check(db.Read(Peer, true)!.Items.Single().State == DeviceTextState.Delivered);
        return Task.CompletedTask;
    }

    private static Task Incoming()
    {
        using var folder = new Folder();
        var db = folder.Open();
        var letter = new DeviceText(Guid.NewGuid(), "private-synthetic-text", 13.5, Guid.NewGuid());
        var first = db.Accept(Peer, letter, true)!;
        var duplicate = letter with { Attempt = Guid.NewGuid() };
        Check(folder.Open().Accept(Peer, duplicate, true)!.Attempt == duplicate.Attempt);
        Check(first.Message == letter.Id && first.Attempt == letter.Attempt);
        Throws<InvalidDataException>(() => db.Accept(Other, letter, true));
        Throws<InvalidDataException>(() => db.Accept(Peer, letter with { Text = "changed" }, true));
        Throws<InvalidDataException>(() => db.Accept(Peer, letter with { SentAt = 14 }, true));
        Check(folder.Open().Read(Peer, true)!.Items.Count == 1);
        Check(db.Accept(Peer, letter with { Id = Guid.NewGuid(), Attempt = null }, true) is null);
        Check(folder.Open().Read(Peer, true)!.Items.Count == 2);
        Check(File.ReadAllBytes(folder.Database).AsSpan().IndexOf(Encoding.UTF8.GetBytes(letter.Text)) < 0);
        return Task.CompletedTask;
    }

    private static Task WriterAdmission()
    {
        Throws<InvalidDataException>(() => DeviceText.Normalize("broken\uD800"));
        var dir = Directory.CreateTempSubdirectory("admission-text-");
        try
        {
            var permission = new MessagePermission();
            var owner = new AccountAudioAuthorization(new AudioAccountScope(
                SessionAuthority.ForSupabaseProject("https://test.invalid"), "owner", "tenant"));
            ISessionProtector protector = OperatingSystem.IsWindows()
                ? new DpapiSessionProtector() : new ClassicFileTransferOperationTests.IsolatedProtector();
            DeviceMailbox Open() => new(dir.FullName, owner, Peer, false, owner.RequireCurrent, protector, permission);
            var view = Open();
            var sender = Open();
            view.SetPermission(true);
            var version = sender.PermissionVersion();
            var id = view.Enqueue("bound to this grant");
            Check(sender.Claim()?.Id == id);
            sender.RequireSubmission(version);
            view.SetPermission(false);
            Throws<UnauthorizedAccessException>(() => sender.RequireSubmission(version));
            view.SetPermission(true);
            Throws<UnauthorizedAccessException>(() => sender.RequireSubmission(version));
            var next = sender.PermissionVersion();
            sender.RequireSubmission(next);
            Check(sender.Claim() is null);
            owner.Revoke();
            Throws<AudioAccountRevokedException>(() => sender.RequireSubmission(next));
        }
        finally { dir.Delete(true); }
        return Task.CompletedTask;
    }

    private static async Task FirstOpen()
    {
        using var folder = new Folder();
        var requests = Enumerable.Range(0, 6).Select(i => Task.Run(() =>
        {
            var db = folder.Open();
            if (i % 2 == 0)
                Throws<UnauthorizedAccessException>(() => db.Accept(Peer, new(Guid.NewGuid(), "declined", i), false));
            else db.Enqueue(Other, "current " + i, true);
        }));
        try { await Task.WhenAll(requests); }
        catch (SqliteException error)
        {
            throw new InvalidOperationException($"Concurrent first use failed, SQLite extended status {error.SqliteExtendedErrorCode}.", error);
        }
        Check(folder.Open().Read(Other, true) is { Items.Count: 3 });
        Check(folder.Open().Read(Peer, false) is { Allowed: false, Items.Count: 0 });
        var path = folder.Database;
        Check(!Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.new").Any());
        File.WriteAllBytes(path, []);
        Throws<InvalidDataException>(() => folder.Open().Read(Peer, true));
        Check(new FileInfo(path).Length == 0);
    }

    private static Task Expiry()
    {
        using var folder = new Folder();
        var db = folder.Open();
        Throws<UnauthorizedAccessException>(() => db.Enqueue(Peer, "draft", false));
        Throws<UnauthorizedAccessException>(() => db.Accept(Peer, new(Guid.NewGuid(), "declined", 0), false));
        db.SetPermission(Peer, true);
        db.Enqueue(Peer, "draft", false);
        db.SetPermission(Peer, false);
        Check(db.Claim(Peer, false) is null);
        db.SetPermission(Peer, true);
        Check(db.Read(Peer, false)!.Items.Single().State == DeviceTextState.Expired);
        for (int i = 0; i < 100; i++) db.Enqueue(Peer, "stored " + i, false);
        Throws<SqliteException>(() => db.Enqueue(Peer, "one more", false));
        folder.Clock.Advance(86400);
        Check(db.Claim(Peer, false) is null && db.Read(Peer, true)!.Items.All(m => m.State == DeviceTextState.Expired));
        db.Enqueue(Peer, "timeout", true);
        for (int i = 0; i < 5; i++)
        {
            Check(db.Claim(Peer, true) is not null);
            folder.Clock.Advance(60 + (30 << i));
        }
        Check(db.Claim(Peer, true) is null && db.Read(Peer, true)!.Items.Last().State == DeviceTextState.Failed);
        int checks = 0;
        var stale = folder.Open(check: () => { if (++checks == 2) throw new UnauthorizedAccessException(); });
        Throws<UnauthorizedAccessException>(() => stale.Enqueue(Peer, "revoked", true));
        Check(db.Read(Peer, true)!.Items.Last().State == DeviceTextState.Failed);
        File.WriteAllText(folder.Database, "damaged");
        Throws<SqliteException>(() => db.Read(Peer, true));
        Check(File.ReadAllText(folder.Database) == "damaged");
        return Task.CompletedTask;
    }

    private static AccountAudioAuthorization Owner(string tenant) =>
        new(new AudioAccountScope(SessionAuthority.ForSupabaseProject("https://fixture.invalid"), "user", tenant));

    private static Task FollowPermissions()
    {
        using var folder = new Folder();
        var owner = Owner("first");
        var gate = new MessagePermission();
        var box = folder.Mailbox(owner, Peer, gate);
        Check(box.ReadFollow() is null);
        Throws<UnauthorizedAccessException>(() => box.SetFollow(FollowMode.Connect));
        box.SetPermission(true);
        Check(box.Read()!.Follow == FollowMode.Manual);
        box.SetFollow(FollowMode.Connect);
        var enrolled = folder.Mailbox(owner, Peer, gate).ReadFollow()!;
        Check(enrolled is { Mode: FollowMode.Connect, Current: true });
        Check(folder.Mailbox(owner, Other, new()).ReadFollow() is null);
        Check(folder.Mailbox(Owner("different"), Peer, new()).ReadFollow() is null);
        box.SetFollow(FollowMode.ConnectWithClipboard);
        Check(!enrolled.Current);
        var clip = box.ReadFollow()!;
        Check(clip is { Mode: FollowMode.ConnectWithClipboard, Current: true });
        box.SetPermission(false);
        Check(!clip.Current && box.ReadFollow() is null);
        box.SetPermission(true);
        Check(box.ReadFollow() is null);
        box.SetFollow(FollowMode.Connect);
        var committed = box.ReadFollow()!;
        Throws<IOException>(() => gate.Change(() => throw new IOException("permission write interrupted")));
        Check(box.Suspended && !committed.Current && box.ReadFollow() is null);
        Throws<UnauthorizedAccessException>(() => box.Enqueue("not committed"));
        box.SetFollow(FollowMode.Manual);
        Check(!box.Suspended);
        Check(box.Read() is { Allowed: true, Follow: FollowMode.Manual });
        return Task.CompletedTask;
    }

    private static async Task Reenrollment()
    {
        using var folder = new Folder();
        var owner = Owner("reenrollment");
        using var remote = await folder.Identity("remote");
        using var first = await folder.Identity("original");
        using var next = await folder.Identity("replacement");
        Check(await first.ImportTrustedPeerAsync(remote.PublicMaterial));
        Check(await next.ImportTrustedPeerAsync(remote.PublicMaterial));
        var prior = folder.Mailbox(owner, new MessagePeer(first.RememberedPeers().Single()), new());
        prior.SetPermission(true);
        prior.SetFollow(FollowMode.ConnectWithClipboard);
        prior.Enqueue("offline before reset");
        var replacement = folder.Mailbox(owner, new MessagePeer(next.RememberedPeers().Single()), new());
        if (replacement.ReadFollow() is not null)
            throw new InvalidOperationException("A replacement pairing inherited clipboard permission.");
        replacement.SetPermission(true);
        Check(replacement.Read() is { Follow: FollowMode.Manual, Items.Count: 0 });
    }

    private sealed class InterruptedSave : ISessionFileCommitter
    {
        internal bool Block;
        public void Commit(string temporary, string destination)
        {
            if (Block) throw new IOException("Cannot replace pairing document.");
            AtomicSessionFileCommitter.Instance.Commit(temporary, destination);
        }
    }

    private static async Task Maintenance()
    {
        using var folder = new Folder();
        var owner = Owner("paired");
        using var remote = await folder.Identity("remote");
        using var other = await folder.Identity("other");
        var writer = new InterruptedSave();
        RemoteControlIdentityStore.RememberedPeer selected;
        using (var identity = await folder.Identity("control", writer))
        {
            Check(await identity.ImportTrustedPeerAsync(remote.PublicMaterial));
            Check(await identity.ImportTrustedPeerAsync(other.PublicMaterial));
            var before = identity.RequireEnrollment(remote.PublicMaterial.DeviceId, remote.PublicMaterial.ProtocolPublicKeyFingerprint);
            var control = identity.Retirement(before.Id, before.Fingerprint);
            var unaffected = identity.Retirement(other.PublicMaterial.DeviceId, other.PublicMaterial.ProtocolPublicKeyFingerprint);
            using var comparison = new RemoteControlIdentityStore.WebRtcReview(identity, before.Id, before.Fingerprint,
                () => throw new InvalidOperationException("Active review retired before removal."));
            Check(!comparison.Compared && comparison.PreviouslyTrusted);
            Throws<UnauthorizedAccessException>(() => comparison.Remember(other.PublicMaterial, default));
            comparison.Remember(remote.PublicMaterial, default);
            selected = identity.RequireEnrollment(before.Id, before.Fingerprint);
            Check(selected.Instance.HasValue && selected == (before with { WebRtc = true }));
            var previous = folder.Mailbox(owner, new MessagePeer(selected), new());
            previous.SetPermission(true);
            previous.SetFollow(FollowMode.ConnectWithClipboard);
            previous.Enqueue("before repair");
            int changes = 0;
            identity.RememberedPeersChanged += () => changes++;
            var original = folder.ProtectedIdentity("control");
            void Apply(RemoteControlIdentityStore.RememberedPeer snapshot, Action check) =>
                identity.MaintainPairing(snapshot, RemoteControlIdentityStore.PairingAction.Forget, check, default);
            Throws<UnauthorizedAccessException>(() => Apply(before, owner.RequireCurrent));
            Throws<UnauthorizedAccessException>(() => Apply(selected with { Fingerprint = new string('d', 64) }, owner.RequireCurrent));
            var admissions = 0;
            Throws<OperationCanceledException>(() => Apply(selected, () =>
            {
                if (++admissions == 2) throw new OperationCanceledException("Owner changed before commit.");
            }));
            writer.Block = true;
            Throws<IOException>(() => Apply(selected, owner.RequireCurrent));
            Check(admissions == 2 && changes == 0 && !control.IsCancellationRequested && !unaffected.IsCancellationRequested);
            Check(original.SequenceEqual(folder.ProtectedIdentity("control")));
            Check(identity.RememberedPeers().Contains(selected));
            writer.Block = false;
            identity.MaintainPairing(selected, RemoteControlIdentityStore.PairingAction.Repair, owner.RequireCurrent, default);
            Check(changes == 1 && !control.IsCancellationRequested && !unaffected.IsCancellationRequested);
            Check(identity.RememberedPeers().Contains(selected));
            comparison.RequireCurrent();
        }
        using (var identity = await folder.Identity("control"))
        {
            identity.RequireEnrollment(selected);
            Check(identity.TrustedMaterials.Single(p => p.DeviceId == selected.Id).IsProtocolIdentityOnly);
            Check(identity.FindWebRtcIdentity(selected.Id, selected.Fingerprint).Compared is { IsProtocolIdentityOnly: true });
            Check(!identity.TrustedMaterials.Single(p => p.DeviceId != selected.Id).IsProtocolIdentityOnly);
            var mailbox = folder.Mailbox(owner, new MessagePeer(selected), new());
            Check(mailbox.Read() is { Follow: FollowMode.ConnectWithClipboard, Items.Count: 1 });
            var connection = identity.TrustedPeers.Single(p => p.DeviceId == selected.Id).Retirement;
            var otherConnection = identity.TrustedPeers.Single(p => p.DeviceId != selected.Id).Retirement;
            Check(connection.CanBeCanceled && otherConnection.CanBeCanceled);
            int disconnected = 0;
            using var web = new RemoteControlIdentityStore.WebRtcReview(identity, selected.Id, selected.Fingerprint,
                () => disconnected++);
            Check(web.Compared && web.PreviouslyTrusted);
            identity.MaintainPairing(selected, RemoteControlIdentityStore.PairingAction.Forget, owner.RequireCurrent, default);
            Check(connection.IsCancellationRequested && !otherConnection.IsCancellationRequested && disconnected == 1);
            Throws<OperationCanceledException>(web.RequireCurrent);
            Check(identity.FindWebRtcIdentity(selected.Id, selected.Fingerprint) == (null, null));
            Check(identity.FileTransferPeers.Single().DeviceId == other.PublicMaterial.DeviceId);
            Check(await identity.ImportTrustedPeerAsync(remote.PublicMaterial));
            Throws<OperationCanceledException>(() => web.Remember(remote.PublicMaterial, default));
            var paired = identity.RequireEnrollment(selected.Id, selected.Fingerprint);
            Check(!paired.WebRtc && paired.Instance.HasValue && paired.Instance != selected.Instance);
            Throws<UnauthorizedAccessException>(() => identity.MaintainPairing(selected,
                RemoteControlIdentityStore.PairingAction.Forget, owner.RequireCurrent, default));
            var fresh = folder.Mailbox(owner, new MessagePeer(paired), new());
            Check(fresh.ReadFollow() is null);
            fresh.SetPermission(true);
            Check(fresh.Read() is { Follow: FollowMode.Manual, Items.Count: 0 });
        }
        using var restored = await folder.Identity("control");
        Check(!restored.RequireEnrollment(selected.Id, selected.Fingerprint).WebRtc);
    }

    private static async Task LegacyPairing()
    {
        using var folder = new Folder();
        using var remote = await folder.Identity("remote");
        using (var current = await folder.Identity("local"))
            Check(await current.ImportTrustedPeerAsync(remote.PublicMaterial));
        folder.EditEnrollment("local", document => Check(document.Remove("PairingInstances")));
        using (var migrated = await folder.Identity("local"))
        {
            var old = migrated.RememberedPeers().Single();
            Check(old.Instance is null);
            Check(new MessagePeer(old).Digest == new MessagePeer(old.Id, old.Fingerprint).Digest);
            migrated.MaintainPairing(old, RemoteControlIdentityStore.PairingAction.Repair, () => { }, default);
            Check(migrated.RememberedPeers().Single() == old);
        }
        using (var opened = await folder.Identity("local"))
        {
            var old = opened.RememberedPeers().Single();
            Check(old.Instance is null);
            opened.MaintainPairing(old, RemoteControlIdentityStore.PairingAction.Forget, () => { }, default);
            Check(await opened.ImportTrustedPeerAsync(remote.PublicMaterial));
            Check(opened.RememberedPeers().Single().Instance.HasValue);
        }
        folder.EditEnrollment("local", document => document["PairingInstances"]![remote.PublicMaterial.DeviceId] = Guid.Empty);
        try { using var invalid = await folder.Identity("local"); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid enrollment was accepted.");
    }

    private static Task FollowSelection()
    {
        using var folder = new Folder();
        var clock = folder.Clock;
        var schedule = new FollowSchedule(clock);
        var owner = Owner("test");
        var peer = new MessagePeer("id:trusted-device-0001", Peer.Fingerprint);
        var box = folder.Mailbox(owner, peer, new());
        box.SetPermission(true);
        box.SetFollow(FollowMode.Connect);
        var approval = box.ReadFollow()!;
        var route = new DiscoveryPeerEndpoint(SkyBridgeProtocolConstants.TcpControlDnsSdService, "peer.local", 4567,
            "paired", "resolved-dns-sd-endpoint");
        DiscoveryBrowserPeerCandidate Device(DiscoveryPeerEndpoint ep, string? fp = null) => new(
            new(CoreDiscoveryServiceKind.TcpFallback, "trusted-device-0001", "Test peer", CorePeerPlatform.Apple, "macOS",
                fp ?? peer.Fingerprint, "", "2", PeerCapabilities.Apple()), "", "") { Routes = new(ep, null, null) };
        DiscoveryBrowserSnapshot Snapshot(params DiscoveryBrowserPeerCandidate[] peers) => new(clock.Now,false,peers,[]);
        var valid = Device(route);
        var saved = Snapshot(valid);
        Check(schedule.Select(approval, saved) == valid);
        Check(schedule.Select(approval, Snapshot(valid, valid)) == valid);
        Check(schedule.Select(approval, Snapshot(valid, Device(route, Other.Fingerprint))) is null);
        Check(schedule.Select(approval, Snapshot(valid, Device(route with { Port = 4568 }))) is null);
        Check(schedule.Select(approval, Snapshot(Device(route with { Provenance = "manual" }))) is null);
        Check(schedule.Select(approval, Snapshot(Device(route with { Port = 0 }))) is null);
        foreach (int delay in new[] { 30, 60, 120, 240, 300, 300 })
        {
            Check(schedule.Begin(peer) && !schedule.Begin(peer));
            schedule.End(peer, false);
            clock.Advance(delay - 1);
            Check(!schedule.Begin(peer));
            clock.Advance(1);
        }
        Check(schedule.Select(approval, saved) is null && schedule.Begin(peer));
        schedule.End(peer, true);
        Check(schedule.Begin(peer));
        schedule.End(peer, false);
        clock.Advance(30);
        Check(schedule.Begin(peer));
        Check(FollowSchedule.Interval(true, false, 0.5).TotalSeconds == 15);
        Check(FollowSchedule.Interval(false, false, 0.5).TotalSeconds == 45);
        Check(FollowSchedule.Interval(true, true, 0.5).TotalSeconds == 90);
        Check(schedule.Select(approval, Snapshot(valid)) == valid);
        owner.Revoke();
        Check(schedule.Select(approval, Snapshot(valid)) is null);
        return Task.CompletedTask;
    }

    private static Task ClipboardWire()
    {
        using var plain = RemoteClipboardPayload.Create("text/plain", Encoding.UTF8.GetBytes("本机 · test"));
        byte[] Encode(RemoteClipboardPayload value) =>
            LanProductControlMessages.Encode(LanControlMessageKind.Clipboard, DirectClipboardPayload.FromLocal(value));
        var wire = Encode(plain);
        var frame = LanProductControlMessages.Decode(wire);
        Check(frame.Payload.GetProperty("dataBase64").GetString() == Convert.ToBase64String(plain.Data));
        using var decoded = DirectClipboardPayload.Decode(frame);
        Check(decoded.Data.SequenceEqual(plain.Data));
        using var limit = RemoteClipboardPayload.Create("text/plain", Enumerable.Repeat((byte)'x', 750 * 1024).ToArray());
        using var restored = DirectClipboardPayload.Decode(LanProductControlMessages.Decode(Encode(limit)));
        Check(restored.Data.Length == 750 * 1024);
        using var tooBig = RemoteClipboardPayload.Create("text/plain", Enumerable.Repeat((byte)'x', 750 * 1024 + 1).ToArray());
        Throws<InvalidDataException>(() => Encode(tooBig));
        using var files = RemoteClipboardPayload.Create("text/uri-list", "file:///fixture"u8.ToArray());
        Throws<InvalidDataException>(() => Encode(files));
        using var wrong = RemoteClipboardPayload.Create("image/png", "not an image"u8.ToArray());
        Throws<InvalidDataException>(() => Encode(wrong));
        var nonCanonical = new { mimeType = "text/plain", dataBase64 = "WA== ", sentAt = 1.0 };
        Throws<InvalidDataException>(() => DirectClipboardPayload.Decode(LanProductControlMessages.Decode(
            LanProductControlMessages.Encode(LanControlMessageKind.Clipboard, nonCanonical))));
        return Task.CompletedTask;
    }

    private static async Task Concurrent()
    {
        using var folder = new Folder();
        var db = folder.Open();
        db.Enqueue(Peer, "pending", true);
        var claims = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => folder.Open().Claim(Peer, true))));
        Check(claims.Count(x => x is not null) == 1);
        for (int i = 0; i < 501; i++)
            db.Accept(Peer, new(Guid.NewGuid(), "history " + i, i), true);
        var view = db.Read(Peer, true)!;
        Check(view.Items.Count == 500 && view.Items[0].State == DeviceTextState.AwaitingReceipt &&
            view.Items[1].Letter.Text == "history 2" && db.Read(Peer, true, view.Revision) is null);
    }
}
