using System.Diagnostics;
using SIPSorcery.Net;
using System.Globalization;
using System.Security.Cryptography;
using Skybridge.WinClient.Services;

internal static class NativeWebRtcFileSessionValidation
{
    internal static async Task RunAsync(string helper)
    {
        if (!File.Exists(helper)) throw new FileNotFoundException("The built product WebRTC helper is required.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("skybridge-webrtc-test-").FullName;
        try
        {
            await VerifyFirstPacketAtOpen(helper, root, token);
            await WithHelpers("files", WindowsWebRtcFileSessionTests.TransferOverHelpers, token);
            using var interrupted = new CancellationTokenSource(TimeSpan.FromSeconds(65));
            await WithHelpers("loss", WindowsWebRtcFileSessionTests.TransferWithLossOverHelpers, interrupted.Token);
            Console.WriteLine("PASS independent DTLS/SCTP helpers repeated one chunk after a lost ACK and verified both saved files");
            using var desktop = new CancellationTokenSource(TimeSpan.FromSeconds(50));
            await WithHelpers("desktop", WindowsWebRtcFileSessionTests.DesktopOverHelpers, desktop.Token);
        }
        finally { Directory.Delete(root, true); }

        async Task WithHelpers(string label, Func<IWebRtcProductControlPlane, IWebRtcProductControlPlane, Task> exercise,
            CancellationToken operation)
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, label)).FullName;
            var offer = Path.Combine(folder, "offer.json"); var answer = Path.Combine(folder, "answer.json");
            await using var left = Start(helper, "offer", offer, answer, folder);
            await using var right = Start(helper, "answer", offer, answer, folder);
            var ports = await Task.WhenAll(left.ReadPortAsync(operation), right.ReadPortAsync(operation));
            RequireWireCandidates(offer, "offer");
            RequireWireCandidates(answer, "answer");
            await using var a = new WebRtcProductControlPlaneClient(ports[0], ipcAuthToken: left.IpcSecret);
            await using var b = new WebRtcProductControlPlaneClient(ports[1], ipcAuthToken: right.IpcSecret);
            await Task.WhenAll(a.StartAsync(operation), b.StartAsync(operation));
            operation.ThrowIfCancellationRequested();
            // Each exchange enforces its own deadline and joins all consumers
            // before the two authenticated helper clients are released.
            await exercise(a, b);
            operation.ThrowIfCancellationRequested();
        }
    }

    // A native peer sends one ordered SCTP message in its data-channel-open callback.
    // Do not wait for either the answer helper's late-ICE loop or its local IPC listener.
    private static async Task VerifyFirstPacketAtOpen(string helper, string root, CancellationToken token)
    {
        string offer = Path.Combine(root, "early-offer.json"), answer = Path.Combine(root, "early-answer.json");
        await using var receiver = Start(helper, "answer", offer, answer, root);
        using var sender = new RTCPeerConnection(new RTCConfiguration { X_ICEIncludeAllInterfaceAddresses = true });
        var dc = await sender.createDataChannel("skybridge");
        var packet = "first ordered application packet"u8.ToArray();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dc.onopen += () =>
        {
            try { dc.send(packet); sent.TrySetResult(); }
            catch (Exception error) { sent.TrySetException(error); }
        };
        var candidates = new System.Collections.Concurrent.ConcurrentQueue<WebRtcSignalDocument.SignalCandidate>();
        sender.onicecandidate += c =>
        {
            if (c != null) candidates.Enqueue(new() { Candidate = $"candidate:{c}", SdpMid = c.sdpMid,
                SdpMLineIndex = c.sdpMLineIndex, UsernameFragment = c.usernameFragment });
        };
        var gathered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sender.onicegatheringstatechange += state => { if (state == RTCIceGatheringState.complete) gathered.TrySetResult(); };
        var description = sender.createOffer(null);
        await sender.setLocalDescription(description);
        if (sender.iceGatheringState != RTCIceGatheringState.complete) await gathered.Task.WaitAsync(token);
        WebRtcSignalDocument.Write(offer, "offer", description.sdp, candidates);
        while (!File.Exists(answer)) await Task.Delay(20, token);
        var reply = WebRtcSignalDocument.Read(answer, "answer");
        if (sender.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.answer, sdp = reply.Sdp }) != SetDescriptionResultEnum.OK)
            throw new InvalidDataException("Early-frame test peer rejected the real helper answer.");
        foreach (var c in reply.Candidates)
            sender.addIceCandidate(new RTCIceCandidateInit { candidate = c.Candidate, sdpMid = c.SdpMid,
                sdpMLineIndex = c.SdpMLineIndex, usernameFragment = c.UsernameFragment });
        await sent.Task.WaitAsync(token);
        int port = await receiver.ReadPortAsync(token);
        await using var client = new WebRtcProductControlPlaneClient(port, ipcAuthToken: receiver.IpcSecret);
        var first = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.MessageReceived += frame => first.TrySetResult(frame);
        await client.StartAsync(token);
        var actual = await first.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        if (!actual.AsSpan().SequenceEqual(packet)) throw new InvalidDataException("The first ordered SCTP frame was changed or lost.");
    }

    private static void RequireWireCandidates(string path, string role)
    {
        var document = WebRtcSignalDocument.Read(path, role);
        if (document.Candidates.Length == 0)
            throw new InvalidDataException($"The native {role} produced no trickle ICE candidate.");
        var mids = new List<string?>();
        foreach (string line in document.Sdp.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("m=", StringComparison.Ordinal)) mids.Add(null);
            if (line.StartsWith("a=mid:", StringComparison.Ordinal) && mids.Count != 0) mids[^1] = line[6..];
        }
        foreach (var candidate in document.Candidates)
        {
            int end = candidate.Candidate.IndexOf(' ');
            const string prefix = "candidate:";
            if (!candidate.Candidate.StartsWith(prefix, StringComparison.Ordinal) || end <= prefix.Length ||
                candidate.Candidate[prefix.Length..end].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('+' or '/')))
                throw new InvalidDataException($"The native {role} trickle message lacks the wire candidate attribute.");
            if (candidate.SdpMLineIndex >= mids.Count || mids[candidate.SdpMLineIndex] is not string mid ||
                (candidate.SdpMid is not null && candidate.SdpMid != mid))
                throw new InvalidDataException($"The native {role} trickle candidate is not bound to its declared media section.");
        }
    }

    private static Child Start(string path, string role, string offer, string answer, string root)
    {
        var options = new ProcessStartInfo(Path.GetFullPath(path)) {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = root, CreateNoWindow = true
        };
        foreach (string name in options.Environment.Keys.ToArray())
            if (!new[] { "PATH", "SystemRoot", "WINDIR", "TEMP", "TMP", "TMPDIR", "USERPROFILE", "HOME",
                    "LOCALAPPDATA", "APPDATA", "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64" }.Contains(name, StringComparer.OrdinalIgnoreCase))
                options.Environment.Remove(name);
        const string envName = "SKYBRIDGE_TEST_PROCESS_IPC_KEY";
        var key = RandomNumberGenerator.GetBytes(32);
        options.Environment[envName] = Convert.ToBase64String(key);
        const string relayEnvironment = "SKYBRIDGE_CURRENT_PATH_HELPER_ICE_CREDENTIALS";
        // Exercise both production URI shapes in the actual shipping helper. The fixture
        // is loopback-only; host candidates carry the independent two-process transfer.
        options.Environment[relayEnvironment] = """{"iceServers":[{"urls":["turn:127.0.0.1:9?transport=udp","turns:127.0.0.1:9?transport=tcp"],"username":"fixture","credential":"fixture"}]}""";
        foreach (var argument in new[] { "--mode", "product-control-" + role, "--ipc-port", "0",
            "--offer-out", offer, "--offer-in", offer, "--answer-out", answer, "--answer-in", answer,
            "--ice-include-all-interfaces", "true", "--use-session-turn", "true", "--ipc-auth-token-env", envName })
            options.ArgumentList.Add(argument);
        try { return new(Process.Start(options) ?? throw new IOException("Could not launch the built helper."), key); }
        catch { CryptographicOperations.ZeroMemory(key); throw; }
        finally { options.Environment.Remove(envName); options.Environment.Remove(relayEnvironment); }
    }

    private sealed class Child : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly byte[] _key;
        private readonly Task _errors;
        private Task? _stdout;
        internal Child(Process process, byte[] key)
        {
            _process = process; _key = key;
            _errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        }
        internal ReadOnlyMemory<byte> IpcSecret => _key;
        internal async Task<int> ReadPortAsync(CancellationToken token)
        {
            const string marker = "SKYBRIDGE_PRODUCT_CONTROL_PORT=";
            while (await _process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (!line.StartsWith(marker, StringComparison.Ordinal)) continue;
                if (!int.TryParse(line.AsSpan(marker.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
                    port is < 1 or > 65535) throw new InvalidDataException("Helper returned an invalid IPC port.");
                _stdout = _process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                return port;
            }
            throw new IOException("The helper exited before its secured IPC listener became ready.");
        }
        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_process.HasExited) _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync();
                await Task.WhenAll(_errors, _stdout ?? Task.CompletedTask);
            }
            finally { _process.Dispose(); CryptographicOperations.ZeroMemory(_key); }
        }
    }
}
