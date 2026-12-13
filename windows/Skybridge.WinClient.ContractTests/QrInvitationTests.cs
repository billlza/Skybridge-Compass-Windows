using System.Net;
using System.Text;
using System.Text.Json;
using QRCoder;
using Skybridge.WinClient.Services;
using UrlCodec = System.Buffers.Text.Base64Url;

internal static class QrInvitationTests
{
    internal static IReadOnlyList<(string Name, Func<Task> Run)> Cases { get; } =
    [
        ("QR launch uses the signed-in session owner", LiveDispatch),
        ("QR v8 binds exact authority, identity and expiry without exposing credentials", Codec),
        ("QR image and camera pixels decode one invitation with cancellation and size checks", Pixels),
        ("QR room registration and redemption validate the returned peer before any socket", Admission)
    ];

    private const string Origin = "https://signal.example";
    private const string Room = "qr-contract-room_01";
    private const string Bootstrap = "qr-display-test-only";
    private const string Device = "qr-identity-windows-01";
    private const string Label = "工作室 · Lab 📷";
    private static readonly CurrentPathProtocolIdentityBinding Binding =
        new(Device, CurrentPathProtocolSigningAlgorithm.MLDsa65, new byte[1952]);
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string Encode(long now) => CurrentPathQrInvitation.Encode(
        Room, Bootstrap, Origin, Binding, Label, "10.0.22621", now + 300000, now);

    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    private static void Refuse(Action action)
    {
        try { action(); }
        catch (InvalidDataException e)
        {
            Require(!e.Message.Contains(Bootstrap, StringComparison.Ordinal), "QR diagnostics contain input bytes.");
            return;
        }
        throw new InvalidOperationException("The QR decoder accepted an invalid invitation.");
    }

    private static Task Codec()
    {
        var now = Now;
        var link = Encode(now);
        var k = CurrentPathQrInvitation.Parse(link, Origin, now + 299999);
        Require(link.Length <= 1800 && k.SessionId == Room && k.Bootstrap == Bootstrap &&
            k.Name == Label && k.Fingerprint == Binding.ProtocolPublicKeyFingerprint && k.DeviceId == Device,
            "The version-eight wire fields changed.");
        Require(!k.ToString().Contains(Bootstrap) &&
            !new CrossNetworkConnectionRequest(CrossNetworkConnectionAction.ScanQrCode, link, "", "").ToString().Contains(link),
            "An invitation escaped in diagnostic text.");
        string json = Encoding.UTF8.GetString(UrlCodec.DecodeFromChars(link.AsSpan(CurrentPathQrInvitation.Prefix.Length)));
        static string Wrap(string text) => CurrentPathQrInvitation.Prefix + UrlCodec.EncodeToString(Encoding.UTF8.GetBytes(text));
        void Reject(string candidate) => Refuse(() => CurrentPathQrInvitation.Parse(candidate, Origin, now));
        Refuse(() => CurrentPathQrInvitation.Parse(link, Origin, k.ExpiresMs));
        Refuse(() => CurrentPathQrInvitation.Parse(link, "https://other.example", now));
        foreach (string bad in new[]
        {
            link + "=", link + " ", "skybridge://connect?data=" + link, "https://other.example",
            CurrentPathQrInvitation.Prefix + new string('a', 2049), CurrentPathQrInvitation.Prefix + "!",
            Wrap("{}"), Wrap(json[..^1] + ",\"v\":8}"), Wrap(json[..^1] + ",\"unexpected\":1}"),
            Wrap(json.Replace("\"v\":8", "\"v\":7")), Wrap(json.Replace("\"s\":", "\"S\":")),
            Wrap(json.Replace(Room, "room/other")), Wrap(json.Replace(Origin, "https://other.example")),
            Wrap(json.Replace(Bootstrap, "")), Wrap(json.Replace(Bootstrap, "line\\nbreak")),
            Wrap(json.Replace("ML-DSA-65", "Ed25519")), Wrap(json.Replace(Device, "alias")),
            Wrap(json.Replace(Binding.ProtocolPublicKeyFingerprint, "abc")),
            Wrap(json.Replace("\"" + Bootstrap + "\"", "null")),
            Wrap(json.Replace(k.ExpiresMs.ToString(), (now + 86400001L).ToString()))
        }) Reject(bad);
        return Task.CompletedTask;
    }

