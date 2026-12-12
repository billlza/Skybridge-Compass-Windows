using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using static Skybridge.WinClient.Services.Audio.AudioOutputNativeMetadata;

namespace Skybridge.WinClient.Services.Audio;

// Every call, including Dispose, belongs on the same dedicated worker thread.
// This class never changes the endpoint's shared mix format or system volume.
[SupportedOSPlatform("windows")]
internal sealed class WindowsPcmDevice : IExactPcmDevice
{
    private static readonly Guid EnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid EnumeratorInterface = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid AudioClientInterface = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid RenderClientInterface = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly Guid AudioClockInterface = new("CD63314F-3FBA-4A1B-812C-EF96358728E7");
    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private IMMDeviceEnumerator? _enumerator;
    private IMMDevice? _device;
    private bool _comInitialized;
    private bool _disposed;
    private AggregateException? _cleanupFailure;

    private WindowsPcmDevice() { }

    // Read-only active render endpoints. Run the whole synchronous call on one worker;
    // it neither reads a default endpoint nor activates an audio client or probes formats.
    internal static IReadOnlyList<AudioOutputEndpoint> ReadOutputs(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Audio endpoint enumeration requires Windows.");
        return AudioOutputCatalog.Read(() => OutputEnumeration.Open(cancellationToken), cancellationToken);
    }

