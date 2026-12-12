using System.Net;
using System.Net.Sockets;
using Skybridge.WinClient.Services;

internal static class TcpProductControlTransportTests
{
    internal static readonly (string Name, Func<Task> Run)[] Cases =
    [
        ("TCP frame admission runs after writer acquisition and refusal writes no prefix", QueuedAdmission),
        ("TCP cancellation while queued never invokes frame admission", QueuedCancellation),
        ("TCP policy cancellation is not misreported as a transport deadline", PolicyCancellation),
        ("TCP callback cancellation retains its cause when the writer deadline also expires", PolicyCancellationAtDeadline),
        ("TCP cannot admit a late prefix when the timeout callback is starved", IsolatedDeadline),
        ("TCP admitted frames still enforce nonempty and maximum lengths", PreparedFrameBounds)
    ];

    private static async Task IsolatedDeadline()
    {
        // Thread-pool size is a process-wide setting. Only change it inside
        // this one child, never in the application or the parent test suite.
        using var child = new System.Diagnostics.Process();
        var start = child.StartInfo;
        start.FileName = Environment.ProcessPath ?? throw new InvalidOperationException("Missing .NET process path.");
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(TcpProductControlTransportTests).Assembly.Location);
        start.ArgumentList.Add("--tcp-single-worker");
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        Require(child.Start(), "Cannot start the isolated sender.");
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            await child.WaitForExitAsync(timeout.Token);
            var text = await output;
            var diagnostic = await error;
            Require(child.ExitCode == 0 && text.Trim() == "Only marker 52 received." && diagnostic.Length == 0,
                "Late frame regression: " + diagnostic);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
                await child.WaitForExitAsync();
            }
        }
    }

    internal static async Task SingleWorkerDeadline()
    {
        ThreadPool.GetMinThreads(out _, out var minIo);
        ThreadPool.GetMaxThreads(out _, out var maxIo);
        Require(ThreadPool.SetMinThreads(1, minIo) && ThreadPool.SetMaxThreads(1, maxIo),
            "The test requires an isolated single worker.");
        await using var fixture = await Fixture.Connect(TimeSpan.FromMilliseconds(35));
        await Task.Run(async () =>
        {
            await Throws<TimeoutException>(() => fixture.Transport.SendAdmittedAsync(() =>
            {
                Thread.Sleep(150);
                return new byte[] { 99 };
            }, fixture.Token));
        });
        await fixture.Transport.SendAsync(new byte[] { 52 }, fixture.Token);
        Require((await fixture.Remote.ReadAsync(fixture.Token)).Span.SequenceEqual(new byte[] { 52 }),
            "Unexpected bytes before the next valid frame.");
        Console.WriteLine("Only marker 52 received.");
    }

    private static async Task QueuedAdmission()
    {
        await using var fixture = await Fixture.Connect();
        await using var held = new HeldWriter(fixture.Transport, fixture.Token, [11]);
        await held.Entered.WaitAsync(fixture.Token);
        var allowed = true; var calls = 0;
        var queued = fixture.Transport.SendAdmittedAsync(() =>
        {
            calls++;
            if (!allowed) throw new UnauthorizedAccessException("Fixture permission revoked while queued.");
            return new byte[] { 99 };
        }, fixture.Token);
        Require(!queued.IsCompleted && calls == 0, "Admission ran before acquiring the shared writer.");
        allowed = false; held.Release(); await held.Completion;
        await Throws<UnauthorizedAccessException>(() => queued);
        Require(calls == 1, "Admission was skipped or retried.");
        await fixture.Transport.SendAsync(new byte[] { 22 }, fixture.Token);
        Require((await fixture.Remote.ReadAsync(fixture.Token)).Span.SequenceEqual(new byte[] { 11 }) &&
            (await fixture.Remote.ReadAsync(fixture.Token)).Span.SequenceEqual(new byte[] { 22 }),
            "Refused admission wrote bytes or damaged the following frame.");
    }

    private static async Task QueuedCancellation()
    {
        await using var fixture = await Fixture.Connect();
        await using var held = new HeldWriter(fixture.Transport, fixture.Token, [31]);
        await held.Entered.WaitAsync(fixture.Token);
        using var canceled = new CancellationTokenSource(); var calls = 0;
        var queued = fixture.Transport.SendAdmittedAsync(() => { calls++; return new byte[] { 99 }; }, canceled.Token);
        canceled.Cancel(); await Throws<OperationCanceledException>(() => queued);
        Require(calls == 0, "Canceled queued operation reached its effect callback.");
        held.Release(); await held.Completion;
        await fixture.Transport.SendAsync(new byte[] { 32 }, fixture.Token);
        Require((await fixture.Remote.ReadAsync(fixture.Token)).Span.SequenceEqual(new byte[] { 31 }) &&
            (await fixture.Remote.ReadAsync(fixture.Token)).Span.SequenceEqual(new byte[] { 32 }), "Queued cancellation damaged framing.");
    }

    private static async Task PolicyCancellation()
    {
        await using var fixture = await Fixture.Connect();
        var original = new OperationCanceledException("Fixture policy authority is no longer current.");
        var observed = await Throws<OperationCanceledException>(() => fixture.Transport.SendAdmittedAsync(() => throw original, fixture.Token));
        Require(ReferenceEquals(observed, original), "Policy cancellation was replaced with another cause.");
        await fixture.Transport.SendAsync(new byte[] { 41 }, fixture.Token);
        Require((await fixture.Remote.ReadAsync(fixture.Token)).Span.SequenceEqual(new byte[] { 41 }), "Policy cancellation touched the wire.");
    }

    private static async Task PreparedFrameBounds()
    {
        await using var fixture = await Fixture.Connect();
        foreach (var bytes in new[] { Array.Empty<byte>(), new byte[65] })
            await Throws<InvalidDataException>(() => fixture.Transport.SendAdmittedAsync(() => bytes, fixture.Token));
        var maximum = Enumerable.Range(1, 64).Select(value => (byte)value).ToArray();
        await fixture.Transport.SendAdmittedAsync(() => maximum, fixture.Token);
        Require((await fixture.Remote.ReadAsync(fixture.Token)).Span.SequenceEqual(maximum), "Invalid prepared length leaked a prefix or exact maximum failed.");
    }

    private static async Task PolicyCancellationAtDeadline()
    {
        await using var fixture = await Fixture.Connect(TimeSpan.FromMilliseconds(30));
        var original = new OperationCanceledException("Fixture permission revoked during admission.");
        var observed = await Throws<OperationCanceledException>(() => fixture.Transport.SendAdmittedAsync(() =>
        {
            // Force the competing timer into the callback interval. Production callbacks must not block.
            Thread.Sleep(150);
            throw original;
        }, fixture.Token));
        Require(ReferenceEquals(observed, original), "Coincident deadline hid the callback's own cancellation cause.");
        await fixture.Transport.SendAsync(new byte[] { 51 }, fixture.Token);
        Require((await fixture.Remote.ReadAsync(fixture.Token)).Span.SequenceEqual(new byte[] { 51 }), "Callback refusal damaged the next frame.");
        await Throws<TimeoutException>(() => fixture.Transport.SendAdmittedAsync(() =>
        {
            Thread.Sleep(150);
            return new byte[] { 99 };
        }, fixture.Token));
        await fixture.Transport.SendAsync(new byte[] { 52 }, fixture.Token);
        Require((await fixture.Remote.ReadAsync(fixture.Token)).Span.SequenceEqual(new byte[] { 52 }),
            "A callback that returned after the deadline still wrote its frame.");
    }

    // Holds the real shared writer before its first byte, allowing deterministic queue ordering.
    internal sealed class HeldWriter : IAsyncDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Entered => _entered.Task;
        internal Task Completion { get; }
        internal HeldWriter(TcpProductControlTransport transport, CancellationToken token, byte[] frame)
        {
            Completion = Task.Run(() => transport.SendAdmittedAsync(() =>
            {
                _entered.TrySetResult();
                if (!_release.Wait(TimeSpan.FromSeconds(3), token))
                    throw new TimeoutException("The test did not release its writer barrier within 3 seconds.");
                return frame;
            }, token), token);
        }
        internal void Release() => _release.Set();
        public async ValueTask DisposeAsync()
        {
            Release();
            try { await Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { _release.Dispose(); }
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(10));
        internal CancellationToken Token => _deadline.Token;
        internal TcpProductControlTransport Transport { get; }
        internal TcpProductControlTransport Remote { get; }
        private Fixture(TcpClient local, TcpClient remote, TimeSpan? timeout)
        { Transport = new(local, 64, 64, timeout); Remote = new(remote, 64, 64); }
        internal static async Task<Fixture> Connect(TimeSpan? timeout = null)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            var local = new TcpClient(); await local.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
            return new(local, await listener.AcceptTcpClientAsync(), timeout);
        }
        public async ValueTask DisposeAsync()
        { await Transport.DisposeAsync(); await Remote.DisposeAsync(); _deadline.Dispose(); }
    }
    private static async Task<T> Throws<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T error) { return error; } throw new Exception($"Expected {typeof(T).Name}."); }
    private static void Require(bool condition, string reason) { if (!condition) throw new Exception(reason); }
}