    // Decode the real QRCoder symbol, including finder patterns and quiet zones.
    private static (byte[] Bytes, int Side) Picture(string text, int scale)
    {
        using var code = QRCodeGenerator.GenerateQrCode(text, QRCodeGenerator.ECCLevel.M);
        int side = scale * code.ModuleMatrix.Count;
        var image = new byte[checked(side * side * 4)];
        for (int y = 0; y < side; y++)
        for (int x = 0; x < side; x++)
        {
            int pos = (y * side + x) * 4;
            byte level = code.ModuleMatrix[y / scale][x / scale] ? (byte)0 : (byte)255;
            image[pos] = image[pos + 1] = image[pos + 2] = level;
            image[pos + 3] = 255;
        }
        return (image, side);
    }

    private static Task Pixels()
    {
        var link = Encode(Now);
        var (image, side) = Picture(link, 5);
        string? Read(byte[] pixels, int w, int h) => QrFrameReader.Read(pixels, w, h, default);
        Require(Read(image, side, side) == link, "The QR bitmap did not round-trip.");
        Refuse(() => Read(image, side, side - 1));
        Refuse(() => Read(image, int.MaxValue, 4));
        var (foreign, size) = Picture("https://other.example", 6);
        Refuse(() => Read(foreign, size, size));
        var (second, other) = Picture(Encode(Now + 1000), 5);
        Require(other == side, "Unexpected second QR dimensions.");
        var pair = new byte[image.Length * 2];
        for (int row = 0; row < side; row++)
        {
            Array.Copy(image, row * side * 4, pair, row * side * 8, side * 4);
            Array.Copy(second, row * side * 4, pair, row * side * 8 + side * 4, side * 4);
        }
        Refuse(() => Read(pair, side * 2, side));
        Require(Read(new byte[64 * 64 * 4], 64, 64) is null, "A blank frame cannot be an invitation.");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try { QrFrameReader.Read(image, side, side, stop.Token); }
        catch (OperationCanceledException e) when (e.CancellationToken == stop.Token) { return Task.CompletedTask; }
        throw new InvalidOperationException("The QR decoder ignored cancellation.");
    }

    private static async Task Admission()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var service = new RoomExchange();
        using var http = new HttpClient(service);
        var api = new CurrentPathSignalServerClient(http, new(Origin, apiKey: ""));
        var lease = await api.RegisterQrAsync("admit-host", Binding, Label, deadline.Token);
        var invite = CurrentPathQrInvitation.Parse(lease.Link!, Origin, Now);
        Require(lease.ExpiresIn == 300 && lease.Code is null && invite.Bootstrap == Bootstrap &&
            !lease.ToString().Contains(lease.Link!) && lease.SessionToken == "private-host", "Incorrect hosted QR lease.");
        var peer = await api.RedeemQrAsync("admit-reader", invite, deadline.Token);
        Require(peer.SessionId == Room && peer.InitiatorDeviceId == Device && peer.InitiatorDeviceName == Label &&
            peer.SessionToken == "private-reader" && peer.InitiatorProtocolPublicKeyFingerprint == invite.Fingerprint,
            "The admitted peer binding was lost.");
        foreach (string mismatch in new[] { "sessionId", "initiatorDeviceId", "initiatorProtocolSigningAlgorithm",
            "initiatorProtocolPublicKeyFingerprint", "signalingServerOrigin", "expiresIn", "wsPath", "sessionToken", "duplicate" })
        {
            service.Change = mismatch;
            try { await api.RedeemQrAsync("admit-reader", invite, deadline.Token); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("Accepted a different room field: " + mismatch);
        }
        service.Change = "qrBootstrapToken";
        try { await api.RegisterQrAsync("admit-host", Binding, Label, deadline.Token); }
        catch (InvalidDataException)
        {
            Require(service.Requests == 12, "Expected a single attempt per operation.");
            return;
        }
        throw new InvalidOperationException("The QR exposed the host session credential.");
    }

