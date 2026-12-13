using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Skybridge.WinClient.Services;

internal static class SignalingContinuityTests
{
    private const string Room = "independent-test-room";
    private const string Local = "local-test-device";

    internal static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        await Check(null, "", null, deadline.Token, approved: false);
        await Check(null, "", null, deadline.Token);
        await Check(WebSocketCloseStatus.PolicyViolation, "", CurrentPathSignalingFailureClass.AuthBindRejected, deadline.Token);
        await Check(WebSocketCloseStatus.NormalClosure, "complete", CurrentPathSignalingFailureClass.TransientServer, deadline.Token);
        await Check(WebSocketCloseStatus.PolicyViolation, "access forbidden", CurrentPathSignalingFailureClass.AuthBindRejected, deadline.Token);
        await Check(WebSocketCloseStatus.NormalClosure, "session mismatch", CurrentPathSignalingFailureClass.InvalidShardOrSessionMismatch, deadline.Token);
        await Check(WebSocketCloseStatus.ProtocolError, "bad envelope", CurrentPathSignalingFailureClass.ProtocolViolation, deadline.Token);
        await Check(WebSocketCloseStatus.NormalClosure, "token expired", CurrentPathSignalingFailureClass.TokenExpired, deadline.Token);
    }

    private static async Task Check(WebSocketCloseStatus? code, string reason, CurrentPathSignalingFailureClass? expected, CancellationToken token, bool approved = true)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var origin = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Serve(listener, close.Task, code, reason, stop.Token);
        try
        {
            await using var socket = new CurrentPathWebSocketSignalingClient(new(origin, "/ws", Room, "local-test", Local));
            var events = new List<CurrentPathSignalingLifecycleEvent>();
            socket.LifecycleChanged += events.Add;
            await socket.ConnectAndBindAsync(token);
            await using var route = new CurrentPathWebSocketSignalingClient.BoundPeer(socket, Room, Local, "second-test-device");
            var lifetime = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var watch = route.WatchAsync(lifetime.Task, token, pairingApproved: approved);
            close.SetResult();
            try
            {
                var result = await watch.WaitAsync(token);
                if (!approved || expected is not null || result != CurrentPathWebSocketSignalingClient.WatchResult.Unavailable)
                    throw new InvalidDataException($"A {code} signaling close was treated as an ordinary interruption.");
                if (socket.IsBound || events[^1].FailureClass != CurrentPathSignalingFailureClass.TransientNetwork ||
                    await route.LeaveAsync(() => true) != CurrentPathWebSocketSignalingClient.Departure.Unavailable)
                    throw new InvalidDataException("An interrupted binding was reused for a later departure.");
            }
            catch (WebSocketException error) when (!approved && error.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
            {
                if (lifetime.Task.IsCompleted) throw new InvalidDataException("The test interrupted the wrong lifetime.");
            }
            catch (CurrentPathWebSocketSignalingException error) when (expected is not null)
            {
                if (error.FailureClass != expected || events[^1].FailureClass != expected || socket.IsBound ||
                    (reason.Length > 0 && (error.Message.Contains(reason, StringComparison.Ordinal) ||
                    events[^1].ErrorDescription?.Contains(reason, StringComparison.Ordinal) == true)))
                    throw new InvalidDataException("The signaling close lost its class or disclosed server text.", error);
            }
        }
        finally
        {
            if (!close.Task.IsCompleted) stop.Cancel();
            try { await server.WaitAsync(token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !token.IsCancellationRequested)
            {
                Console.WriteLine("Loopback signaling fixture cancelled before the closing frame.");
            }
        }
    }

    private static async Task Serve(TcpListener listener, Task end, WebSocketCloseStatus? code, string reason, CancellationToken token)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
        const string prefix = "Sec-WebSocket-Key:";
        string? challenge = null;
        for (int remaining = 8192; ; )
        {
            var line = await reader.ReadLineAsync(token) ?? throw new EndOfStreamException();
            remaining -= line.Length + 2;
            if (remaining < 0) throw new InvalidDataException("Unexpected loopback request size.");
            if (line.Length == 0) break;
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) challenge = line[prefix.Length..].Trim();
        }
        if (challenge is null || Convert.FromBase64String(challenge).Length != 16)
            throw new InvalidDataException("Missing WebSocket upgrade challenge.");
        // RFC 6455 requires SHA-1 for the HTTP Upgrade response.
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(challenge + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), token);
        using var peer = WebSocket.CreateFromStream(stream, true, null, Timeout.InfiniteTimeSpan);
        var frame = JsonSerializer.SerializeToUtf8Bytes(new { type = "bound", sessionId = Room, role = "initiator", clientId = "wire-test" });
        await peer.SendAsync(frame.AsMemory(), WebSocketMessageType.Text, true, token);
        await end.WaitAsync(token);
        if (code.HasValue) await peer.CloseOutputAsync(code.Value, reason, token);
    }
}
