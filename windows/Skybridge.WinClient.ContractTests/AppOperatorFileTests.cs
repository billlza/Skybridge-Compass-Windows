using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.FileTransfer;

internal static partial class AppOperatorTests
{
    private static AppOperatorRequest Command(string method, object args) =>
        new(Guid.NewGuid().ToString("D"), method, JsonSerializer.SerializeToElement(args));

    private static byte[] Frame(AppOperatorRequest request) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
    {
        protocol = AppOperatorServer.Protocol,
        id = request.Id,
        method = request.Method,
        @params = request.Parameters
    }) + "\n");

    private static async Task FileCatalogAsync()
    {
        var generation = Guid.Parse("635ccfd2-026b-4058-8ada-1eed4b06f6d4");
        var signer = new string('a', 64);
        var route = new LanFileRecipient(generation, "设备-Δ", signer, 4141, "Receiver", true, true, false);
        var usb = route with { RouteGeneration = Guid.NewGuid(), IsUsb = true };
        var room = new WindowsWebRtcFileRecipient(WebRtcProductSessionIncarnation.Create(), route.DeviceId, route.DisplayName, signer);
        var catalog = AppFileRecipient.Current([route, usb, route with { SupportsApproval = false }], room);
        const string first = "file-bd6c95a2a5d945193c9d78a42d168d5f0e9ff1906146c90ed9ed6a78d42ea21e";
        Check(catalog.Length == 3 && catalog[0].Reference == first &&
            catalog.Select(c => c.Transport).SequenceEqual(["network", "usb", "webrtc"]) &&
            catalog.Select(c => c.Reference).Distinct().Count() == 3, "Unbound file references or unconfirmed service.");
        Check(AppFileRecipient.ReferenceFor(generation, "different", signer) != first &&
            AppFileRecipient.ReferenceFor(generation, route.DeviceId, new string('b', 64)) != first,
            "Device and signer must each contribute to the route reference.");
        try { AppFileRecipient.Current([route, route], null); throw new Exception("Duplicate routes were accepted."); }
        catch (AppOperatorException e) when (e.Code == "invalid_file_catalog") { }
        static Task<ClassicFileTransferResult> NoDispatch(FileRecipientSelection _, string __, CancellationToken ___) =>
            throw new Exception("A stale reference or invalid command reached a file sender.");
        AppFileRecipient[] Current() => AppFileRecipient.Current([route with { RouteGeneration = Guid.NewGuid() }], room);
        foreach (object args in new object[] {
            new {device_ref=first,path="/unused",timeout_seconds=10},
            new {device_ref=first.ToUpperInvariant(),path="/unused",timeout_seconds=10},
            new {device_ref=first,path="/unused",timeout_seconds=0},
            new {device_ref=first,path="/unused",timeout_seconds=3601},
            new {device_ref=first,path="/unused",timeout_seconds=10,approval="allow"}})
        {
            try
            {
                await AppFileOperator.ExecuteAsync(Command(AppFileOperator.Send, args), Current, NoDispatch, CancellationToken.None);
                throw new Exception("Unexpected confirmation.");
            }
            catch (AppOperatorException e) when (e.Code is "file_recipient_no_longer_current" or "invalid_parameters") { }
        }
        foreach (string path in new[] { "relative-file", AppContext.BaseDirectory })
        {
            try
            {
                await AppFileOperator.ExecuteAsync(Command(AppFileOperator.Send, new { device_ref = first, path, timeout_seconds = 5 }),
                    () => catalog, NoDispatch, CancellationToken.None);
                throw new Exception("The file operator accepted a directory or a relative path.");
            }
            catch (AppOperatorException e) when (e.Code == "invalid_file_source") { }
        }
        var listing = await AppFileOperator.ExecuteAsync(Command(AppFileOperator.List, new { }), () => catalog, NoDispatch, CancellationToken.None);
        string result = listing.ToJsonString();
        Check(!result.Contains(signer) && !result.Contains(generation.ToString()) && !result.Contains(room.Owner.OwnerId.ToString()) &&
            listing["recipients"]!.AsArray().All(n => n!.AsObject().Count == 3), "The file list published session internals.");
    }

    private static async Task OperatorReceiptAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var peer = await LanProductControlSessionTests.Fixture.Connect();
        var token = peer.Token;
        await peer.Admit(peerFilePort: checked((ushort)((IPEndPoint)listener.LocalEndpoint).Port), extensions: true);
        string name = "file-" + Guid.NewGuid().ToString("N");
        var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "app-file-" + Guid.NewGuid().ToString("N")));
        try
        {
            var source = Path.Combine(folder.FullName, "selected.bin");
            var bytes = RandomNumberGenerator.GetBytes(196731);
            await File.WriteAllBytesAsync(source, bytes, token);
            var destination = Directory.CreateDirectory(Path.Combine(folder.FullName, "received")).FullName;
            var failures = new List<Exception>();
            AppFileRecipient[] Current() => AppFileRecipient.Current(
                [peer.Session.CurrentFileRecipient() ?? throw new Exception("Missing approved route.")], null);
            Task<ClassicFileTransferResult> Send(FileRecipientSelection selected, string file, CancellationToken ct) =>
                ClassicFileTransferSender.SendToRecipientAsync(peer.Session, ((FileRecipientSelection.Connected)selected).Recipient,
                    Guid.NewGuid().ToString("D"), file, null, ct);
            await using var server = new AppOperatorServer((command, ct) => AppFileOperator.ExecuteAsync(command, Current, Send, ct),
                failures.Add, name);
            async Task<JsonObject> Call(AppOperatorRequest request)
            {
                using var pipe = await ConnectCurrentUserAsync(name, token);
                await pipe.WriteAsync(Frame(request), token);
                var reply = JsonNode.Parse(await AppOperatorServer.ReadMessageAsync(pipe, token))!.AsObject();
                Check(reply["id"]!.GetValue<string>() == request.Id && reply["protocol"]!.GetValue<string>() == AppOperatorServer.Protocol &&
                    reply["success"]!.GetValue<bool>(), "The live operator request was not confirmed. " + reply["error"]?["code"]?.GetValue<string>());
                return reply["result"]!.AsObject();
            }
            var catalog = await Call(Command(AppFileOperator.List, new { }));
            var selected = catalog["recipients"]![0]!["device_ref"]!.GetValue<string>();
            var sending = Call(Command(AppFileOperator.Send, new { device_ref = selected, path = source, timeout_seconds = 8 }));
            var accepting = listener.AcceptTcpClientAsync(token).AsTask();
            if (await Task.WhenAny(accepting, sending) == sending)
            {
                await sending;
                throw new Exception("Command completed without a receiver.");
            }
            using var client = await accepting;
            var stream = client.GetStream();
            var frame = await ClassicFileTransferFrames.ReadAsync(stream, token);
            Check(frame.Type == ClassicFileFrameType.Metadata, "Missing metadata.");
            var metadata = ClassicFileTransferWire.Decode<ClassicFileMetadata>(frame.Payload);
            var key = ClassicFileTransferWire.DeriveTransferKey(peer.Keys, metadata.TransferId);
            try
            {
                ClassicFileTransferWire.Verify(metadata, key);
                Check(metadata.ApprovalProtocol == ClassicFileTransferWire.ApprovalProtocol && !sending.IsCompleted,
                    "File command did not wait for the receiver's decision.");
                var saved = await ClassicFileTransferReceiver.ReceiveAsync(stream, metadata, key, destination, null, token);
                var actual = await sending;
                var proof = actual["delivery"]!;
                Check(actual["device_ref"]!.GetValue<string>() == selected && actual["receipt_verified"]!.GetValue<bool>() &&
                    proof["transfer_id"]!.GetValue<string>() == metadata.TransferId && proof["bytes"]!.GetValue<long>() == bytes.Length &&
                    proof["sha256"]!.GetValue<string>() == Convert.ToHexStringLower(SHA256.HashData(bytes)) &&
                    (await File.ReadAllBytesAsync(saved.SavedPath!, token)).SequenceEqual(bytes) && failures.Count == 0 && peer.Session.IsReady,
                    "The receiving file or confirmed command result did not match this transfer.");
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        finally { folder.Delete(true); }
    }

    private static async Task FileCommandDisconnectedAsync()
    {
        var active = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var name = "fc-" + Guid.NewGuid().ToString("N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        await using var server = new AppOperatorServer(async (request, ct) =>
        {
            if (request.Method == AppFileOperator.List)
                return await AppFileOperator.ExecuteAsync(request, () => [], (_, _, _) =>
                    throw new InvalidOperationException("Listing receivers cannot transmit a file."), ct);
            active.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { if (ct.IsCancellationRequested) retired.SetResult(); }
            throw new Exception("A disconnected file operation survived cancellation.");
        }, error => { if (error is not IOException) throw new Exception("Unexpected pipe error.", error); }, name);
        using (var client = await ConnectCurrentUserAsync(name, deadline.Token))
        {
            await client.WriteAsync(Frame(Command(AppFileOperator.Send, new { device_ref = "file-" + new string('f', 64), path = "/unused", timeout_seconds = 60 })), deadline.Token);
            await active.Task.WaitAsync(deadline.Token);
        }
        await retired.Task.WaitAsync(deadline.Token);
        using var next = await ConnectCurrentUserAsync(name, deadline.Token);
        var list = Command(AppFileOperator.List, new { });
        await next.WriteAsync(Frame(list), deadline.Token);
        var reply = JsonNode.Parse(await AppOperatorServer.ReadMessageAsync(next, deadline.Token))!.AsObject();
        Check(reply["id"]!.GetValue<string>() == list.Id && reply["success"]!.GetValue<bool>() &&
            reply["result"]!["recipients"]!.AsArray().Count == 0, "The retired client blocked the next command.");
    }
}
