using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.RemoteControl;
using Skybridge.WinClient.ViewModels;

internal static class RemoteClipboardTests
{
    internal static IReadOnlyList<(string Name, Func<Task> Run)> Cases { get; } =
    [
        ("clipboard wire validates UTF-8, PNG, nested size, required fields and lease", Wire),
        ("clipboard host consent is separate and resets on each control grant", Consent),
        ("clipboard reader admits larger frames only during an active grant", FrameLimit),
        ("clipboard over encrypted TCP starts after approval, carries both directions and does not echo", Bidirectional),
        ("clipboard observer promotion starts from a new baseline and revocation stops both directions", Handoff),
        ("clipboard host rejects omitted, unrelated and previous controller leases", RemoteControlHostSessionTests.ClipboardLeases),
        ("clipboard Mac host delivery requires a newer authenticated counter and the current grant", RemoteControlViewerSessionTests.ClipboardFromMac),
        ("clipboard pending UI writes cannot outlive an account change or disabled setting", Revoked),
        ("clipboard delayed local reads cannot be sent after ownership changes", DelayedRead),
        ("clipboard owner is exclusive across local host and viewer sessions", Exclusive)
    ];

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static async Task Reject<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    // Captured with Mac RemoteMessage and RemoteClipboardPayload from the LAN control path.
    internal const string AppleHostNotice = """{"payload":"eyJkYXRhIjoiVTJ0NVFuSnBaR2RsSU9XRnNlUzZxeUR3bjVPTyIsIm1pbWVUeXBlIjoidGV4dFwvcGxhaW4iLCJzZW50QXQiOjE3OTcwOTEyMDAuNzV9","type":"clipboard"}""";

