using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.IO.Compression;
using System.Diagnostics;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.FileTransfer;

internal static class ClassicFileTransferOperationTests
{
    internal static IReadOnlyList<(string Name, Func<Task> Run)> Cases { get; } =
    [
        ("classic file workers commit exact disk bytes and authenticated receipts including empty files", RoundTrip),
        ("file channels preserve IPv6 and use an IPv4 socket for dual-mode mapped IPv4 peers", FileAddressFamily),
        ("USB discovery cannot replace a saved device ID, fingerprint or cable type", UsbBinding),
        ("classic user pause resumes the retained on-disk prefix after reopening, with new session keys and a verified receipt", ResumeAfterPause),
        ("MAIN loss before file EOF retains only verified bytes and user cancellation drops the partial", ControlLoss),
        ("manual pause cannot hide an authenticated refusal or accept a premature success response", ReplyDuringPause),
        ("transport loss during checkpoint protection retains only a current receiving grant", LossDuringCheckpoint),
        ("changed sources, wrong owners and altered retained bytes cannot resume or publish", ChangedCheckpoint),
        ("a lost final receipt requires checking the recipient and a verified rejection does not", MissingReceipt),
        ("classic scan refusal discards staged bytes and produces a verified negative receipt", () => ScanAtCommit(null)),
        ("sender settings reject unsupported values and cancellation interrupts the rate limiter", SettingsBoundary),
        ("file concurrency follows live limits, retains FIFO order, and releases cancelled waiters", SlotAdmission),
        ("file concurrency defaults and legacy imports remain independent of network connections", SlotSettings),
        ("history never marks failed, missing or mismatched receipts as delivered", HistoryRejectsUnverified),
        ("classic receiver rejects a changed whole file and removes its partial output", BadDigest),
        ("classic receiver cancellation retires its partial output without overwriting files", Cancellation),
        ("collision copies keep their Unicode file names within the forwarding budget", CollisionForwarding),
        ("simultaneous publications with the same name keep both verified files and the original", ConcurrentPublication),
        ("classic Windows file names reject device paths and alternate streams", FileNames),
        ("classic receiver returns an authenticated rejection before creating an unsafe file", RejectedDestination),
        ("selected folder archive preserves nested entries and cancels before file creation", FolderArchive)
    ];
    private static readonly byte[] Key = Enumerable.Repeat((byte)42, 32).ToArray();
    private static readonly LanProductIdentity Identity = new("id:fixture-device", [new(0x0101, new byte[1184])], 1,
        DeviceName: "Fixture", Platform: "Windows");
    private static void Require(bool value, string reason) { if (!value) throw new InvalidOperationException(reason); }

    private static async Task FileAddressFamily()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        foreach (var endpoint in new[] { IPAddress.Loopback.MapToIPv6(), IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            var native = endpoint.IsIPv4MappedToIPv6 ? endpoint.MapToIPv4() : endpoint;
            using var listener = new TcpListener(native, 0);
            listener.Start();
            var port = checked((ushort)((IPEndPoint)listener.LocalEndpoint).Port);
            await using var stream = await LanProductControlSession.DialFileChannelAsync(endpoint, port, timeout.Token);
            using var receiver = await listener.AcceptTcpClientAsync(timeout.Token);
            Require(stream.Socket.AddressFamily == native.AddressFamily &&
                stream.Socket.RemoteEndPoint is IPEndPoint ip && ip.Address.Equals(native) && ip.Port == port,
                "A mapped or IPv6 peer did not retain the exact native endpoint.");
            await stream.WriteAsync(new byte[] { 42 }, timeout.Token);
            byte[] read = new byte[1];
            await receiver.GetStream().ReadExactlyAsync(read, timeout.Token);
            Require(read[0] == 42, "File channel lost its first byte.");
        }
    }

