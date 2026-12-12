using System.Net;
using System.Net.Sockets;
using Skybridge.WinClient.Services.FileTransfer;

namespace Skybridge.WinClient.Services.Audio;

internal enum AudioOriginalFileReceiveSupport { Unavailable, Wave, WaveAndFlac, WaveAndAlac, WaveFlacAndAlac }

/// <summary>One approved playback offer owns its actual classic producer and file.
/// The shared audio host serializes playback; this registry never grants ordinary
/// file writes or infers authority from a transfer ID alone.</summary>
internal sealed class AudioOriginalFileReceiveRegistry
{
    private readonly object _gate = new();
    private readonly string? _usbDirectory;
    internal AudioOriginalFileReceiveRegistry(string? usbDirectory = null) => _usbDirectory = usbDirectory;
    private Binding? _binding;
    private Ticket? _current;
    private sealed record Binding(LanProductControlListener Listener, ushort Port, string Directory);

    internal void Bind(LanProductControlListener listener, string privateDirectory)
    {
        var endpoint = (IPEndPoint)listener.RequireLiveListener().LocalEndpoint;
        var directory = ClassicFileTransferReceiver.ValidateReceiveDirectory(privateDirectory);
        lock (_gate)
        {
            // A USB ticket has no LAN listener. A new listener may come and go
            // during playback without acquiring that ticket or cancelling it.
            // Register still admits only one active file across both routes.
            if (_binding is not null || _current is { IsUsb: false })
                throw new InvalidOperationException("A network listener or its original file is still owned.");
            _binding = new(listener, checked((ushort)endpoint.Port), directory);
        }
    }
    internal bool CanReceiveFor(LanProductControlSession session)
    {
        if (session.IsUsb) return _usbDirectory is not null && session.SupportsUsbAudioReturn;
        Binding? binding; lock (_gate) binding = _binding;
        return binding is not null && binding.Listener.IsListening && session.IsReady && session.LocalFileTransferPort == binding.Port;
    }
    internal AudioOriginalFileReceiveSupport ReceiveSupportFor(LanProductControlSession session)
    {
        if (!CanReceiveFor(session)) return AudioOriginalFileReceiveSupport.Unavailable;
        if (session.IsUsb)
        {
            // Provision only for a verified Apple sender with a receiving
            // consumer. There is no LAN listener in this mode.
            Directory.CreateDirectory(_usbDirectory!);
            ClassicFileTransferReceiver.ValidateReceiveDirectory(_usbDirectory!);
        }
        bool flac = AudioFlacNative.IsPackaged, alac = AudioAlacNative.IsPackaged;
        // Absence leaves the other formats available. A present but invalid native
        // component fails explicitly instead of advertising an unqualified decoder.
        if (flac) AudioFlacNative.RequireCompatible();
        if (alac) AudioAlacNative.RequireCompatible();
        return (flac, alac) switch
        {
            (true, true) => AudioOriginalFileReceiveSupport.WaveFlacAndAlac,
            (true, false) => AudioOriginalFileReceiveSupport.WaveAndFlac,
            (false, true) => AudioOriginalFileReceiveSupport.WaveAndAlac,
            _ => AudioOriginalFileReceiveSupport.Wave
        };
    }
    internal void Unbind(LanProductControlListener listener)
    {
        Ticket? ticket;
        lock (_gate)
        {
            if (!ReferenceEquals(_binding?.Listener, listener)) return;
            _binding = null; ticket = _current is { IsUsb: false } ? _current : null;
        }
        ticket?.Cancel();
    }
    internal Ticket Register(AudioOriginalFileAdmission admission)
    {
        admission.RequireCurrent();
        lock (_gate)
        {
            if (_current is not null) throw new InvalidOperationException("Another file playback owner has not released its resources.");
            if (admission.Session.IsUsb)
            {
                if (_usbDirectory is null || !admission.Session.UsbAudioReturnReady)
                    throw new InvalidOperationException("The current MAIN session has no approved USB file return.");
                return _current = new(this, null, admission, ClassicFileTransferReceiver.ValidateReceiveDirectory(_usbDirectory));
            }
            var binding = _binding ?? throw new InvalidOperationException("Original-file reception is unavailable.");
            if (!binding.Listener.IsListening || admission.Session.LocalFileTransferPort != binding.Port)
                throw new InvalidOperationException("The exact MAIN file endpoint is unavailable.");
            return _current = new(this, binding.Listener, admission, binding.Directory);
        }
    }
    private void RequireCurrent(Ticket ticket, LanProductControlListener? listener, LanProductControlSession session)
    {
        lock (_gate)
            if (!ReferenceEquals(_current, ticket) || (session.IsUsb
                ? listener is not null || !session.UsbAudioReturnReady
                : listener is null || !ReferenceEquals(_binding?.Listener, listener) || !listener.IsListening))
                throw new InvalidOperationException("The original-file route or offer changed.");
    }
    private void Remove(Ticket ticket)
    { lock (_gate) if (ReferenceEquals(_current, ticket)) _current = null; }

