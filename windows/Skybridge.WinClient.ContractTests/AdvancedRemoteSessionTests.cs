using System.Net;
using System.Net.Sockets;
using Skybridge.WinClient.Services;

internal static class AdvancedRemoteSessionTests
{
    internal static IReadOnlyList<(string Name, Func<Task> Run)> Cases { get; } =
    [
        ("desktop history keeps display fields only and removes the selected closed session", RecentSessions),
        ("plaintext consent covers only the exact confirmed protocol, address and port", Consent),
        ("manual desktop targets reject injected settings and enforce RDP server authentication", Endpoint),
        ("desktop camera and SSH policies reject invalid inputs before opening a connection", Refuse),
        ("measured picture intervals exclude the startup frame and reject inconsistent counters", Measurements),
        ("native VNC renders a full-sized frame and transmits live pointer and keyboard input", Rfb),
        ("closing an unresponsive native remote session cancels the pending handshake", Cancel)
    ];

    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    private static Task RecentSessions()
    {
        var history = new ManualDesktopHistory();
        var live = new RemoteDesktopSessionItem("Office", "Connected", "RTSPS", "H.264", "live-only detail")
        {
            SessionId = Guid.NewGuid()
        };
        var closed = DateTimeOffset.UtcNow;
        history.Record(live, closed, "Ended");
        history.Record(live, closed.AddMinutes(1), "Ended");
        var saved = history.Snapshot().Single();
        Require(saved.ClosedAt == closed && saved.State == "Ended" && saved.SessionId == live.SessionId &&
            saved.Detail != live.Detail && live.ClosedAt is null, "History lost its close time, retained live details or mutated the source.");
        var second = live with { SessionId = Guid.NewGuid() };
        history.Record(second, closed.AddMinutes(2), "Ended");
        Require(history.Snapshot().First().SessionId == second.SessionId, "Most recent session must appear first.");
        Require(history.Remove(live.SessionId) && !history.Remove(live.SessionId) && history.Contains(second.SessionId),
            "Removal did not follow the exact session.");
        foreach (var query in new[] { "", " offiCE  ", "sps", "H.264" })
            Require(ManualDesktopHistory.Matches(query, live.TargetName, live.Transport, live.Quality), "Search missed a display field.");
        Require(!ManualDesktopHistory.Matches(live.Detail, live.TargetName, live.Transport, live.Quality), "Search matched a private field.");
        foreach (var invalid in new[] { saved, live with { SessionId = Guid.Empty } })
        {
            try { history.Record(invalid, closed, "Ended"); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException("An unverified or retired row became a new session.");
        }
        for (var i = 0; i < 32; i++)
            history.Record(live with { SessionId = Guid.NewGuid() }, closed.AddHours(i + 1), "Ended");
        Require(history.Snapshot().Count == 32 && !history.Contains(second.SessionId), "History retained more entries than its limit.");
        history.Clear();
        Require(history.Snapshot().Count == 0, "History survived account cleanup.");
        return Task.CompletedTask;
    }

    private static Task Consent()
    {
        var viewer = new AdvancedEndpointConsent(AdvancedProtocol.Vnc, "host.local", "5900");
        Require(viewer.Matches(AdvancedProtocol.Vnc, "host.local", "5900"), "Confirmed VNC target lost.");
        Require(!viewer.Matches(AdvancedProtocol.Vnc, "host.local", "5901") &&
            !viewer.Matches(AdvancedProtocol.Vnc, "other.local", "5900") &&
            !viewer.Matches(AdvancedProtocol.Ssh, "host.local", "5900"), "Changed target inherited VNC consent.");
        const string source = "RTSP://192.168.1.20/live";
        var camera = new AdvancedEndpointConsent(AdvancedProtocol.Camera, source, "");
        Require(camera.Matches(AdvancedProtocol.Camera, source, "") &&
            !camera.Matches(AdvancedProtocol.Camera, source + "/other", "") &&
            !camera.Matches(AdvancedProtocol.Camera, "rtsp://192.168.1.21/live", "") &&
            !AdvancedEndpointConsent.Required(AdvancedProtocol.Camera, "rtsps://192.168.1.20/live"), "RTSP consent crossed endpoints.");
        return Task.CompletedTask;
    }

    private static Task Endpoint()
    {
        var settings = AdvancedTarget.RdpSettings("workstation.local", 3389, @"lab\operator");
        Require(settings.Contains("authentication level:i:1\r\n", StringComparison.Ordinal)
            && settings.Contains("prompt for credentials:i:1\r\n", StringComparison.Ordinal)
            && settings.Contains("redirectclipboard:i:0\r\n", StringComparison.Ordinal)
            && !settings.Contains("password", StringComparison.OrdinalIgnoreCase), "Unprotected RDP settings.");
        Require(AdvancedTarget.RdpSettings("::1", 3390, "reader").StartsWith("full address:s:[::1]:3390\r\n", StringComparison.Ordinal), "IPv6 port lost.");
        foreach (var value in new[] { "user@host", "-arg", "host:444", "127.1", "a\r\nredirectdrives:i:1", "host/app" })
        {
            try { AdvancedTarget.RdpSettings(value, 3389, "user"); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("Invalid host was accepted.");
        }
        Require(AdvancedTarget.HostKeyId("EXAMPLE.local", 22) == AdvancedTarget.HostKeyId("example.local", 22) &&
            AdvancedTarget.HostKeyId("EXAMPLE.local", 22) != AdvancedTarget.HostKeyId("example.local", 2222),
            "SSH key scope is not stable.");
        return Task.CompletedTask;
    }

    private static Task Refuse()
    {
        static void Rejected(AdvancedProtocol protocol, string address, ushort port, string user, string password, bool allow, string? pin)
        {
            try { using var test = new AdvancedRemoteSession(protocol, address, port, user, password, allow, pin); }
            catch (IOException e) when (e is not FileNotFoundException and not DirectoryNotFoundException)
            {
                Require(!e.Message.Contains("fixture", StringComparison.Ordinal), "Remote credentials entered diagnostics.");
                return;
            }
            throw new InvalidOperationException("Invalid remote request was accepted.");
        }
        Rejected(AdvancedProtocol.Camera, "rtsp://192.168.0.10/preview", 0, "", "", false, null);
        Rejected(AdvancedProtocol.Camera, "rtsps://host.example/preview", 0, "", "", false, null);
        Rejected(AdvancedProtocol.Camera, "rtsps://user:fixture@192.168.0.2/", 0, "", "", false, null);
        Rejected(AdvancedProtocol.Camera, "rtsps://192.168.0.2/", 0, "", "fixture", false, null);
        Rejected(AdvancedProtocol.Ssh, "localhost", 22, "user", "fixture", false, "invalid");
        Rejected(AdvancedProtocol.Vnc, "localhost", 5900, "", "", false, null);
        return Task.CompletedTask;
    }

    private static Task Measurements()
    {
        Require(System.Runtime.InteropServices.Marshal.SizeOf<RemotePictureStats>() == 32 &&
            default(RemotePictureStats).Validated() is null, "Native measurement layout or missing sample.");
        var measured = new RemotePictureStats(75000, 600000, 3, 9000).Validated() ??
            throw new InvalidDataException("Missing picture sample.");
        Require(measured.Mbps == 1 && measured.FrameMilliseconds == 200 && measured.DecodeMilliseconds == 3,
            "Frame timing and compressed payload rates use different observation windows.");
        foreach (var sample in new[] {
            new RemotePictureStats(24, 0, 1, 0), new RemotePictureStats(0, 1, 1, 0),
            new RemotePictureStats(1, 1, 0, 0), new RemotePictureStats(64UL * 1024 * 1024 + 1, 1, 1, 0) })
        {
            try { _ = sample.Validated(); }
            catch (InvalidDataException) { continue; }
            throw new Exception("Invalid picture sample accepted.");
        }
        return Task.CompletedTask;
    }

    private static async Task Rfb()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new AdvancedRemoteSession(AdvancedProtocol.Vnc, "127.0.0.1", checked((ushort)((IPEndPoint)listener.LocalEndpoint).Port), "", "", true, null);
        using var tcp = await listener.AcceptTcpClientAsync(token);
        var wire = tcp.GetStream();
        await wire.WriteAsync("RFB 003.008\n"u8.ToArray(), token);
        var version = new byte[12];
        await wire.ReadExactlyAsync(version, token);
        Require(version.AsSpan().SequenceEqual("RFB 003.008\n"u8), "RFB version mismatch.");
        await wire.WriteAsync(new byte[] { 1, 1 }, token);
        byte[] answer = new byte[1];
        await wire.ReadExactlyAsync(answer, token);
        Require(answer[0] == 1, "Unexpected RFB security selection.");
        await wire.WriteAsync(new byte[4], token);
        await wire.ReadExactlyAsync(answer, token);
        Require(answer[0] == 1, "Exclusive RFB session requested.");
        await wire.WriteAsync(new byte[] { 1, 0, 0, 128 }, token);
        await wire.WriteAsync(new byte[20], token);
        var setup = new byte[50];
        await wire.ReadExactlyAsync(setup, token);
        Require(setup[40] == 3 && setup[41] == 0, "Full first frame not requested.");
        await wire.WriteAsync(new byte[] { 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 128, 0, 0, 0, 0 }, token);
        var picture = new byte[256 * 128 * 4];
        picture[0] = 81;
        picture[^4] = 52;
        await wire.WriteAsync(picture, token);
        Require((await client.NextAsync().WaitAsync(token)).Kind == "active", "Missing ready state.");
        var frame = await client.NextAsync().WaitAsync(token);
        Require(frame.Kind == "picture" && frame.Width == 256 && frame.Height == 128 &&
            frame.Pixels.Length == picture.Length && frame.Pixels.Span[0] == 81 &&
            frame.Pixels.Span[^4] == 52 && frame.Pixels.Span[^1] == 255, "Missing pixels after display buffer growth.");
        Require(frame.Stats == null, "First frame invented a measurement.");
        client.Pointer(235, 67, 1);
        client.Key(true, 97);
        byte[] input = new byte[24];
        await wire.ReadExactlyAsync(input, token);
        Require(input.AsSpan(10).SequenceEqual(new byte[] { 5, 1, 0, 235, 0, 67, 4, 1, 0, 0, 0, 0, 0, 97 }), "Incorrect wire input.");
        // Copy the last pixel to (0,0) without sending a new full framebuffer.
        await wire.WriteAsync(new byte[] { 0,0,0,1, 0,0,0,0,0,1,0,1, 0,0,0,1, 0,255,0,127 }, token);
        var next = await client.NextAsync().WaitAsync(token);
        Require(next.Pixels.Span[0] == 52 && next.Stats is { } timing && timing.Updates == 1 &&
            timing.PayloadBytes == 4 && timing.Mbps > 0 && timing.FrameMilliseconds > 0 && timing.DecodeUs == 0 &&
            Math.Abs(timing.Mbps * timing.FrameMilliseconds * 1000 - 32) < 1e-7,
            "RFB statistics did not follow the actual four-byte CopyRect payload.");
        client.Stop();
        var end = await client.NextAsync().WaitAsync(token);
        Require(end.Kind == "ended" && end.Error is null && end.Stats is null, "RFB teardown failed.");
    }

    private static async Task Cancel()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new AdvancedRemoteSession(AdvancedProtocol.Vnc, "127.0.0.1", checked((ushort)((IPEndPoint)listener.LocalEndpoint).Port), "", "", true, null);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        var waiting = client.NextAsync();
        client.Stop();
        Require(await waiting.WaitAsync(timeout.Token) is { Kind: "ended", Error: null }, "Handshake cancellation did not stop.");
        Require(await peer.GetStream().ReadAsync(new byte[1], timeout.Token) == 0, "VNC socket was retained.");
    }
}