    private sealed class RoomExchange : HttpMessageHandler
    {
        internal int Requests;
        internal string? Change;
        private readonly HashSet<string> _requests = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            var uri = request.RequestUri!;
            var hosting = uri.AbsolutePath == "/api/webrtc/register-session";
            Require(request.Method == HttpMethod.Post && uri.GetLeftPart(UriPartial.Authority) == Origin &&
                (hosting || uri.AbsolutePath == "/api/webrtc/redeem-session") && uri.Query.Length == 0 &&
                request.Headers.Authorization is null && request.Headers.GetValues("X-SkyBridge-Admission").Single() ==
                (hosting ? "admit-host" : "admit-reader") && _requests.Add(request.Headers.GetValues("Idempotency-Key").Single()),
                "Incorrect QR action or credential scope.");
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = document.RootElement;
            Require(hosting ? body.EnumerateObject().Count() == 1 && body.GetProperty("ttlSeconds").GetInt32() == 300 :
                body.EnumerateObject().Count() == 2 && body.GetProperty("sessionId").GetString() == Room &&
                body.GetProperty("qrBootstrapToken").GetString() == Bootstrap, "Unexpected QR exchange.");
            var values = new Dictionary<string, object>
            {
                ["sessionId"] = Room, ["sessionToken"] = hosting ? "private-host" : "private-reader",
                ["expiresIn"] = 600, ["turnAdmissionToken"] = "private-turn",
                ["signalingServerOrigin"] = Origin, ["wsPath"] = "/ws"
            };
            if (hosting) values["qrBootstrapToken"] = Bootstrap;
            else
            {
                values["initiatorDeviceId"] = Device;
                values["initiatorProtocolSigningAlgorithm"] = "ML-DSA-65";
                values["initiatorProtocolPublicKeyFingerprint"] = Binding.ProtocolPublicKeyFingerprint;
            }
            if (Change is { } key) values[key] = key switch
            {
                "qrBootstrapToken" => "private-host",
                "expiresIn" => 0,
                "signalingServerOrigin" => "https://other.example",
                "wsPath" => "https://other.example/api",
                "sessionToken" => "",
                _ => "different"
            };
            string result = JsonSerializer.Serialize(values);
            if (Change == "duplicate") result = result[..^1] + ",\"sessionId\":\"" + Room + "\"}";
            return new(HttpStatusCode.OK) { Content = new StringContent(result, Encoding.UTF8, "application/json") };
        }
    }

    internal static async Task LiveDispatch()
    {
        var observed = new List<CrossNetworkConnectionAction>();
        var client = new CrossNetworkConnectionClient(request =>
        {
            observed.Add(request.Action);
            return Task.FromResult(new CrossNetworkConnectionSnapshot(DateTimeOffset.UtcNow, "Dispatched", null, []));
        });
        foreach (var which in new[] { CrossNetworkConnectionAction.GenerateQrCode, CrossNetworkConnectionAction.ScanQrCode })
        {
            var snapshot = await client.BuildReadOnlySnapshotAsync(new(which, "scanner-input", "", ""));
            if (observed.LastOrDefault() != which || snapshot.Status != "Dispatched" || snapshot.GeneratedQrCodePayload != null)
                throw new InvalidOperationException("The signed-in QR action stopped at a local preview.");
        }
        if (observed.Count != 2) throw new InvalidOperationException("QR action dispatch was not single-shot.");
    }
}
