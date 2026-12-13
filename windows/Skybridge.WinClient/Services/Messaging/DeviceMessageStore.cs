using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Skybridge.WinClient.Services.Messaging;

// File paths, indexes and query parameters contain neither text nor device names.
// One write transaction covers the message, its history state and the current delivery attempt.
internal sealed class DeviceMessageStore
{
    private readonly string _owner;
    private readonly string _path;
    private readonly ISessionProtector _protection;
    private readonly TimeProvider _clock;
    private readonly Action _requireOwner;
    private const long Day = 86_400_000;
    private static readonly JsonSerializerOptions Json = new()
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };

    internal DeviceMessageStore(string directory, string owner, ISessionProtector protection,
        Action requireOwner, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        _owner = DeviceText.Digest("device-text/account/1", owner);
        _path = Path.Combine(directory, "messages", _owner + ".sqlite3");
        _protection = protection;
        _clock = clock ?? TimeProvider.System;
        _requireOwner = requireOwner;
    }

    internal bool Exists
    {
        get
        {
            try
            {
                if ((File.GetAttributes(_path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new InvalidDataException("Message history must be a regular file.");
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }
    }

    private static SqliteCommand Command(SqliteTransaction tx, string text, params (string Name, object Value)[] args)
    {
        var cmd = new SqliteCommand(text, tx.Connection, tx);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private static long Number(SqliteTransaction tx, string sql, params (string, object)[] args)
    {
        using var cmd = Command(tx, sql, args);
        return cmd.ExecuteScalar() is long result ? result : throw new InvalidDataException("Missing message store counter.");
    }

    private static int Write(SqliteTransaction tx, string sql, params (string, object)[] args)
    {
        using var cmd = Command(tx, sql, args);
        return cmd.ExecuteNonQuery();
    }

    private static SqliteConnection Connection(string file) => new(new SqliteConnectionStringBuilder
    {
        DataSource = file, DefaultTimeout = 3, Pooling = false, Mode = SqliteOpenMode.ReadWrite
    }.ToString());

    private static void OpenDatabase(SqliteConnection db)
    {
        db.Open();
        using var options = db.CreateCommand();
        options.CommandText = "PRAGMA synchronous=FULL; PRAGMA secure_delete=ON; PRAGMA trusted_schema=OFF;";
        options.ExecuteNonQuery();
    }

    private static void Validate(SqliteTransaction tx)
    {
        if (Number(tx, "PRAGMA application_id") != 1396855879 || Number(tx, "PRAGMA user_version") != 1 ||
            Number(tx, "SELECT count(*) FROM changes") != 1)
            throw new InvalidDataException("Unsupported message store. Original data retained.");
    }

    private void Initialize()
    {
        // A refused first request must roll back only that request. Publish a complete
        // schema before processing it, never a zero-byte file or a partially built store.
        // Distinct first callers may all have observed a missing file. Serializing
        // publication prevents a rename over a database a different caller just opened.
        using var creation = ExclusiveFileWriter.Acquire(_path, retries: 200);
        if (Exists) return;
        var staging = _path + "." + Guid.NewGuid().ToString("N") + ".new";
        File.Open(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();
        try
        {
            using (var db = Connection(staging))
            {
                OpenDatabase(db);
                using var tx = db.BeginTransaction(deferred: false);
                using var resource = typeof(DeviceMessageStore).Assembly.GetManifestResourceStream("SkyBridge.Messages.Schema")
                    ?? throw new InvalidDataException("Missing message store schema.");
                using var reader = new StreamReader(resource);
                Write(tx, reader.ReadToEnd());
                Validate(tx);
                tx.Commit();
            }
            File.Move(staging, _path, overwrite: false);
        }
        finally { File.Delete(staging); }
    }

    private T Transaction<T>(Func<SqliteTransaction, long, T> work)
    {
        _requireOwner();
        var folder = Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Unexpected message folder.");
        if (!Exists) Initialize();
        if (!Exists || new FileInfo(_path).Length == 0) throw new InvalidDataException("Message store is empty.");
        using var db = Connection(_path);
        OpenDatabase(db);
        using var tx = db.BeginTransaction(deferred: false);
        Validate(tx);
        long now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        Write(tx, """
            UPDATE inbox SET state=5,attempt=NULL,due=0 WHERE state IN (1,2) AND created<=$cut;
            UPDATE inbox SET state=CASE WHEN attempts>=5 THEN 4 ELSE 1 END,
                attempt=NULL,due=due+(30000 << (attempts-1)) WHERE state=2 AND due<=$now;
            """, ("$cut", now - Day), ("$now", now));
        var value = work(tx, now);
        _requireOwner();
        tx.Commit();
        return value;
    }

    private byte[] Protect(MessagePeer peer, string binding, DeviceText? text)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Stored(_owner, peer.Digest, binding, text), Json);
        try { return _protection.Protect(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private sealed record Stored(string Owner, string Peer, string Binding, DeviceText? Letter);

    private DeviceText? Open(MessagePeer peer, string binding, byte[] ciphertext)
    {
        if (ciphertext.Length is < 1 or > 524288) throw new InvalidDataException("Invalid sealed message length.");
        byte[] bytes = _protection.Unprotect(ciphertext);
        try
        {
            var row = JsonSerializer.Deserialize<Stored>(bytes, Json);
            if (row is null || row.Peer != peer.Digest || row.Owner != _owner || row.Binding != binding)
                throw new InvalidDataException("Sealed message does not belong to this conversation.");
            return row.Letter?.Checked();
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string Binding(Guid id, bool incoming) => (incoming ? "in/" : "out/") + id.ToString("D");

    private DeviceText Decode(MessagePeer peer, Guid id, bool incoming, byte[] bytes)
    {
        var message = Open(peer, Binding(id, incoming), bytes);
        if (message is not { Attempt: null } || message.Id != id)
            throw new InvalidDataException("Incorrect message identity.");
        return message;
    }

    private bool Allowed(SqliteTransaction tx, MessagePeer peer, bool fullTrust)
    {
        if (fullTrust) return true;
        using var cmd = Command(tx, "SELECT proof FROM grants WHERE peer=$peer", ("$peer", peer.Digest));
        if (cmd.ExecuteScalar() is not byte[] proof) return false;
        if (Open(peer, "allow", proof) is not null) throw new InvalidDataException("Invalid message grant.");
        return true;
    }

    // Separate purpose-bound records also work on version-one databases.
    // Enabling automatic MAIN never implicitly approves clipboard transfer.
    private static string GrantKey(MessagePeer peer, string purpose) =>
        DeviceText.Digest("paired-permission/1", peer.Digest, purpose);

    // This index only avoids opening every paired conversation. A match still
    // needs both the protected grant and a fresh local trust decision.
    internal static string FollowHint(MessagePeer peer) => GrantKey(peer, "follow");
    internal HashSet<string> GrantHints() => Transaction((tx, _) =>
    {
        using var cmd = Command(tx, "SELECT peer FROM grants");
        using var reader = cmd.ExecuteReader();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) keys.Add(reader.GetString(0));
        return keys;
    });

    private bool HasGrant(SqliteTransaction tx, MessagePeer peer, string purpose)
    {
        using var cmd = Command(tx, "SELECT proof FROM grants WHERE peer=$peer", ("$peer", GrantKey(peer, purpose)));
        if (cmd.ExecuteScalar() is not byte[] proof) return false;
        if (Open(peer, purpose, proof) is not null) throw new InvalidDataException("Invalid paired permission.");
        return true;
    }

    private void Grant(SqliteTransaction tx, MessagePeer peer, string purpose, bool enable)
    {
        var key = GrantKey(peer, purpose);
        if (enable)
            Write(tx, "INSERT OR REPLACE INTO grants(peer,proof) VALUES($peer,$proof)",
                ("$peer", key), ("$proof", Protect(peer, purpose, null)));
        else Write(tx, "DELETE FROM grants WHERE peer=$peer", ("$peer", key));
    }

    private FollowMode ReadMode(SqliteTransaction tx, MessagePeer peer, bool allowed)
    {
        if (!allowed || !HasGrant(tx, peer, "follow")) return FollowMode.Manual;
        return HasGrant(tx, peer, "follow/clipboard") ? FollowMode.ConnectWithClipboard : FollowMode.Connect;
    }

    internal FollowMode ReadFollow(MessagePeer peer, bool fullTrust) =>
        Transaction((tx, _) => ReadMode(tx, peer, Allowed(tx, peer, fullTrust)));

    internal void SetFollow(MessagePeer peer, bool fullTrust, FollowMode mode) => Transaction((tx, _) =>
    {
        if (!Enum.IsDefined(mode)) throw new InvalidDataException("Unknown auto-connect choice.");
        if (mode != FollowMode.Manual && !Allowed(tx, peer, fullTrust))
            throw new UnauthorizedAccessException("Device approval is required for automatic messages.");
        Grant(tx, peer, "follow", mode != FollowMode.Manual);
        Grant(tx, peer, "follow/clipboard", mode == FollowMode.ConnectWithClipboard);
        return Write(tx, "UPDATE changes SET revision=revision+1");
    });

    // A file-only pairing must not silently gain messaging access. It needs its own
    // local approval. Forgetting the peer also prevents the transport from binding.
    internal void SetPermission(MessagePeer peer, bool allow) => Transaction((tx, _) =>
    {
        if (allow)
            Write(tx, "INSERT OR REPLACE INTO grants(peer,proof) VALUES($peer,$proof)",
                ("$peer", peer.Digest), ("$proof", Protect(peer, "allow", null)));
        else
        {
            Grant(tx, peer, "follow", false);
            Grant(tx, peer, "follow/clipboard", false);
            Write(tx, "DELETE FROM grants WHERE peer=$peer", ("$peer", peer.Digest));
            Write(tx, "UPDATE inbox SET state=5,attempt=NULL,due=0 WHERE peer=$peer AND state IN (1,2)", ("$peer", peer.Digest));
        }
        return Write(tx, "UPDATE changes SET revision=revision+1");
    });

    internal DeviceConversation? Read(MessagePeer peer, bool fullTrust, long? after = null) =>
        Transaction<DeviceConversation?>((tx, _) =>
        {
            var revision = Number(tx, "SELECT revision FROM changes");
            if (revision == after) return null;
            var allowed = Allowed(tx, peer, fullTrust);
            var follow = ReadMode(tx, peer, allowed);
            var rows = new List<ConversationRow>();
            using var cmd = Command(tx, "SELECT id,state,body FROM inbox WHERE peer=$peer ORDER BY seq LIMIT 501", ("$peer", peer.Digest));
            using var cursor = cmd.ExecuteReader();
            while (cursor.Read())
            {
                var id = Guid.ParseExact(cursor.GetString(0), "D");
                var state = (DeviceTextState)cursor.GetInt32(1);
                if (!Enum.IsDefined(state) || rows.Count == 500) throw new InvalidDataException("Invalid conversation history.");
                rows.Add(new(Decode(peer, id, state == DeviceTextState.Received, (byte[])cursor[2]), state));
            }
            return new(allowed, follow, revision, rows);
        });

    private void Insert(SqliteTransaction tx, MessagePeer peer, DeviceText text, DeviceTextState state, long now)
    {
        var body = Protect(peer, Binding(text.Id, state == DeviceTextState.Received), text with { Attempt = null });
        if (Write(tx, """
            INSERT INTO inbox(id,peer,state,attempts,created,due,body)
            VALUES($id,$peer,$state,0,$now,$now,$body)
            """, ("$id", text.Id.ToString("D")), ("$peer", peer.Digest), ("$state", (int)state),
                ("$now", now), ("$body", body)) != 1)
            throw new InvalidDataException("Incomplete message insertion.");
    }

    internal Guid Enqueue(MessagePeer peer, string draft, bool fullTrust)
    {
        string value = DeviceText.Normalize(draft);
        return Transaction((tx, now) =>
        {
            if (!Allowed(tx, peer, fullTrust)) throw new UnauthorizedAccessException("Messaging approval is required.");
            var text = new DeviceText(Guid.NewGuid(), value, LanProductControlMessages.Timestamp(DateTimeOffset.FromUnixTimeMilliseconds(now)));
            Insert(tx, peer, text, DeviceTextState.Queued, now);
            return text.Id;
        });
    }

    internal DeviceText? Claim(MessagePeer peer, bool fullTrust) =>
        Transaction<DeviceText?>((tx, now) =>
        {
            if (!Allowed(tx, peer, fullTrust)) return null;
            DeviceText next;
            using (var cmd = Command(tx, "SELECT id,body FROM inbox WHERE peer=$peer AND state=1 AND due<=$now ORDER BY seq LIMIT 1",
                ("$peer", peer.Digest), ("$now", now)))
            using (var row = cmd.ExecuteReader())
            {
                if (!row.Read()) return null;
                next = Decode(peer, Guid.ParseExact(row.GetString(0), "D"), false, (byte[])row[1]);
            }
            var attempt = Guid.NewGuid();
            if (Write(tx, "UPDATE inbox SET state=2,attempts=attempts+1,attempt=$attempt,due=$due WHERE id=$id AND peer=$peer AND state=1",
                ("$attempt", attempt.ToString("D")), ("$due", now + 60_000), ("$id", next.Id.ToString("D")),
                ("$peer", peer.Digest)) != 1) throw new InvalidDataException("Delivery intent changed.");
            return next with { Attempt = attempt };
        });

    internal DeviceTextReceipt? Accept(MessagePeer peer, DeviceText wire, bool fullTrust)
    {
        var text = wire.Checked();
        return Transaction<DeviceTextReceipt?>((tx, now) =>
        {
            if (!Allowed(tx, peer, fullTrust)) throw new UnauthorizedAccessException("Messaging approval is required.");
            bool known;
            using (var cmd = Command(tx, "SELECT peer,state,body FROM inbox WHERE id=$id", ("$id", text.Id.ToString("D"))))
            using (var row = cmd.ExecuteReader())
            {
                known = row.Read();
                if (known && (row.GetString(0) != peer.Digest || row.GetInt32(1) != 0 ||
                    Decode(peer, text.Id, true, (byte[])row[2]) != (text with { Attempt = null })))
                    throw new InvalidDataException("Conflicting message identifier.");
            }
            if (!known) Insert(tx, peer, text, DeviceTextState.Received, now);
            return text.Attempt is Guid attempt ? new(text.Id, attempt,
                LanProductControlMessages.Timestamp(DateTimeOffset.FromUnixTimeMilliseconds(now))) : null;
        });
    }

    internal void Confirm(MessagePeer peer, DeviceTextReceipt receipt, bool fullTrust) => Transaction((tx, _) =>
    {
        if (!Allowed(tx, peer, fullTrust)) throw new UnauthorizedAccessException("Messaging approval is required.");
        if (!double.IsFinite(receipt.ReceivedAt)) throw new InvalidDataException("Invalid receipt time.");
        using (var cmd = Command(tx, "SELECT peer,state,attempt,body FROM inbox WHERE id=$id",
            ("$id", receipt.Message.ToString("D"))))
        using (var row = cmd.ExecuteReader())
        {
            if (!row.Read() || row.GetString(0) != peer.Digest || row.GetInt32(1) is not (2 or 3) ||
                row.GetString(2) != receipt.Attempt.ToString("D"))
                throw new InvalidDataException("Receipt does not match the device and current attempt.");
            Decode(peer, receipt.Message, false, (byte[])row[3]);
            if (row.GetInt32(1) == 3) return 0;
        }
        if (Write(tx, "UPDATE inbox SET state=3,due=0 WHERE id=$id AND state=2 AND peer=$peer AND attempt=$attempt",
            ("$id", receipt.Message.ToString("D")), ("$peer", peer.Digest), ("$attempt", receipt.Attempt.ToString("D"))) != 1)
            throw new InvalidDataException("Delivery intent changed.");
        return 1;
    });
}
