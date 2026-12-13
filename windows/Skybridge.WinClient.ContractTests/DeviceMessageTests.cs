using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.Messaging;
using Skybridge.WinClient.Services.Audio;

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
        ("device text simultaneous writers claim once and keep live intents during history compaction", Concurrent)
    ];

    private static readonly MessagePeer Peer = new("desk-a", new string('a', 64));
    private static readonly MessagePeer Other = new("desk-a", new string('b', 64));

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(1750000000);
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(int seconds) => Now = Now.AddSeconds(seconds);
    }

    private sealed class Folder : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("paired-message-");
        private readonly ISessionProtector _protector = OperatingSystem.IsWindows()
            ? new DpapiSessionProtector() : new ClassicFileTransferOperationTests.IsolatedProtector();
        internal readonly Clock Clock = new();
        internal DeviceMessageStore Open(string account = "sample-user", Action? check = null) =>
            new(_dir.FullName, account, _protector, check ?? (() => { }), Clock);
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