    // Called by the same bounded TCP listener primitive used by MAIN. This reader
    // owns exactly one metadata frame and hands the remaining stream to its ticket.
    internal async Task ReceiveAsync(TcpClient client, Func<string, LanProductControlSession> resolveSession, CancellationToken token)
    {
        var network = client.GetStream();
        var metadata = await ReadMetadataAsync(network, token).ConfigureAwait(false);
        var session = resolveSession(metadata.SenderDeviceId ?? throw new InvalidDataException("Audio file metadata has no sender."));
        var address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address ?? throw new IOException("Audio file peer address is unavailable.");
        Ticket ticket; lock (_gate) ticket = _current ?? throw new InvalidOperationException("No approved original-file offer exists.");
        try { await ticket.ReceiveAsync(session, network, metadata, address, token).ConfigureAwait(false); }
        catch (AudioOriginalFileCleanupException error) { throw new LanIncomingPeerCleanupException(ticket, error); }
    }

    private static async Task<ClassicFileMetadata> ReadMetadataAsync(Stream network, CancellationToken token)
    {
        var first = await ClassicFileTransferOperation.ReadAsync(network, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        if (first.Type != ClassicFileFrameType.Metadata) throw new InvalidDataException("An audio file connection must start with metadata.");
        var metadata = ClassicFileTransferWire.Decode<ClassicFileMetadata>(first.Payload);
        ClassicFileTransferWire.ValidateMetadata(metadata);
        return metadata;
    }

    internal sealed class Ticket
    {
        private readonly AudioOriginalFileReceiveRegistry _registry;
        private readonly LanProductControlListener? _listener;
        private Stream? _usbStream;
        internal bool IsUsb => _admission.Session.IsUsb;
        private readonly AudioOriginalFileAdmission _admission;
        private readonly string _directory;
        private readonly object _gate = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource<AudioOriginalFileArtifact> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _receiving, _closing;
        private AudioOriginalFileArtifact? _artifact;
        private AudioOriginalFileCleanupException? _unreleased;
        private bool _closed, _stopDisposed;
        private int _waited;
        internal bool ReleaseConfirmed { get; private set; }
        internal bool ReceiveCancelled { get; private set; }
        internal bool HasStarted { get { lock (_gate) return _receiving is not null; } }
        internal Ticket(AudioOriginalFileReceiveRegistry registry, LanProductControlListener? listener,
            AudioOriginalFileAdmission admission, string directory)
        { _registry = registry; _listener = listener; _admission = admission; _directory = directory; }
        internal Task<AudioOriginalFileArtifact> WaitForArtifactAsync()
        {
            if (Interlocked.Exchange(ref _waited, 1) != 0) throw new InvalidOperationException("This original file already has a playback consumer.");
            return _ready.Task;
        }
        internal void RequireCurrent()
        {
            _stop.Token.ThrowIfCancellationRequested();
            _registry.RequireCurrent(this, _listener, _admission.Session); _admission.RequireCurrent();
        }
        internal Task ReceiveAsync(LanProductControlSession session, Stream network, ClassicFileMetadata metadata,
            IPAddress address, CancellationToken token)
        {
            RequireCurrent();
            if (IsUsb || !ReferenceEquals(session, _admission.Session)) throw new InvalidDataException("The file came from a different MAIN owner.");
            // Invalid metadata cannot poison the pending approved offer.
            _admission.ValidateIncomingMetadata(metadata, address);
            return StartAsync(scope => _admission.ReceiveAsync(network, metadata, address, _directory, scope), token);
        }
        internal void StartUsbReturn(ushort port, CancellationToken token)
        {
            RequireCurrent();
            if (!IsUsb || port == 0) throw new InvalidDataException("No approved USB audio route.");
            // Both the worker and CloseAsync observe the producer through the
            // ticket, even if the stream closes during the bounded cable open.
            _ = StartAsync(async scope =>
            {
                _usbStream = await _admission.OpenUsbAsync(port, scope).ConfigureAwait(false);
                scope.ThrowIfCancellationRequested(); RequireCurrent();
                var metadata = await ReadMetadataAsync(_usbStream, scope).ConfigureAwait(false);
                return await _admission.ReceiveUsbAsync(_usbStream, metadata, _directory, scope).ConfigureAwait(false);
            }, token);
        }
        private Task StartAsync(Func<CancellationToken, Task<AudioOriginalFileArtifact>> receive, CancellationToken token)
        {
            lock (_gate)
            {
                if (_closed || _receiving is not null) throw new InvalidOperationException("This original-file producer is already claimed or closed.");
                return _receiving = ReceiveCoreAsync(receive, token);
            }
        }
        private async Task ReceiveCoreAsync(Func<CancellationToken, Task<AudioOriginalFileArtifact>> receive, CancellationToken token)
        {
            await Task.Yield();
            using var scope = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
            try
            {
                Exception? failure = null;
                try
                {
                    RequireCurrent();
                    _artifact = await receive(scope.Token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    if (error is AudioOriginalFileCleanupException cleanup) _unreleased = cleanup;
                    failure = error;
                }
                if (_usbStream is not null)
                {
                    try { await _usbStream.DisposeAsync().ConfigureAwait(false); _usbStream = null; }
                    catch (Exception cleanup) when (failure is not null) { throw new AggregateException(failure, cleanup); }
                }
                if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                scope.Token.ThrowIfCancellationRequested(); RequireCurrent();
                _ready.TrySetResult(_artifact ?? throw new InvalidDataException("Missing verified private audio file."));
            }
            catch (Exception error) { _ready.TrySetException(error); throw; }
        }
        internal void Cancel()
        {
            lock (_gate)
            {
                // Unbind may retain this ticket just before Close removes it.
                // Synchronize cancellation with CTS disposal; a released owner is inert.
                if (_stopDisposed) return;
                _stop.Cancel(); _ready.TrySetCanceled(_stop.Token);
            }
        }
        internal Task CloseAsync()
        {
            lock (_gate) { _closed = true; return _closing ??= CloseCoreAsync(); }
        }
        private async Task CloseCoreAsync()
        {
            await Task.Yield();
            var failures = new List<Exception>();
            try { Cancel(); } catch (Exception error) { failures.Add(error); }
            Task? receiving; lock (_gate) receiving = _receiving;
            if (receiving is not null)
            {
                try { await receiving.ConfigureAwait(false); }
                catch (OperationCanceledException error) when (error.InnerException is null && _stop.IsCancellationRequested)
                { ReceiveCancelled = true; }
                catch (Exception error) { failures.Add(error); }
            }
            if (_unreleased is not null && !failures.Contains(_unreleased)) failures.Add(_unreleased);
            if (_artifact is not null)
                try { await _artifact.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { failures.Add(error); }
            ReleaseConfirmed = _usbStream is null && _unreleased is null && (_artifact is null || _artifact.IsReleased);
            if (ReleaseConfirmed)
            {
                lock (_gate) { _stop.Dispose(); _stopDisposed = true; }
                _registry.Remove(this);
            }
            if (failures.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures.Count > 1) throw new AggregateException("Original-file reception and cleanup reported failures.", failures);
        }
    }
}