    public static WindowsPcmDevice Open(string endpointId)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("WASAPI requires Windows.");
        if (string.IsNullOrWhiteSpace(endpointId) || endpointId.Length > 32768)
            throw new ArgumentException("An explicit output endpoint ID is required.", nameof(endpointId));
        var owner = new WindowsPcmDevice();
        try
        {
            ExactPcmOutput.RequireSuccess(CoInitializeEx(IntPtr.Zero, 0), "initialize output COM apartment");
            owner._comInitialized = true; // S_FALSE still requires CoUninitialize.
            var classId = EnumeratorClass;
            var interfaceId = EnumeratorInterface;
            ExactPcmOutput.RequireSuccess(CoCreateInstance(ref classId, IntPtr.Zero, 23,
                ref interfaceId, out var enumerator), "create output endpoint enumerator");
            owner._enumerator = enumerator;
            ExactPcmOutput.RequireSuccess(enumerator.GetDevice(endpointId, out var device), "resolve selected output endpoint");
            owner._device = device;
            return owner;
        }
        catch (Exception failure)
        {
            try { owner.Dispose(); }
            catch (Exception cleanup) { throw new ExactPcmOpenCleanupException([failure, cleanup], owner, null); }
            throw;
        }
    }

    public IExactPcmClient Activate(AudioPcmMode mode)
    {
        RequireThread(_threadId);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var device = _device ?? throw new InvalidOperationException("Output device is not open.");
        int shareMode = mode switch
        {
            AudioPcmMode.Strict => 1, // AUDCLNT_SHAREMODE_EXCLUSIVE
            AudioPcmMode.SystemMixer => 0, // AUDCLNT_SHAREMODE_SHARED
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        var interfaceId = AudioClientInterface;
        ExactPcmOutput.RequireSuccess(device.Activate(ref interfaceId, 23, IntPtr.Zero,
            out var instance), "activate PCM output client");
        try { return new Client((IAudioClient)instance, shareMode); }
        catch (Exception failure)
        {
            try { Marshal.ReleaseComObject(instance); }
            catch (Exception cleanup) { throw new AggregateException("Client activation and release failed.", failure, cleanup); }
            throw;
        }
    }

    public void Dispose()
    {
        RequireThread(_threadId);
        if (_disposed)
        {
            if (_cleanupFailure is not null) throw _cleanupFailure;
            return;
        }
        _disposed = true;
        var errors = new List<Exception>();
        if (_device is not null) ExactPcmOutput.Attempt(() => { Marshal.ReleaseComObject(_device); _device = null; }, errors);
        if (_enumerator is not null) ExactPcmOutput.Attempt(() => { Marshal.ReleaseComObject(_enumerator); _enumerator = null; }, errors);
        if (_comInitialized) CoUninitialize();
        _comInitialized = false;
        if (errors.Count > 0)
        {
            _cleanupFailure = new AggregateException("Output device release is unconfirmed.", errors);
            throw _cleanupFailure;
        }
    }

    private sealed class Client(IAudioClient audio, int shareMode) : IExactPcmClient
    {
        private readonly int _threadId = Environment.CurrentManagedThreadId;
        private ProgressTimer? _progressTimer;
        private WaitHandle[]? _waitHandles;
        private object? _renderObject;
        private IExactPcmPacketPort? _packetPort;
        private object? _clockObject;
        private ulong _clockFrequency;
        private IntPtr _mmcss;
        private bool _startAttempted;
        private bool _disposed;
        private AggregateException? _cleanupFailure;
        private ExactPcmFormat? _format;
        private uint _bufferFrames;

        private void RequireCurrentMix(ExactPcmFormat format)
        {
            // IsFormatSupported may accept other representations. Admit only the
            // current WAVEFORMATEXTENSIBLE mix with a matching speaker layout.
            ExactPcmOutput.RequireSOk(audio.GetMixFormat(out var mix), "query the current output mix");
            if (mix == IntPtr.Zero) throw new InvalidDataException("Output returned no mix format.");
            try
            {
                if (Marshal.ReadInt16(mix, 0) != unchecked((short)0xFFFE) || Marshal.ReadInt16(mix, 16) != 22)
                    throw new InvalidDataException("The current mix has no complete speaker layout.");
                var bytes = new byte[40];
                Marshal.Copy(mix, bytes, 0, bytes.Length);
                format.RequireSystemMix(bytes);
            }
            finally { Marshal.FreeCoTaskMem(mix); }
        }

        public int IsExactFormatSupported(ExactPcmFormat format)
        {
            Check();
            // WASAPI requires an out-pointer in shared mode. Reject S_FALSE and
            // release its closest match instead of substituting another format.
            if (shareMode == 1) return WithFormat(format, pointer => audio.IsFormatSupported(shareMode, pointer, IntPtr.Zero));
            RequireCurrentMix(format);
            var result = Marshal.AllocCoTaskMem(IntPtr.Size);
            try
            {
                Marshal.WriteIntPtr(result, IntPtr.Zero);
                return WithFormat(format, pointer => audio.IsFormatSupported(shareMode, pointer, result));
            }
            finally
            {
                var closest = Marshal.ReadIntPtr(result);
                if (closest != IntPtr.Zero) Marshal.FreeCoTaskMem(closest);
                Marshal.FreeCoTaskMem(result);
            }
        }

        public int Initialize(ExactPcmFormat format, long bufferDuration100Nanoseconds)
        {
            Check();
            // Use the selected mode and default period. Shared mode permits the OS mixer.
            // Never enable AUTOCONVERTPCM, SRC_DEFAULT_QUALITY, LOOPBACK or offload.
            var result = WithFormat(format, pointer => audio.Initialize(shareMode, 0,
                bufferDuration100Nanoseconds, 0, pointer, IntPtr.Zero));
            if (result == 0)
            {
                if (shareMode == 0) RequireCurrentMix(format);
                _format = format;
            }
            return result;
        }

        public uint GetBufferFrames()
        {
            Check();
            ExactPcmOutput.RequireSOk(audio.GetBufferSize(out var frames), "query PCM buffer size");
            _bufferFrames = frames;
            return frames;
        }

        public int GetStreamLatency(out long latency100Nanoseconds)
        {
            Check();
            return audio.GetStreamLatency(out latency100Nanoseconds);
        }

        public void Prepare()
        {
            Check();
            if (_renderObject is not null) throw new InvalidOperationException("Render client is already prepared.");
            if (_format is null || _bufferFrames == 0) throw new InvalidOperationException("Output format and buffer are not initialized.");
            var interfaceId = RenderClientInterface;
            ExactPcmOutput.RequireSOk(audio.GetService(ref interfaceId, out var render), "obtain render client");
            _renderObject = render;
            if (render is not IAudioRenderClient renderer) throw new InvalidCastException("Endpoint did not return an audio render client.");
            _packetPort = new PacketPort(renderer);
            interfaceId = AudioClockInterface;
            ExactPcmOutput.RequireSOk(audio.GetService(ref interfaceId, out var clock), "obtain output clock");
            _clockObject = clock;
            if (clock is not IAudioClock clockClient) throw new InvalidCastException("Endpoint did not return an audio clock.");
            ExactPcmOutput.RequireSOk(clockClient.GetFrequency(out _clockFrequency), "query output device clock frequency");
            if (_clockFrequency == 0) throw new InvalidDataException("Output device clock frequency is zero.");
            _progressTimer = new ProgressTimer();
            _waitHandles = [_progressTimer, _progressTimer];
        }

        public uint GetQueuedFrames()
        {
            Check();
            ExactPcmOutput.RequireSOk(audio.GetCurrentPadding(out var queued), "read queued output frames");
            return queued;
        }
        public int GetClockPosition(out ulong position, out ulong frequency)
        {
            Check();
            var clock = _clockObject as IAudioClock ?? throw new InvalidOperationException("Output clock is not prepared.");
            frequency = _clockFrequency;
            return clock.GetPosition(out position, IntPtr.Zero);
        }

        public void Submit(byte[] bytes, int offset, int count, uint frames)
        {
            Check();
            var packet = _packetPort ?? throw new InvalidOperationException("Render client is not prepared.");
            // Validate before acquiring a native packet. No allocation, cancellation or await while held.
            ArgumentNullException.ThrowIfNull(bytes);
            var format = _format ?? throw new InvalidOperationException("Output format is not initialized.");
            ExactPcmPacketBounds.Validate(bytes.Length, offset, count, frames, _bufferFrames, format.BytesPerFrame);
            var queued = GetQueuedFrames();
            if (queued > _bufferFrames || frames > _bufferFrames - queued)
                throw new InvalidOperationException("The selected output endpoint has insufficient writable space.");
            ExactPcmPacketWriter.Write(packet, bytes, offset, count, frames);
            // Any failure stops this owner. Discarding an unsubmitted packet never counts as PCM.
        }

        public void Start()
        {
            Check();
            if (_progressTimer is null) throw new InvalidOperationException("Output pacing timer is not prepared.");
            if (_mmcss != IntPtr.Zero || _startAttempted) throw new InvalidOperationException("Output client cannot be started twice.");
            uint taskIndex = 0;
            _mmcss = AvSetMmThreadCharacteristics("Audio", ref taskIndex);
            if (_mmcss == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to register the output thread with MMCSS.");
            _startAttempted = true;
            ExactPcmOutput.RequireSOk(audio.Start(), "start PCM output");
        }

        public void WaitForProgress(TimeSpan delay, CancellationToken cancellationToken)
        {
            Check();
            if (delay <= TimeSpan.Zero || delay > TimeSpan.FromMilliseconds(5)) throw new ArgumentOutOfRangeException(nameof(delay));
            var timer = _progressTimer ?? throw new InvalidOperationException("Output pacing timer is not prepared.");
            cancellationToken.ThrowIfCancellationRequested();
            var handles = _waitHandles ?? throw new InvalidOperationException("Render wait is not prepared.");
            handles[0] = cancellationToken.WaitHandle;
            handles[1] = timer;
            timer.Schedule(delay);
            var result = WaitHandle.WaitAny(handles, delay + TimeSpan.FromMilliseconds(250));
            if (result == 0) throw new OperationCanceledException(cancellationToken);
            if (result == WaitHandle.WaitTimeout) throw new TimeoutException("The output pacing timer did not signal.");
            cancellationToken.ThrowIfCancellationRequested();
        }

        public void Stop()
        {
            Check();
            if (!_startAttempted) return;
            ExactPcmOutput.RequireStopped(audio.Stop());
            _startAttempted = false;
        }

        public void Dispose()
        {
            RequireThread(_threadId);
            if (_disposed)
            {
                if (_cleanupFailure is not null) throw _cleanupFailure;
                return;
            }
            var errors = new List<Exception>();
            ExactPcmOutput.Attempt(Stop, errors);
            _disposed = true;
            if (_mmcss != IntPtr.Zero)
            {
                if (!AvRevertMmThreadCharacteristics(_mmcss))
                    errors.Add(new Win32Exception(Marshal.GetLastWin32Error(), "Unable to revert output MMCSS registration."));
                else _mmcss = IntPtr.Zero;
            }
            if (_renderObject is not null) ExactPcmOutput.Attempt(() => { Marshal.ReleaseComObject(_renderObject); _renderObject = null; _packetPort = null; }, errors);
            if (_clockObject is not null) ExactPcmOutput.Attempt(() => { Marshal.ReleaseComObject(_clockObject); _clockObject = null; }, errors);
            ExactPcmOutput.Attempt(() => Marshal.ReleaseComObject(audio), errors);
            if (_progressTimer is not null)
                ExactPcmOutput.Attempt(() => { _progressTimer.Dispose(); _progressTimer = null; _waitHandles = null; }, errors);
            if (errors.Count > 0)
            {
                _cleanupFailure = new AggregateException("PCM output client release is unconfirmed.", errors);
                throw _cleanupFailure;
            }
        }

        private void Check()
        {
            RequireThread(_threadId);
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
    }

    private sealed class PacketPort(IAudioRenderClient render) : IExactPcmPacketPort
    {
        public IntPtr Acquire(uint frames)
        {
            ExactPcmOutput.RequireSOk(render.GetBuffer(frames, out var buffer), "obtain PCM render buffer");
            return buffer;
        }
        public void Copy(byte[] bytes, int offset, IntPtr destination, int count) => Marshal.Copy(bytes, offset, destination, count);
        public void Release(uint frames) => ExactPcmOutput.RequireSOk(render.ReleaseBuffer(frames, 0),
            frames == 0 ? "discard an unsubmitted render packet" : "submit exact source frame packet");
    }

    private sealed class ProgressTimer : WaitHandle
    {
        internal ProgressTimer()
        {
            // HIGH_RESOLUTION; SYNCHRONIZE | TIMER_MODIFY_STATE. No global timer-resolution change.
            var handle = CreateWaitableTimerEx(IntPtr.Zero, null, 0x00000002, 0x00100002);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error(); handle.Dispose();
                throw new Win32Exception(error, "Unable to create the output pacing timer.");
            }
            SafeWaitHandle = handle;
        }
        internal void Schedule(TimeSpan delay)
        {
            long due = -delay.Ticks;
            if (!SetWaitableTimer(SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to schedule output pacing.");
        }
    }

    private static int WithFormat(ExactPcmFormat format, Func<IntPtr, int> call)
    {
        var bytes = format.ToWaveFormatExtensible();
        var memory = Marshal.AllocCoTaskMem(bytes.Length);
        try { Marshal.Copy(bytes, 0, memory, bytes.Length); return call(memory); }
        finally { Marshal.FreeCoTaskMem(memory); }
    }

    private static void RequireThread(int threadId)
    {
        if (Environment.CurrentManagedThreadId != threadId)
            throw new InvalidOperationException("Native audio resources must remain on their owning thread.");
    }

    private sealed class OutputEnumeration : IAudioOutputCatalogEnumeration
    {
        private readonly int _threadId = Environment.CurrentManagedThreadId;
        private IMMDeviceEnumerator? _enumerator;
        private IMMDeviceCollection? _collection;
        private bool _initialized, _disposed;
        private Exception? _cleanupFailure;
        internal static IAudioOutputCatalogEnumeration Open(CancellationToken cancellationToken)
        {
            var owner = new OutputEnumeration();
            try
            {
                ExactPcmOutput.RequireSuccess(CoInitializeEx(IntPtr.Zero, 0), "initialize output catalog COM apartment");
                owner._initialized = true;
                cancellationToken.ThrowIfCancellationRequested();
                var classId = EnumeratorClass; var interfaceId = EnumeratorInterface;
                ExactPcmOutput.RequireSOk(CoCreateInstance(ref classId, IntPtr.Zero, 23, ref interfaceId, out owner._enumerator), "create output catalog enumerator");
                cancellationToken.ThrowIfCancellationRequested();
                ExactPcmOutput.RequireSOk((owner._enumerator ?? throw new InvalidDataException("Native output enumerator is null.")).EnumAudioEndpoints(0, 1, out owner._collection), "enumerate active render endpoints");
                cancellationToken.ThrowIfCancellationRequested();
                return owner;
            }
            catch (Exception failure)
            {
                try { owner.Dispose(); }
                catch (Exception cleanup) { throw new AudioOutputCatalogCleanupException([failure, cleanup], [owner]); }
                throw;
            }
        }
        public uint GetCount()
        {
            RequireThread(_threadId); ObjectDisposedException.ThrowIf(_disposed, this);
            ExactPcmOutput.RequireSOk((_collection ?? throw new InvalidOperationException("No output collection.")).GetCount(out uint count), "count active render endpoints");
            return count;
        }
        public IAudioOutputCatalogEndpoint GetEndpoint(uint index)
        {
            RequireThread(_threadId); ObjectDisposedException.ThrowIf(_disposed, this);
            return OutputEndpoint.Open(_collection ?? throw new InvalidOperationException("No output collection."), index);
        }
        public void Dispose()
        {
            RequireThread(_threadId);
            if (_disposed) { if (_cleanupFailure is not null) throw _cleanupFailure; return; }
            _disposed = true; var errors = new List<Exception>();
            if (_collection is not null) ExactPcmOutput.Attempt(() => { Marshal.ReleaseComObject(_collection); _collection = null; }, errors);
            if (_enumerator is not null) ExactPcmOutput.Attempt(() => { Marshal.ReleaseComObject(_enumerator); _enumerator = null; }, errors);
            if (_initialized) ExactPcmOutput.Attempt(() => { CoUninitialize(); _initialized = false; }, errors);
            if (errors.Count != 0) { _cleanupFailure = new AggregateException("Output catalog COM release is unconfirmed.", errors); throw _cleanupFailure; }
        }
    }

    private sealed class OutputEndpoint : IAudioOutputCatalogEndpoint
    {
        private readonly int _threadId = Environment.CurrentManagedThreadId;
        private IMMDevice? _device;
        private IPropertyStore? _properties;
        private IntPtr _id;
        private OutputPropertyVariant _name;
        private bool _idRead, _nameRead, _clearName, _disposed;
        private Exception? _cleanupFailure;
        internal static OutputEndpoint Open(IMMDeviceCollection collection, uint index)
        {
            var owner = new OutputEndpoint();
            try { ExactPcmOutput.RequireSOk(collection.Item(index, out owner._device), "read active output endpoint"); return owner; }
            catch (Exception failure)
            {
                try { owner.Dispose(); }
                catch (Exception cleanup) { throw new AudioOutputCatalogCleanupException([failure, cleanup], [owner]); }
                throw;
            }
        }
        public string ReadId()
        {
            RequireThread(_threadId); ObjectDisposedException.ThrowIf(_disposed, this);
            if (_idRead) throw new InvalidOperationException("Endpoint ID is read once per enumeration owner.");
            _idRead = true;
            ExactPcmOutput.RequireSOk((_device ?? throw new InvalidOperationException("No output endpoint.")).GetId(out _id), "read selected output endpoint ID");
            return ReadBoundedOutputString(_id, AudioOutputEndpoint.MaximumEndpointIdCharacters);
        }
        public AudioOutputName ReadName()
        {
            RequireThread(_threadId); ObjectDisposedException.ThrowIf(_disposed, this);
            if (_nameRead) throw new InvalidOperationException("Endpoint name is read once per enumeration owner.");
            _nameRead = true;
            ExactPcmOutput.RequireSOk((_device ?? throw new InvalidOperationException("No output endpoint.")).OpenPropertyStore(0, out _properties), "open read-only output properties");
            var key = new OutputPropertyKey { FormatId = new("A45C254E-DF1C-4EFD-8020-67D146A850E0"), PropertyId = 14 };
            _name = default; _clearName = true;
            ExactPcmOutput.RequireSOk((_properties ?? throw new InvalidOperationException("No output property store.")).GetValue(ref key, out _name), "read output friendly name");
            string? value = _name.Type == 31 ? ReadBoundedOutputString(_name.Value.Pointer, AudioOutputEndpoint.MaximumNameCharacters) : null;
            return AudioOutputName.FromVariant(_name.Type, value);
        }
        public void Dispose()
        {
            RequireThread(_threadId);
            if (_disposed) { if (_cleanupFailure is not null) throw _cleanupFailure; return; }
            _disposed = true; var errors = new List<Exception>();
            if (_clearName) ExactPcmOutput.Attempt(() => {
                ExactPcmOutput.RequireSOk(PropVariantClear(ref _name), "clear output friendly-name value"); _clearName = false;
            }, errors);
            if (_id != IntPtr.Zero) ExactPcmOutput.Attempt(() => { Marshal.FreeCoTaskMem(_id); _id = IntPtr.Zero; }, errors);
            if (_properties is not null) ExactPcmOutput.Attempt(() => { Marshal.ReleaseComObject(_properties); _properties = null; }, errors);
            if (_device is not null) ExactPcmOutput.Attempt(() => { Marshal.ReleaseComObject(_device); _device = null; }, errors);
            if (errors.Count != 0) { _cleanupFailure = new AggregateException("Output endpoint metadata release is unconfirmed.", errors); throw _cleanupFailure; }
        }
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr callback);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr callback);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore properties);
        [PreserveSig] int GetId(out IntPtr id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out OutputPropertyKey key);
        [PreserveSig] int GetValue(ref OutputPropertyKey key, out OutputPropertyVariant value);
        [PreserveSig] int SetValue(ref OutputPropertyKey key, ref OutputPropertyVariant value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint flags, long duration, long periodicity, IntPtr format, IntPtr sessionId);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, IntPtr closestFormat);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
        [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
    }

    [ComImport, Guid("CD63314F-3FBA-4A1B-812C-EF96358728E7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClock
    {
        [PreserveSig] int GetFrequency(out ulong frequency);
        [PreserveSig] int GetPosition(out ulong position, IntPtr qpcPosition);
        [PreserveSig] int GetCharacteristics(out uint characteristics);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateWaitableTimerEx(IntPtr attributes, string? name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, IntPtr completion, IntPtr context,
        [MarshalAs(UnmanagedType.Bool)] bool resume);

    [DllImport("ole32.dll", ExactSpelling = true)] private static extern int CoInitializeEx(IntPtr reserved, uint concurrencyModel);
    [DllImport("ole32.dll", ExactSpelling = true)] private static extern void CoUninitialize();
    [DllImport("ole32.dll", ExactSpelling = true)] private static extern int PropVariantClear(ref OutputPropertyVariant value);
    [DllImport("ole32.dll", ExactSpelling = true)] private static extern int CoCreateInstance(ref Guid classId, IntPtr outer, uint context, ref Guid iid, out IMMDeviceEnumerator enumerator);
    [DllImport("avrt.dll", EntryPoint = "AvSetMmThreadCharacteristicsW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AvSetMmThreadCharacteristics(string taskName, ref uint taskIndex);
    [DllImport("avrt.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);
}