    private static async Task UsbBinding()
    {
        var id = Guid.NewGuid().ToString("D");
        var pin = new string('a', 64);
        var peer = new UsbSignedAdvertisement(id, pin, "iPad", "ML-DSA-65");
        NativeUsbCable.RequireMatch(false, peer, "id:" + id, pin);
        foreach (var wrong in new UsbSignedAdvertisement?[] {null, peer with { Device = Guid.NewGuid().ToString("D") },
            peer with { Fingerprint = new string('b',64) }, peer with { Algorithm = "Ed25519" }})
        {
            bool refused = false;
            try { NativeUsbCable.RequireMatch(false, wrong, id, pin); }
            catch (InvalidDataException) { refused = true; }
            Require(refused, "Unpaired cable admission was not rejected.");
        }
        if (OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("SKYBRIDGE_TEST_USB_ABI") == "1")
        {
            // Exercises the packaged Rust ABI and cancellation without selecting hardware.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                using var link = await NativeUsbCable.AttachAsync(new("", 0, 0, false), id, pin, deadline.Token);
                throw new Exception("A missing physical USB row was accepted.");
            }
            catch (IOException failure) when (failure.Message.Contains("missing USB device location", StringComparison.Ordinal))
            { Require(!deadline.IsCancellationRequested,"USB transport did not validate its input promptly."); }
        }
    }

    private sealed class PauseFirst(ClassicSendAttempt attempt) : IProgress<ClassicFileTransferProgress>
    {
        public void Report(ClassicFileTransferProgress value) { if (value.Bytes == 65536) attempt.Pause(); }
    }

    internal sealed class IsolatedProtector : ISessionProtector
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        public byte[] Protect(byte[] bytes)
        {
            using var aes = new AesGcm(_key, 16);
            var result = new byte[bytes.Length + 28];
            RandomNumberGenerator.Fill(result.AsSpan(0, 12));
            aes.Encrypt(result.AsSpan(0, 12), bytes, result.AsSpan(28), result.AsSpan(12, 16));
            return result;
        }
        public byte[] Unprotect(byte[] bytes)
        {
            using var aes = new AesGcm(_key, 16);
            var result = new byte[bytes.Length - 28];
            aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), result);
            return result;
        }
    }

    private static async Task ResumeAfterPause()
    {
        await using var first = await Fixture.Connect();
        var source = Path.Combine(first.Root, "resumable.bin");
        var data = RandomNumberGenerator.GetBytes(393217);
        await File.WriteAllBytesAsync(source, data);
        var owner = new ClassicCheckpointOwner("local", "local-sign", Identity.DeviceId, "peer-sign", first.Destination);
        var folder = Path.Combine(first.Root, "prefixes");
        ISessionProtector protector = OperatingSystem.IsWindows() ? new DpapiSessionProtector() : new IsolatedProtector();
        var attempt = new ClassicSendAttempt();
        var settings = new FileSendSettings(65536, 0, false);
        Require(settings.AutomaticResumeAttempts == 0 && new FileSendSettings(65536, 0, true, 2).AutomaticResumeAttempts == 2,
            "Automatic resume settings were not respected.");
        using (var lease = new ClassicFileCheckpoints(folder, protector).Acquire(owner, attempt.Id))
        {
            await using var selected = await ClassicFileTransferSender.PrepareAsync(source, attempt.Id, Identity, Key, first.Token, settings, true, attempt);
            var sending = ClassicFileTransferSender.SendAsync(first.Send, selected, Key, new PauseFirst(attempt), first.Token);
            var metadata = await first.Metadata();
            Require(!first.Receive.DataAvailable, "Content arrived before the operator approved the metadata.");
            var receiving = ClassicFileTransferReceiver.ReceiveAsync(first.Receive, metadata, Key, first.Destination, null, first.Token, checkpoint: lease);
            try { await sending; throw new Exception("Pause completed a file."); }
            catch (ClassicFilePausedException) { first.Send.Close(); }
            try { await receiving; throw new Exception("The incomplete file was published."); }
            catch (ClassicFilePausedException) { }
            Require(attempt.Offered == 65536 && !Directory.EnumerateFileSystemEntries(first.Destination).Any(),
                "The pause boundary was lost or staging leaked.");
        }
        using var reopened = new ClassicFileCheckpoints(folder, protector).Acquire(owner, attempt.Id);
        var retained = reopened.Load() ?? throw new Exception("Missing persisted prefix.");
        await using var second = await Fixture.Connect();
        var nextKey = RandomNumberGenerator.GetBytes(32);
        attempt.Begin();
        await using var continued = await ClassicFileTransferSender.PrepareAsync(source, attempt.Id, Identity, nextKey, second.Token, settings, true, attempt);
        var result = ClassicFileTransferSender.SendAsync(second.Send, continued, nextKey, null, second.Token);
        var frame = await ClassicFileTransferFrames.ReadAsync(second.Receive, second.Token);
        Require(frame.Type == ClassicFileFrameType.ResumeRequest, "Resuming sent a new file offer.");
        var request = ClassicFileTransferWire.Decode<ClassicResumeRequest>(frame.Payload);
        ClassicFileTransferWire.Verify(request, nextKey);
        var current = ClassicFileTransferWire.Authenticate(retained.Metadata, nextKey);
        var saved = await ClassicFileTransferReceiver.ReceiveAsync(second.Receive, current, nextKey, first.Destination, null,
            second.Token, checkpoint: reopened, retained: retained, accepted: Math.Min(request.ResumeOffset, retained.Bytes));
        var receipt = await result;
        Require(attempt.LastAccepted == 65536 && saved.Bytes == data.Length && receipt.FileHash == Convert.ToHexStringLower(SHA256.HashData(data)) &&
            receipt.TransferId == attempt.Id && (await File.ReadAllBytesAsync(saved.SavedPath!)).SequenceEqual(data) && reopened.Load() == null,
            "Resumed file, readback, receipt or checkpoint cleanup differed.");
    }

    private sealed class RetireControl(CancellationTokenSource control) : IProgress<ClassicFileTransferProgress>
    {
        public void Report(ClassicFileTransferProgress value)
        {
            if (value.Bytes == 65536) control.Cancel();
        }
    }

    private sealed class RetireAfterProtection(ISessionProtector protector, Action retire) : ISessionProtector
    {
        public byte[] Protect(byte[] data)
        {
            var protectedBytes = protector.Protect(data);
            retire();
            return protectedBytes;
        }

        public byte[] Unprotect(byte[] data) => protector.Unprotect(data);
    }

    private static async Task LossDuringCheckpoint()
    {
        foreach (var transportLost in new[] { true, false })
        {
            await using var pair = await Fixture.Connect();
            var owner = new ClassicCheckpointOwner("local", "local-sign", Identity.DeviceId, "peer-sign", pair.Destination);
            using var control = CancellationTokenSource.CreateLinkedTokenSource(pair.Token);
            ISessionProtector protector = OperatingSystem.IsWindows() ? new DpapiSessionProtector() : new IsolatedProtector();
            var id = Guid.NewGuid().ToString("D");
            var store = new ClassicFileCheckpoints(Path.Combine(pair.Root, "prefixes"), new RetireAfterProtection(protector, control.Cancel));
            using var checkpoint = store.Acquire(owner, id);
            var source = RandomNumberGenerator.GetBytes(65537);
            var offer = ClassicFileTransferWire.Authenticate(new ClassicFileMetadata(id, "progress.bin", source.Length,
                Convert.ToHexStringLower(SHA256.HashData(source)), 65536, 2, SenderDeviceId: Identity.DeviceId), Key);
            var receiving = ClassicFileTransferReceiver.ReceiveAsync(pair.Receive, offer, Key, pair.Destination, null,
                control.Token, control.Token.ThrowIfCancellationRequested, checkpoint: checkpoint,
                owner: new(pair.Token, () => transportLost && control.IsCancellationRequested, pair.Token.ThrowIfCancellationRequested));
            var frame = ClassicFileTransferWire.SealChunk(0, source.AsSpan(0, 65536), Key);
            await ClassicFileTransferFrames.WriteAsync(pair.Send, ClassicFileFrameType.Chunk, ClassicFileTransferWire.Encode(frame), pair.Token);
            pair.Send.Close();
            try { await receiving; throw new Exception("A broken stream published its prefix."); }
            catch (ClassicFilePausedException) when (transportLost) { }
            catch (AggregateException failure) when (!transportLost && failure.Flatten().InnerExceptions.Any(e => e is OperationCanceledException)) { }
            Require(control.IsCancellationRequested && !pair.Token.IsCancellationRequested, "The control lifetime did not end during protection.");
            Require(transportLost ? checkpoint.Load()?.Bytes == 65536 : checkpoint.Load() == null, "Wrong checkpoint ownership after reauthorization.");
            Require(!Directory.EnumerateFileSystemEntries(pair.Destination).Any(), "Interrupted content leaked to the receive folder.");
        }
    }

    private static async Task ReplyDuringPause()
    {
        foreach (var prematureSuccess in new[] { false, true })
        {
            await using var pair = await Fixture.Connect();
            var path = Path.Combine(pair.Root, "pause.bin");
            await File.WriteAllBytesAsync(path, RandomNumberGenerator.GetBytes(65537), pair.Token);
            var attempt = new ClassicSendAttempt();
            await using var prepared = await ClassicFileTransferSender.PrepareAsync(path, attempt.Id, Identity, Key, pair.Token,
                new FileSendSettings(65536, 0, false), true, attempt);
            var send = ClassicFileTransferSender.SendAsync(pair.Send, prepared, Key, new PauseFirst(attempt), pair.Token);
            var file = await pair.Metadata();
            await ClassicFileTransferReceiver.SendApprovalAsync(pair.Receive, file, null, Key, pair.Token);
            var chunk = await ClassicFileTransferFrames.ReadAsync(pair.Receive, pair.Token);
            Require(chunk.Type == ClassicFileFrameType.Chunk, "Missing first chunk.");
            var reply = prematureSuccess
                ? new ClassicFileReceipt(attempt.Id, true, file.FileSize, 2, file.FileHash)
                : new ClassicFileReceipt(attempt.Id, false, 0, 2, Error: "recipient stopped saving");
            await ClassicFileTransferOperation.SendReceiptAsync(pair.Receive, reply, Key, pair.Token);
            try { await send; throw new InvalidOperationException("Accepted a receipt before completion."); }
            catch (ClassicFileTransferRejectedException failure) when (!prematureSuccess && failure.Message == reply.Error) { }
            catch (InvalidDataException failure) when (prematureSuccess && failure.Message.Contains("before completion", StringComparison.Ordinal)) { }
        }
    }

    private static async Task ControlLoss()
    {
        foreach (var lost in new[] { false, true })
        {
            await using var fixture = await Fixture.Connect();
            var bytes = RandomNumberGenerator.GetBytes(65549);
            var id = Guid.NewGuid().ToString("D");
            var file = ClassicFileTransferWire.Authenticate(new ClassicFileMetadata(id, "interrupted.bin", bytes.Length,
                Convert.ToHexStringLower(SHA256.HashData(bytes)), 65536, 2, SenderDeviceId: Identity.DeviceId,
                ApprovalProtocol: ClassicFileTransferWire.ApprovalProtocol), Key);
            var owner = new ClassicCheckpointOwner("local", "local-sign", Identity.DeviceId, "peer-sign", fixture.Destination);
            ISessionProtector protector = OperatingSystem.IsWindows() ? new DpapiSessionProtector() : new IsolatedProtector();
            using var checkpoint = new ClassicFileCheckpoints(Path.Combine(fixture.Root, "prefixes"), protector).Acquire(owner, id);
            using var control = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
            var receiving = ClassicFileTransferReceiver.ReceiveAsync(fixture.Receive, file, Key, fixture.Destination,
                new RetireControl(control), control.Token, checkpoint: checkpoint,
                owner: new(fixture.Token, () => lost && control.IsCancellationRequested, fixture.Token.ThrowIfCancellationRequested));
            var decision = await ClassicFileTransferFrames.ReadAsync(fixture.Send, fixture.Token);
            Require(decision.Type == ClassicFileFrameType.Approval, "Missing approval.");
            ClassicFileTransferWire.Verify(ClassicFileTransferWire.Decode<ClassicFileApproval>(decision.Payload), file, Key);
            var chunk = ClassicFileTransferWire.SealChunk(0, bytes.AsSpan(0, 65536), Key);
            await ClassicFileTransferFrames.WriteAsync(fixture.Send, ClassicFileFrameType.Chunk, ClassicFileTransferWire.Encode(chunk), fixture.Token);
            try { await receiving; throw new Exception("The interrupted file was published."); }
            catch (ClassicFilePausedException) when (lost) { }
            catch (OperationCanceledException) when (!lost && control.IsCancellationRequested && !fixture.Token.IsCancellationRequested) { }
            Require(!Directory.EnumerateFileSystemEntries(fixture.Destination).Any(), "The partial appeared in the receive directory.");
            var record = checkpoint.Load();
            Require(lost ? record?.Bytes == 65536 && record.Sha256 == Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan(0, 65536))) : record == null,
                "MAIN loss dropped the verified prefix or cancellation retained it.");
        }
    }

    private static async Task ChangedCheckpoint()
    {
        await using var fixture = await Fixture.Connect();
        var path = Path.Combine(fixture.Root, "changed.bin");
        var data = RandomNumberGenerator.GetBytes(131072);
        await File.WriteAllBytesAsync(path, data);
        var attempt = new ClassicSendAttempt();
        var settings = new FileSendSettings(65536, 0);
        await using (var original = await ClassicFileTransferSender.PrepareAsync(path, attempt.Id, Identity, Key, fixture.Token, settings, true, attempt))
            attempt.RecordProgress(65536);
        data[0] ^= 1;
        await File.WriteAllBytesAsync(path, data);
        try
        {
            await using var other = await ClassicFileTransferSender.PrepareAsync(path, attempt.Id, Identity, Key, fixture.Token, settings, true, attempt);
            throw new Exception("Changed file accepted on resume.");
        }
        catch (InvalidDataException) { }
        var owner = new ClassicCheckpointOwner("local", "sign", Identity.DeviceId, "peer", fixture.Destination);
        var folder = Path.Combine(fixture.Root, "checkpoints");
        var store = new ClassicFileCheckpoints(folder, new IsolatedProtector());
        using var lease = store.Acquire(owner, attempt.Id);
        await using var source = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        source.SetLength(65536);
        await lease.SaveAsync(attempt.Original!, source, 65536, fixture.Token);
        using var otherOwner = store.Acquire(owner with { PeerSigner = "changed" }, attempt.Id);
        Require(otherOwner.Load() == null, "A different key inherited the grant.");
        var prefix = lease.Load() ?? throw new Exception("Missing prefix.");
        var record = Directory.GetFiles(folder, "*.resume").Single();
        var bytes = await File.ReadAllBytesAsync(record);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(record, bytes);
        source.SetLength(0);
        source.Position = 0;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try { await lease.RestoreAsync(prefix, 65536, source, digest, fixture.Token); throw new Exception("Altered bytes were accepted."); }
        catch (InvalidDataException) { }
        Require(!ClassicFileTransferSender.CanResume(new InvalidDataException(), attempt, attempt.Original!, default) &&
            !ClassicFileTransferSender.CanResume(new FileDeliveryUnconfirmedException(new IOException()), attempt, attempt.Original!, default) &&
            !ClassicFileTransferSender.CanResume(new ClassicFileTransferRejectedException("declined"), attempt, attempt.Original!, default),
            "A failed authorization or unconfirmed delivery was retried.");
    }

    private static async Task RoundTrip()
    {
        foreach (var size in new[] { 0, 1024 * 1024 + 17 })
        {
            await using var fixture = await Fixture.Connect();
            var bytes = RandomNumberGenerator.GetBytes(size);
            var source = Path.Combine(fixture.Root, "content.bin");
            await File.WriteAllBytesAsync(source, bytes, fixture.Token);
            var existing = Path.Combine(fixture.Destination, "content.bin");
            await File.WriteAllTextAsync(existing, "keep existing", fixture.Token);
            var settings = new FileSendSettings(128 * 1024, 2);
            await using var prepared = await ClassicFileTransferSender.PrepareAsync(source, "roundtrip", Identity, Key, fixture.Token, settings);
            var started = Stopwatch.GetTimestamp();
            var sending = ClassicFileTransferSender.SendAsync(fixture.Send, prepared, Key, null, fixture.Token);
            var metadata = await fixture.Metadata();
            Require(metadata.ChunkSize == settings.ChunkBytes, "The receiver did not see the configured chunk size.");
            var received = await ClassicFileTransferReceiver.ReceiveAsync(fixture.Receive, metadata, Key, fixture.Destination, null, fixture.Token);
            var sent = await sending;
            Require(size == 0 || Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(450), "The sender ignored its 2 MiB/s limit.");
            var senderHistory = FileTransferHistoryItem.FromCompletion(metadata.TransferId, metadata.FileName, sent, null, "verified");
            var receiverHistory = FileTransferHistoryItem.FromCompletion(metadata.TransferId, metadata.FileName, received, null, "verified");
            Require(senderHistory.Result == "Sent" && receiverHistory.Result == "Received" &&
                senderHistory.TransferId == metadata.TransferId && receiverHistory.TransferId == senderHistory.TransferId &&
                senderHistory.VerifiedBytes == size && receiverHistory.VerifiedBytes == size &&
                senderHistory.FileHash == received.FileHash && receiverHistory.FileHash == sent.FileHash &&
                receiverHistory.Detail == received.SavedPath, "History lost the verified sender receipt or disk result.");
            Require(received.SavedPath == Path.Combine(fixture.Destination, "content (1).bin") && sent.Bytes == size && received.Bytes == size,
                "Transfer completion did not preserve collision naming or full byte count.");
            Require((await File.ReadAllBytesAsync(received.SavedPath!, fixture.Token)).SequenceEqual(bytes) &&
                sent.FileHash == Convert.ToHexStringLower(SHA256.HashData(bytes)) &&
                await File.ReadAllTextAsync(existing, fixture.Token) == "keep existing",
                "Committed content, receipt digest or existing file changed.");
            Require(Directory.GetFiles(fixture.Destination, "*.part").Length == 0, "A committed transfer leaked its partial file.");
        }
    }

    private static async Task SettingsBoundary()
    {
        foreach (var (chunk, limit) in new[] { (65535, 1d), (1048576, 1d), (65536, double.NaN), (65536, -1d), (65536, 501d), (65536, double.Epsilon) })
        {
            try { _ = new FileSendSettings(chunk, limit); throw new InvalidOperationException("Unsafe file settings were accepted."); }
            catch (InvalidDataException) { }
        }
        var pacer = new FileSendSettings.Pacer(new FileSendSettings(65536, 0.01).BytesPerSecond);
        using var cancel = new CancellationTokenSource();
        var wait = pacer.WaitAsync(65536, cancel.Token);
        Require(!wait.IsCompleted, "The limited sender wrote the chunk immediately.");
        cancel.Cancel();
        try { await wait; throw new InvalidOperationException("A cancelled pacing wait succeeded."); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        await new FileSendSettings.Pacer(0).WaitAsync(65536, CancellationToken.None);
    }

    private static async Task SlotAdmission()
    {
        var slots = new FileTransferSlots();
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var active = await Task.WhenAll(Enumerable.Range(0,3).Select(_ => slots.AcquireAsync(time.Token)));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(time.Token);
        var cancelled = slots.AcquireAsync(cancel.Token);
        var first = slots.AcquireAsync(time.Token);
        var second = slots.AcquireAsync(time.Token);
        Require(!first.IsCompleted && !second.IsCompleted, "Default capacity exceeded three files.");
        slots.SetLimit(1);
        cancel.Cancel();
        try { using var unexpected = await cancelled; throw new InvalidOperationException("A cancelled waiter acquired a slot."); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        active[0].Dispose(); active[0].Dispose(); active[1].Dispose();
        Require(!first.IsCompleted && !second.IsCompleted, "Shrinking the limit released a still-active slot.");
        active[2].Dispose();
        using var granted = await first;
        Require(!second.IsCompleted, "A later file bypassed the first waiting file.");
        slots.SetLimit(2);
        using var next = await second;
        using var backlog = CancellationTokenSource.CreateLinkedTokenSource(time.Token);
        var blocked = Enumerable.Range(0,32).Select(_ => slots.AcquireAsync(backlog.Token)).ToArray();
        try { using var overflow = await slots.AcquireAsync(time.Token); throw new InvalidOperationException("The pending file limit was ignored."); }
        catch (IOException) { }
        backlog.Cancel();
        foreach (var waiter in blocked)
        {
            try { using var unexpected = await waiter; throw new InvalidOperationException("A cancelled file remained admitted."); }
            catch (OperationCanceledException) when (backlog.IsCancellationRequested) { }
        }
        slots.SetLimit(3);
        using var afterCancel = await slots.AcquireAsync(time.Token);
    }

    private static Task SlotSettings()
    {
        var root = Directory.CreateTempSubdirectory("sb-file-settings-");
        try
        {
            var store = new SettingsStore(root.FullName);
            Require(store.Load().Settings.MaxConcurrentFileTransfers == 3, "A new profile did not use three file slots.");
            foreach (var (old, expected) in new[] { (1,1), (4,4), (10,3), (20,5) })
            {
                File.WriteAllText(store.FilePath, System.Text.Json.JsonSerializer.Serialize(new { SchemaVersion = 1, MaxConcurrentConnections = old }));
                var migrated = store.ImportFrom(store.FilePath);
                Require(migrated.Trusted && migrated.Settings.MaxConcurrentFileTransfers == expected && migrated.Settings.MaxConcurrentConnections == old,
                    "An older file or network limit was migrated incorrectly.");
            }
            var settings = new SkyBridgeSettings { MaxConcurrentConnections = 20, MaxConcurrentFileTransfers = 2 };
            Require(store.Save(settings).Succeeded && store.Load().Settings.MaxConcurrentFileTransfers == 2, "The separate limit was not persisted.");
            settings.MaxConcurrentFileTransfers = 6;
            Require(!store.Save(settings).Succeeded, "An unsupported file limit was saved.");
            File.WriteAllText(store.FilePath, "{invalid");
            using var service = new SettingsService(store);
            try { service.RequireTrustedTransferSettings(); throw new InvalidOperationException("A corrupt store authorized default transfer policy."); }
            catch (InvalidDataException) { }
        }
        finally { root.Delete(true); }
        return Task.CompletedTask;
    }

    private static async Task MissingReceipt()
    {
        foreach (var reject in new[] { false, true })
        {
            await using var fixture = await Fixture.Connect();
            var source = Path.Combine(fixture.Root, "receipt.txt");
            await File.WriteAllTextAsync(source, "receipt", fixture.Token);
            await using var prepared = await ClassicFileTransferSender.PrepareAsync(source, "receipt-test", Identity, Key, fixture.Token);
            var sending = ClassicFileTransferSender.SendAsync(fixture.Send, prepared, Key, null, fixture.Token);
            var metadata = await fixture.Metadata();
            var chunk = await ClassicFileTransferFrames.ReadAsync(fixture.Receive, fixture.Token);
            var complete = await ClassicFileTransferFrames.ReadAsync(fixture.Receive, fixture.Token);
            Require(chunk.Type == ClassicFileFrameType.Chunk && complete.Type == ClassicFileFrameType.Complete, "Did not receive the complete file.");
            if (reject)
                await ClassicFileTransferOperation.SendReceiptAsync(fixture.Receive,
                    new(metadata.TransferId, false, metadata.FileSize, 2, Error: "Receive declined"), Key, fixture.Token);
            else
                fixture.Receive.Close();
            try { await sending; throw new InvalidOperationException("A failed delivery returned a success receipt."); }
            catch (FileDeliveryUnconfirmedException) when (!reject) { }
            catch (ClassicFileTransferRejectedException) when (reject) { }
        }
    }

    internal static async Task ScanAtCommit(bool? nativeAvailable)
    {
        await using var fixture = await Fixture.Connect(nativeAvailable.HasValue ? TimeSpan.FromSeconds(40) : null);
        var source = Path.Combine(fixture.Root, "scan-test.txt");
        await File.WriteAllTextAsync(source, "SkyBridge benign local scan check", fixture.Token);
        var existing = Path.Combine(fixture.Destination, "scan-test.txt");
        await File.WriteAllTextAsync(existing, "existing", fixture.Token);
        bool inspected = false;
        async Task<string> Inspect(string partial, string root, string name, string sha256, Action<Action> authorize, CancellationToken ct)
        {
            var bytes = await File.ReadAllBytesAsync(partial, ct);
            Require(Convert.ToHexStringLower(SHA256.HashData(bytes)) == sha256, "The scan did not receive the authenticated bytes.");
            inspected = true;
            if (nativeAvailable.HasValue && OperatingSystem.IsWindows())
                return await WindowsReceivedFileScan.PublishAsync(partial, root, name, sha256, "standard", authorize, ct);
            throw new InvalidDataException("The incoming file did not pass inspection.");
        }
        await using var prepared = await ClassicFileTransferSender.PrepareAsync(source, "scan-test", Identity, Key, fixture.Token);
        var sending = ClassicFileTransferSender.SendAsync(fixture.Send, prepared, Key, null, fixture.Token);
        var metadata = await fixture.Metadata();
        try
        {
            var received = await ClassicFileTransferReceiver.ReceiveAsync(fixture.Receive, metadata, Key, fixture.Destination, null,
                fixture.Token, publish: Inspect);
            var sent = await sending;
            Require(nativeAvailable == true && received.SavedPath == Path.Combine(fixture.Destination, "scan-test (1).txt") &&
                received.FileHash == sent.FileHash && await File.ReadAllTextAsync(received.SavedPath!, fixture.Token) == await File.ReadAllTextAsync(source, fixture.Token),
                "The scanner published or acknowledged an unexpected file.");
        }
        catch (Exception failure) when (nativeAvailable != true && failure is IOException or InvalidDataException or TimeoutException)
        {
            try { await sending; throw new InvalidOperationException("A refused scan produced a success receipt."); }
            catch (ClassicFileTransferRejectedException) { }
            Require(Directory.GetFiles(fixture.Destination).SequenceEqual([existing]), "A failed scan published or retained staged content.");
        }
        Require(inspected && await File.ReadAllTextAsync(existing, fixture.Token) == "existing", "Inspection was skipped or overwrote an existing file.");
    }

    private static Task HistoryRejectsUnverified()
    {
        var result = new ClassicFileTransferResult("first", "same.bin", 0, Convert.ToHexStringLower(SHA256.HashData([])));
        var denied = new IOException("Receiver declined");
        var failed = FileTransferHistoryItem.FromCompletion("first", result.FileName, null, denied, "verified");
        Require(failed.Result == "Failed" && failed.Detail == denied.Message && failed.VerifiedBytes is null &&
            failed.TransferId is null && failed.FileHash.Length == 0, "Failed transfer displayed a verified receipt.");
        foreach (var incomplete in new ClassicFileTransferResult?[] { null, result with { TransferId = "different" } })
        {
            try
            {
                FileTransferHistoryItem.FromCompletion("first", result.FileName, incomplete, null, "verified");
                throw new Exception("Missing or unrelated completion was accepted into history.");
            }
            catch (InvalidDataException) { }
        }
        return Task.CompletedTask;
    }

    private static async Task BadDigest()
    {
        await using var fixture = await Fixture.Connect();
        var metadata = ClassicFileTransferWire.Authenticate(new ClassicFileMetadata("bad-digest", "bad.bin", 3,
            new string('a', 64), 65536, 2), Key);
        await ClassicFileTransferFrames.WriteAsync(fixture.Send, ClassicFileFrameType.Chunk,
            ClassicFileTransferWire.Encode(ClassicFileTransferWire.SealChunk(0, new byte[] { 1, 2, 3 }, Key)), fixture.Token);
        await ClassicFileTransferFrames.WriteAsync(fixture.Send, ClassicFileFrameType.Complete, ReadOnlyMemory<byte>.Empty, fixture.Token);
        try
        {
            await ClassicFileTransferReceiver.ReceiveAsync(fixture.Receive, metadata, Key, fixture.Destination, null, fixture.Token);
            throw new Exception("A changed file was committed.");
        }
        catch (InvalidDataException) { }
        var frame = await ClassicFileTransferFrames.ReadAsync(fixture.Send, fixture.Token);
        var receipt = ClassicFileTransferWire.Decode<ClassicFileReceipt>(frame.Payload);
        ClassicFileTransferWire.Verify(receipt, metadata, Key);
        Require(!receipt.Success && receipt.ReceivedBytes == 3 && Directory.GetFileSystemEntries(fixture.Destination).Length == 0,
            "Digest failure became success or retained unverified data.");
    }

    private static async Task Cancellation()
    {
        await using var fixture = await Fixture.Connect();
        var metadata = ClassicFileTransferWire.Authenticate(new ClassicFileMetadata("cancelled", "cancel.bin", 1,
            new string('b', 64), 65536, 2), Key);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
        var receiving = ClassicFileTransferReceiver.ReceiveAsync(fixture.Receive, metadata, Key, fixture.Destination, null, cancellation.Token);
        cancellation.Cancel();
        try { await receiving; throw new Exception("Cancelled transfer succeeded."); }
        catch (OperationCanceledException) { }
        Require(Directory.GetFileSystemEntries(fixture.Destination).Length == 0, "Cancelled receive leaked a partial file.");
    }

    private static async Task ConcurrentPublication()
    {
        var root = Directory.CreateTempSubdirectory("two-inbound-files-");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var barrier = new Barrier(2);
            for (var round = 0; round < 16; round++)
            {
                var folder = root.CreateSubdirectory(round.ToString(System.Globalization.CultureInfo.InvariantCulture)).FullName;
                const string name = "同名 📎.bin";
                var original = Path.Combine(folder, name);
                File.WriteAllText(original, "original");
                Task<string> Publish(int side)
                {
                    var path = Path.Combine(folder, $".{side}.part");
                    File.WriteAllBytes(path, [(byte)side]);
                    return Task.Factory.StartNew(() =>
                    {
                        barrier.SignalAndWait(deadline.Token);
                        return ClassicFileTransferReceiver.CommitWithoutOverwrite(path, folder, name);
                    }, deadline.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }

                var paths = await Task.WhenAll(Publish(1), Publish(2));
                Require(paths[0] != paths[1] && Directory.GetFiles(folder).Length == 3,
                    "Two successful publications returned the same destination or retained staging.");
                Require(File.ReadAllText(original) == "original" &&
                    File.ReadAllBytes(paths[0]).SequenceEqual(new byte[] { 1 }) &&
                    File.ReadAllBytes(paths[1]).SequenceEqual(new byte[] { 2 }),
                    "A successful publication lost its own file.");
            }
        }
        finally { root.Delete(recursive: true); }
    }

    internal static async Task CollisionForwarding()
    {
        foreach (var name in new[] { new string('a', 251) + ".bin", new string('图', 83) + ".png",
            string.Concat(Enumerable.Repeat("🎵", 62)) + ".zip", "s." + new string('f', 253),
            "notes .final.txt", ".profile" })
        {
            await using var fixture = await Fixture.Connect();
            var original = Path.Combine(fixture.Destination, name);
            await File.WriteAllTextAsync(original, "keep", fixture.Token);
            var bytes = RandomNumberGenerator.GetBytes(57);
            var temporary = Path.Combine(fixture.Destination, ".partial");
            for (var copy = 1; copy <= 12; copy++)
            {
                await File.WriteAllBytesAsync(temporary, bytes, fixture.Token);
                var committed = ClassicFileTransferReceiver.CommitWithoutOverwrite(temporary, fixture.Destination, name);
                var saved = Path.GetFileName(committed);
                Require(System.Text.Encoding.UTF8.GetByteCount(saved) <= 255 && saved.Contains($" ({copy})", StringComparison.Ordinal),
                    "A collision name exceeded the protocol byte budget or lost the copy index.");
                if (name == "notes .final.txt") Require(saved == $"notes .final ({copy}).txt", "An embedded space was rewritten.");
                if (name.EndsWith(".bin") || name.EndsWith(".png") || name.EndsWith(".zip"))
                    Require(Path.GetExtension(saved) == Path.GetExtension(name), "Lost the file type.");
                Require(!saved.Contains('\uFFFD') && (await File.ReadAllBytesAsync(committed, fixture.Token)).SequenceEqual(bytes),
                    "A character or the received file was damaged.");
                if (copy != 12) continue;
                await using var prepared = await ClassicFileTransferSender.PrepareAsync(committed, "forward", Identity, Key, fixture.Token);
                var sending = ClassicFileTransferSender.SendAsync(fixture.Send, prepared, Key, null, fixture.Token);
                var metadata = await fixture.Metadata();
                var received = await ClassicFileTransferReceiver.ReceiveAsync(fixture.Receive, metadata, Key, fixture.Root, null, fixture.Token);
                var result = await sending;
                Require(result.FileHash == Convert.ToHexStringLower(SHA256.HashData(bytes)) &&
                    received.SavedPath == Path.Combine(fixture.Root, saved) &&
                    (await File.ReadAllBytesAsync(received.SavedPath, fixture.Token)).SequenceEqual(bytes),
                    "The saved copy could not be forwarded with a matching receipt.");
            }
            Require(await File.ReadAllTextAsync(original, fixture.Token) == "keep", "Overwrote the original file.");
        }
    }

    private static Task FileNames()
    {
        foreach (var name in new[] { "CON", "con.txt", "CON .txt", "LPT1.zip", "COM¹", "NUL", "a:b", "a?b", "file.", "file " })
        {
            try { ClassicFileTransferReceiver.ValidateWindowsFileName(name); throw new Exception("Unsafe Windows name was accepted: " + name); }
            catch (InvalidDataException) { }
        }
        ClassicFileTransferReceiver.ValidateWindowsFileName("合同 2026.zip");
        return Task.CompletedTask;
    }

    private static async Task RejectedDestination()
    {
        await using var fixture = await Fixture.Connect();
        var metadata = ClassicFileTransferWire.Authenticate(new ClassicFileMetadata("rejected-name", "NUL.txt", 0,
            Convert.ToHexStringLower(SHA256.HashData([])), 65536, 2), Key);
        try
        {
            await ClassicFileTransferReceiver.ReceiveAsync(fixture.Receive, metadata, Key, fixture.Destination, null, fixture.Token);
            throw new Exception("The receiver accepted a Windows device name.");
        }
        catch (InvalidDataException) { }
        var frame = await ClassicFileTransferFrames.ReadAsync(fixture.Send, fixture.Token);
        var receipt = ClassicFileTransferWire.Decode<ClassicFileReceipt>(frame.Payload);
        ClassicFileTransferWire.Verify(receipt, metadata, Key);
        Require(!receipt.Success && receipt.ReceivedBytes == 0 && Directory.GetFileSystemEntries(fixture.Destination).Length == 0,
            "Destination rejection lost its authenticated negative receipt or created a file.");
    }

    private static async Task FolderArchive()
    {
        await using var fixture = await Fixture.Connect();
        var selected = Path.Combine(fixture.Root, "selected-folder");
        Directory.CreateDirectory(Path.Combine(selected, "empty"));
        Directory.CreateDirectory(Path.Combine(selected, "nested"));
        await File.WriteAllTextAsync(Path.Combine(selected, "nested", "合同.txt"), "folder contents", fixture.Token);
        var archivePath = await FileTransferFolderArchive.CreateAsync(selected, Path.Combine(fixture.Root, "staging"), fixture.Token);
        using (var archive = ZipFile.OpenRead(archivePath))
        {
            Require(archive.GetEntry("empty/") is not null, "Empty folder was lost in the archive.");
            var entry = archive.GetEntry("nested/合同.txt") ?? throw new Exception("Nested Unicode file name changed.");
            using var reader = new StreamReader(entry.Open());
            Require(await reader.ReadToEndAsync(fixture.Token) == "folder contents", "Folder archive changed file contents.");
        }
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        var cancelled = Path.Combine(fixture.Root, "cancelled-staging");
        try { await FileTransferFolderArchive.CreateAsync(selected, cancelled, cancellation.Token); throw new Exception("Cancelled packaging succeeded."); }
        catch (OperationCanceledException) { }
        Require(!Directory.Exists(cancelled), "Cancelled packaging created staging output.");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal string Root { get; } = Path.Combine(AppContext.BaseDirectory, "file-transfer-test-" + Guid.NewGuid().ToString("N"));
        internal string Destination => Path.Combine(Root, "received");
        private readonly CancellationTokenSource _deadline;
        private readonly TcpClient _sender, _receiver;
        internal NetworkStream Send => _sender.GetStream();
        internal NetworkStream Receive => _receiver.GetStream();
        internal CancellationToken Token => _deadline.Token;
        private Fixture(TcpClient sender, TcpClient receiver, TimeSpan? timeout)
        { _sender = sender; _receiver = receiver; _deadline = new(timeout ?? TimeSpan.FromSeconds(20)); Directory.CreateDirectory(Destination); }
        internal static async Task<Fixture> Connect(TimeSpan? timeout = null)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            var sender = new TcpClient(); await sender.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
            return new(sender, await listener.AcceptTcpClientAsync(), timeout);
        }
        internal async Task<ClassicFileMetadata> Metadata()
        {
            var frame = await ClassicFileTransferFrames.ReadAsync(Receive, Token);
            Require(frame.Type == ClassicFileFrameType.Metadata, "Transfer did not start with metadata.");
            return ClassicFileTransferWire.Decode<ClassicFileMetadata>(frame.Payload);
        }
        public ValueTask DisposeAsync()
        { _sender.Dispose(); _receiver.Dispose(); _deadline.Dispose(); Directory.Delete(Root, true); return ValueTask.CompletedTask; }
    }
}