    internal static IEnumerable<byte[]> EncodeReplies()
    {
        var lease = Guid.Parse("d19aa60e-c134-435d-ad7e-6ded90a8ce30");
        using var text = new RemoteClipboardPayload("text/plain", "SkyBridge 共享 📎"u8.ToArray(), 1797091200.75);
        using var image = new RemoteClipboardPayload("image/png", Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="), text.SentAt);
        foreach (var content in new[] { text, image })
        {
            content.Validate();
            yield return RemoteControlWire.EncodeMessage("clipboard", content, lease);
        }
    }

    private static async Task Wire()
    {
        Require(EncodeReplies().Count() == 2, "Both Apple wire shapes must encode.");
        var lease = Guid.NewGuid();
        var value = RemoteClipboardPayload.Create("text/plain", new byte[RemoteClipboardPayload.MaxBytes]);
        value.Data.AsSpan().Fill((byte)'a');
        using (value)
        {
            value.Validate();
            var body = RemoteControlWire.EncodeMessage("clipboard", value, lease);
            Require(body.Length + 512 < RemoteControlWire.MaximumOutboundFrameBytes, "The maximum nested payload does not fit.");
            var message = RemoteControlWire.Decode<RemoteControlMessage>(body);
            using var decoded = RemoteControlWire.Decode<RemoteClipboardPayload>(message.Payload);
            decoded.Validate();
            Require(message.Type == "clipboard" && message.InputControlLease == lease &&
                decoded.Data.AsSpan().SequenceEqual(value.Data), "The Codable object changed its content or lease.");
        }
        Require(!value.Data.AsSpan().ContainsAnyExcept((byte)0), "Owned clipboard data was not retired.");
        using var text = RemoteClipboardPayload.Create("text/plain", "文字 ✓"u8.ToArray());
        foreach (var invalid in new[]
        {
            text with { Data = [] }, text with { Data = [0xC0, 0x8f] }, text with { Data = [0] },
            text with { Data = new byte[RemoteClipboardPayload.MaxBytes + 1] },
            text with { SentAt = double.PositiveInfinity }, text with { SentAt = -1 },
            text with { MimeType = "application/octet-stream" }, text with { MimeType = "image/png" }
        })
            await Reject<InvalidDataException>(() => { invalid.Validate(); return Task.CompletedTask; });
        foreach (var bad in new[]
        {
            """{"data":"YQ==","mimeType":"text/plain"}""",
            """{"data":"YQ==","mimeType":"text/plain","mimeType":"text/plain","sentAt":1}""",
            """{"data":"YQ==","mimeType":"text/plain","file":true,"sentAt":1}"""
        })
            await Reject<JsonException>(() =>
            {
                using var invalid = RemoteControlWire.Decode<RemoteClipboardPayload>(Encoding.UTF8.GetBytes(bad));
                return Task.CompletedTask;
            });
    }

    private static async Task Consent()
    {
        var calls = new List<(bool Input, bool Share)>();
        var pending = new RemoteControlHostSessionStatus(Guid.NewGuid(), "Laptop", "desktop",
            RemoteControlHostSessionPhase.AwaitingApproval, true, ClipboardRequested: true);
        var row = new RemoteControlHostSessionViewModel(pending, name => name, () => false,
            (_, input, share, audio) => { Require(!audio, "Clipboard approval included sound."); calls.Add((input, share)); return Task.CompletedTask; },
            (_, share) => { calls.Add((true, share)); return Task.CompletedTask; }, _ => Task.CompletedTask);
        Require(row.ShowClipboardDecision && !row.ShareClipboard && !row.ApproveControlCommand.CanExecute(null)
            && row.ApproveViewingCommand.CanExecute(null), "The new session inherited a clipboard decision.");
        row.ShareClipboard = true;
        row.ApproveViewingCommand.Execute(null);
        row.Apply(pending with { Phase = RemoteControlHostSessionPhase.Viewing });
        Require(!row.ShareClipboard && !row.TransferInputCommand.CanExecute(null), "An observer retained clipboard approval.");
        row.ShareClipboard = true;
        row.TransferInputCommand.Execute(null);
        row.Apply(pending with { Phase = RemoteControlHostSessionPhase.Controlling, ClipboardActive = true });
        Require(!row.ShowClipboardDecision && !row.ShareClipboard && row.StatusText == "RemoteClipboardActive" &&
            calls.SequenceEqual([(false, false), (true, true)]), "The explicit grant was not reflected in the host controls.");
        row.Apply(pending with { Phase = RemoteControlHostSessionPhase.Viewing });
        Require(!row.TransferInputCommand.CanExecute(null), "Revocation retained the previous checkbox.");
        var hub = new RemoteClipboardHub(new Port(), false);
        await Reject<NotSupportedException>(() => Task.FromResult(hub.Request()));
        hub.SetEnabled(true);
        var old = hub.Request();
        hub.SetEnabled(false);
        hub.SetEnabled(true);
        Require(!hub.Allows(old) && old.Permission.IsCancellationRequested, "Settings revived a stale grant.");
    }

    private static async Task FrameLimit()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        await using var transport = new TcpProductControlTransport(peer, 65536, 8_000_000);
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, 65537);
        var receive = transport.ReadDesktopAsync(() => false, deadline.Token);
        await client.GetStream().WriteAsync(header, deadline.Token);
        await Reject<InvalidDataException>(() => receive);
    }

    // This isolated port supplies deterministic UI barriers. The protocol sessions,
    // secure envelopes, transport, coordinator and host decisions below are real.
    internal sealed class Port : IRemoteClipboardPort
    {
        private uint _sequence = 1;
        private byte[] _bytes = "before approval"u8.ToArray();
        internal int Reads;
        internal int Writes;
        internal Action? BeforeWrite;
        internal Task ReadBarrier = Task.CompletedTask;
        internal Task WriteBarrier = Task.CompletedTask;
        internal readonly TaskCompletionSource ReadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource WriteEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Channel<byte[]> Received = Channel.CreateBounded<byte[]>(8);
        public uint Sequence => Volatile.Read(ref _sequence);

        internal void Copy(byte[] data)
        {
            _bytes = data;
            Interlocked.Increment(ref _sequence);
        }

        public async Task<RemoteClipboardPayload?> ReadAsync(uint expected, Func<bool> current, CancellationToken token)
        {
            if (!current()) throw new InvalidOperationException("The inactive desktop was read.");
            Interlocked.Increment(ref Reads);
            var snapshot = _bytes.ToArray();
            ReadEntered.TrySetResult();
            await ReadBarrier.WaitAsync(token);
            return RemoteClipboardPayload.Create("text/plain", snapshot);
        }

        public async Task WriteAsync(RemoteClipboardPayload data, Func<Action, bool> commit, CancellationToken token)
        {
            WriteEntered.TrySetResult();
            await WriteBarrier.WaitAsync(token);
            BeforeWrite?.Invoke();
            commit(() =>
            {
                var bytes = data.Data.ToArray();
                Copy(bytes);
                Interlocked.Increment(ref Writes);
                if (!Received.Writer.TryWrite(bytes)) throw new InvalidOperationException("Clipboard feedback loop.");
            });
        }

        internal async Task Expect(byte[] expected, CancellationToken token)
        {
            var result = await Received.Reader.ReadAsync(token);
            Require(result.AsSpan().SequenceEqual(expected), "Clipboard bytes differed across the secure channel.");
        }
    }

    private sealed class Pair
    {
        internal readonly RemoteControlHostAccessCoordinator Access = new();
        internal readonly Port Host = new();
        internal readonly Port Viewer;
        internal readonly RemoteClipboardHub HostHub;
        internal readonly RemoteClipboardHub ViewerHub;
        internal readonly Guid Id;
        internal readonly CancellationToken Token;
        internal bool AccountCurrent = true;
        internal required RemoteControlViewerSession Session;

        internal Pair(CancellationToken token, RemoteClipboardHub viewerHub, Port viewer)
        {
            HostHub = new(Host, true, () => AccountCurrent);
            Viewer = viewer;
            ViewerHub = viewerHub;
            Token = token;
            Id = Access.Reserve(() => throw new InvalidOperationException("Unexpected disconnect."));
            Access.Authenticate(Id, "test-viewer", "Viewer");
        }

        internal async Task WaitUntil(Func<bool> condition)
        {
            while (!condition()) await Task.Delay(10, Token);
        }

        internal async Task Revoke()
        {
            var other = Access.Reserve(() => throw new InvalidOperationException("Unexpected disconnect."));
            Access.Authenticate(other, "other", "Other viewer");
            var approval = Access.RequestApprovalAsync(other, true, new(_ => Task.CompletedTask, (_, _) => Task.CompletedTask), Token);
            await Access.ApproveAsync(other, true, Token);
            await approval;
            Access.MarkReady(other);
            await WaitUntil(() => Session.Access?.AllowsInput == false && !HostHub.HasOwner && !ViewerHub.HasOwner);
        }
    }

    private static async Task Connected(bool control, Func<Pair, Task> test, bool expectSettingsStop = false)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
        using var incoming = await listener.AcceptTcpClientAsync(token);
        await using var viewerWire = new TcpProductControlTransport(client, 8_000_000, 8_000_000);
        await using var hostWire = new TcpProductControlTransport(incoming, 65536, 8_000_000);
        using var hostKeys = new ProductSessionKeys(ProductHandshakeRole.Responder, "clipboard-session",
            RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
        using var viewerKeys = new ProductSessionKeys(ProductHandshakeRole.Initiator, hostKeys.SessionId,
            hostKeys.TranscriptHash, hostKeys.ReceiveKey, hostKeys.SendKey);
        var viewerPort = new Port();
        var viewerHub = new RemoteClipboardHub(viewerPort, true);
        using var viewer = new RemoteControlViewerSession(viewerWire, viewerKeys,
            new("Test account", "NEBULA-TEST", "id:11111111-1111-4111-8111-111111111111", "Test Windows device"),
            (_, _) => throw new InvalidOperationException("No video was requested by the test."), _ => { }, viewerHub.Request());
        var pair = new Pair(token, viewerHub, viewerPort)
        {
            Session = viewer
        };
        await using var host = new RemoteControlHostSession(hostWire, hostKeys, IPAddress.Loopback,
            (_, video, audio) => new RemoteControlHostSessionTests.FakeStream(Task.CompletedTask, video, audio),
            (_, _) => { }, pair.Access, pair.Id, pair.HostHub);
        var hostTask = host.RunAsync(token);
        var viewerTask = viewer.RunAsync(token);
        try
        {
            await pair.WaitUntil(() => pair.Access.Snapshot.Single().Phase == RemoteControlHostSessionPhase.AwaitingApproval);
            Require(pair.Access.Snapshot.Single().ClipboardRequested, "The host did not present the request.");
            await Reject<InvalidOperationException>(() => pair.Access.ApproveAsync(pair.Id, true, token));
            Require(!pair.HostHub.HasOwner && !pair.ViewerHub.HasOwner, "Pending approval activated the clipboard.");
            await pair.Access.ApproveAsync(pair.Id, control, token, control);
            Require((await viewer.Ready.WaitAsync(token)).AllowsInput == control, "Unexpected viewer access.");
            await pair.WaitUntil(() => pair.HostHub.HasOwner == control && pair.ViewerHub.HasOwner == control);
            Require(pair.Host.Reads == 0 && pair.Viewer.Reads == 0, "Preexisting clipboard contents were read.");
            await test(pair);
            if (expectSettingsStop) await Reject<InvalidOperationException>(() => hostTask.WaitAsync(token));
            else Require(!hostTask.IsCompleted && !viewerTask.IsCompleted, "Desktop disconnected unexpectedly.");
        }
        finally
        {
            await deadline.CancelAsync();
            try { await hostTask; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (InvalidOperationException) when (expectSettingsStop && pair.HostHub.Enabled == false) { }
            try { await viewerTask; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            pair.Access.Retire(pair.Id);
        }
        Require(!pair.HostHub.HasOwner && !pair.ViewerHub.HasOwner, "Disconnected session retained the clipboard.");
    }

    private static Task Bidirectional() => Connected(true, async pair =>
    {
        var first = "Clipboard 共享 🔤"u8.ToArray();
        var large = Encoding.UTF8.GetBytes(new string('界', 60_000));
        pair.Host.Copy(first);
        await pair.Viewer.Expect(first, pair.Token);
        pair.Viewer.Copy(large);
        await pair.Host.Expect(large, pair.Token);
        await Task.Delay(650, pair.Token);
        Require(pair.Host.Reads == 1 && pair.Viewer.Reads == 1 && pair.Host.Writes == 1 && pair.Viewer.Writes == 1,
            "A remote clipboard update was echoed.");
    });

    private static Task Handoff() => Connected(false, async pair =>
    {
        pair.Host.Copy("observer"u8.ToArray());
        pair.Viewer.Copy("not granted"u8.ToArray());
        await Reject<InvalidOperationException>(() => pair.Access.TransferInputAsync(pair.Id, pair.Token));
        await pair.Access.TransferInputAsync(pair.Id, pair.Token, true);
        await pair.WaitUntil(() => pair.HostHub.HasOwner && pair.ViewerHub.HasOwner);
        await Task.Delay(580, pair.Token);
        Require(pair.Host.Reads == 0 && pair.Viewer.Reads == 0, "Promotion sent observer data.");
        var change = "controller"u8.ToArray();
        pair.Viewer.Copy(change);
        await pair.Host.Expect(change, pair.Token);
        await pair.Revoke();
        pair.Host.Copy("private after handoff"u8.ToArray());
        pair.Viewer.Copy("former controller"u8.ToArray());
        await Task.Delay(600, pair.Token);
        Require(pair.Host.Reads == 0 && pair.Viewer.Reads == 1 && pair.Host.Writes == 1, "Revocation did not stop the clipboard.");
    });

    private static async Task Revoked()
    {
        await Connected(true, async pair =>
        {
            pair.Host.BeforeWrite = () => pair.AccountCurrent = false;
            pair.Viewer.Copy("retired account"u8.ToArray());
            await pair.Host.WriteEntered.Task.WaitAsync(pair.Token);
            await Task.Delay(100, pair.Token);
            Require(pair.Host.Writes == 0, "A write survived account replacement.");
        });
        await Connected(true, async pair =>
        {
            pair.Host.WriteBarrier = Task.Delay(Timeout.Infinite, pair.Token);
            pair.Viewer.Copy("retired setting"u8.ToArray());
            await pair.Host.WriteEntered.Task.WaitAsync(pair.Token);
            pair.HostHub.SetEnabled(false);
            Require(pair.Host.Writes == 0 && !pair.HostHub.HasOwner, "The disabled clipboard remained active.");
        }, true);
    }

    private static Task DelayedRead() => Connected(true, async pair =>
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.Host.ReadBarrier = release.Task;
        pair.Host.Copy("old controller only"u8.ToArray());
        await pair.Host.ReadEntered.Task.WaitAsync(pair.Token);
        await pair.Revoke();
        release.SetResult();
        await Task.Delay(640, pair.Token);
        Require(pair.Viewer.Writes == 0, "A delayed read was transmitted after handoff.");
    });

    private static Task Exclusive() => Connected(true, async pair =>
    {
        using var keys = new ProductSessionKeys(ProductHandshakeRole.Responder, "other-session",
            RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
        using var secure = new RemoteControlSecureSession(keys);
        var (carrier, _) = RemoteControlViewerSessionTests.Transport.Pair();
        var other = new RemoteClipboardSession(carrier, secure, (_, apply) => { apply?.Invoke(); return true; });
        await other.RunAsync(async _ =>
        {
            other.Request(pair.HostHub.Request());
            await Reject<InvalidOperationException>(() => { other.Activate(Guid.NewGuid()); return Task.CompletedTask; });
        }, pair.Token);
        Require(pair.HostHub.HasOwner && pair.Host.Reads == 0, "A second request displaced the first grant.");
    });
}
