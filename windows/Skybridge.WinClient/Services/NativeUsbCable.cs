using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Skybridge.WinClient.Services;

internal sealed record UsbCableSelection(string Location, ushort Vendor, ushort Product, bool Android);
internal sealed record UsbSignedAdvertisement(string Device, string Fingerprint, string Name, string Algorithm);

/// <summary>File streams belong to the physical MAIN owner, including its
/// original device identity. A peer address cannot be supplied here.</summary>
internal interface IUsbSessionLink : IDisposable
{
    UsbSignedAdvertisement? ApplePeer { get; }
    Task<Stream> OpenAsync(ushort? filePort, CancellationToken token);
}

/// <summary>The native owner uses the system USB multiplexer or Android AOA v2.
/// It has no TCP peer address and no permission to add a paired device.</summary>
internal sealed class NativeUsbCable : IUsbSessionLink
{
    // Admission and the verified connection row must agree on every suite.
    internal static string SuiteLabel(ushort wireId) => wireId switch
    {
        WebRtcProductHandshakeCodec.SuiteXWingMldsa65 => "X-Wing",
        WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65 => "ML-KEM-768",
        WebRtcProductHandshakeCodec.SuiteMlKem768Mldsa65ForwardSecure => "ML-KEM-768-FS",
        WebRtcProductHandshakeCodec.SuiteQPeriaptPolicyBound => "Q-Periapt",
        _ => throw new InvalidDataException("USB requires a negotiated post-quantum suite.")
    };

    private const string Library = "skybridge_desktop_usb";
    private const int Maximum = 1_048_576;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false, RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true, MaxDepth = 5
    };

    private sealed class Owner : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Owner() : base(true) { }
        protected override bool ReleaseHandle() => Release(handle) == 0;
    }

    [DllImport(Library, EntryPoint = "sb_usb_start", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern Owner Start();

    [DllImport(Library, EntryPoint = "sb_usb_call", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int Call(Owner host, uint operation, ulong id, [In] byte[] request, uint length,
        [Out] byte[] output, uint capacity, [Out] byte[] error);

    [DllImport(Library, EntryPoint = "sb_usb_close", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int Close(Owner host, ulong id);

    [DllImport(Library, EntryPoint = "sb_usb_release", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int Release(IntPtr host);

    private readonly Owner _owner;
    private int _disposed;
    private static readonly byte[] EmptyInput = new byte[1];

    private NativeUsbCable()
    {
        _owner = Start();
        if (_owner.IsInvalid)
        {
            _owner.Dispose();
            throw new IOException("The native USB service could not start.");
        }
    }

    public UsbSignedAdvertisement? ApplePeer { get; private set; }
    internal string EndpointDigest { get; private set; } = "";

    internal static async Task<UsbSignedAdvertisement> InspectAppleAsync(UsbCableSelection selected, CancellationToken token)
    {
        if (selected.Android) throw new InvalidDataException("Apple discovery cannot switch accessory modes.");
        using var cable = await InspectAsync(selected, token).ConfigureAwait(false);
        return cable.ApplePeer ?? throw new InvalidDataException("No signed Apple USB advertisement.");
    }

    private static async Task<NativeUsbCable> InspectAsync(UsbCableSelection selected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var cable = new NativeUsbCable();
        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(selected, Json);
            var bytes = await cable.InvokeAsync(1, 0, payload, 4096, token).ConfigureAwait(false);
            cable.ApplePeer = JsonSerializer.Deserialize<UsbSignedAdvertisement>(bytes, Json);
            token.ThrowIfCancellationRequested();
            return cable;
        }
        catch { cable.Dispose(); throw; }
    }

    internal static async Task<NativeUsbCable> AttachAsync(UsbCableSelection selected, string deviceId,
        string expectedFingerprint, CancellationToken token)
    {
        // The preview can be stale after the dialog. Always reopen and challenge.
        var cable = await InspectAsync(selected, token).ConfigureAwait(false);
        try
        {
            RequireMatch(selected.Android, cable.ApplePeer, deviceId, expectedFingerprint);
            cable.EndpointDigest = Encoding.ASCII.GetString(await cable.InvokeAsync(3, 0,
                Encoding.UTF8.GetBytes(deviceId), 64, token).ConfigureAwait(false));
            FileTransfer.ClassicFileTransferWire.ValidateHash(cable.EndpointDigest);
            token.ThrowIfCancellationRequested();
            return cable;
        }
        catch { cable.Dispose(); throw; }
    }

    internal static bool MatchesApple(UsbSignedAdvertisement apple, string id, string fingerprint) =>
        apple.Algorithm == "ML-DSA-65" && apple.Fingerprint == fingerprint &&
        RemoteControlHandshakeBinding.CanonicalDeviceId(apple.Device) == RemoteControlHandshakeBinding.CanonicalDeviceId(id);

    internal static void RequireMatch(bool android, UsbSignedAdvertisement? apple, string id, string fingerprint)
    {
        FileTransfer.ClassicFileTransferWire.ValidateHash(fingerprint);
        var canonical = RemoteControlHandshakeBinding.CanonicalDeviceId(id);
        if (android ? apple is not null : apple is null || !MatchesApple(apple, canonical, fingerprint))
            throw new InvalidDataException("The cable identity does not match the paired device.");
    }

    internal Task<byte[]> ExchangeAsync(byte[] request, CancellationToken token) =>
        InvokeAsync(2, 15, request, 65536, token);

    public async Task<Stream> OpenAsync(ushort? filePort, CancellationToken token)
    {
        var encoded = await InvokeAsync(filePort.HasValue ? 5u : 4u, filePort ?? 0, [], 8, token).ConfigureAwait(false);
        if (encoded.Length != 8 || BinaryPrimitives.ReadUInt64LittleEndian(encoded) == 0)
            throw new InvalidDataException("The USB service did not issue a stream.");
        return new CableStream(this, BinaryPrimitives.ReadUInt64LittleEndian(encoded));
    }

    private async Task<byte[]> InvokeAsync(uint operation, ulong parameter, byte[] request, int capacity, CancellationToken token)
    {
        var buffer = new byte[capacity];
        var count = await PerformAsync(operation, parameter, request, request.Length, buffer, capacity, token).ConfigureAwait(false);
        return buffer[..count];
    }

    private async Task<int> PerformAsync(uint operation, ulong id, byte[] input, int length, byte[] output,
        int capacity, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        token.ThrowIfCancellationRequested();
        if (length < 0 || length > Maximum || length > input.Length || capacity <= 0 || capacity > Maximum || capacity > output.Length)
            throw new InvalidDataException("USB buffer bounds are invalid.");
        // A cancelled read or write retires only that logical stream. Cancelling
        // bootstrap or open retires the attempt, including any outstanding control I/O.
        using var cancel = token.Register(() => Interrupt(operation is 6 or 7 ? id : 0));
        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var error = new byte[1024];
            int count = Call(_owner, operation, id, length == 0 ? EmptyInput : input, checked((uint)length),
                output, checked((uint)capacity), error);
            token.ThrowIfCancellationRequested();
            if (count < 0)
            {
                var end = Array.IndexOf(error, (byte)0);
                var detail = Encoding.UTF8.GetString(error.AsSpan(0, end < 0 ? error.Length : end));
                throw new IOException("USB: " + (detail.Length > 0 ? detail : "operation failed"));
            }
            if ((operation == 7 && count != length) || (operation != 7 && count > capacity))
                throw new IOException("Invalid USB byte count.");
            return count;
        }, token).ConfigureAwait(false);
    }

    private void Interrupt(ulong id)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            if (Close(_owner, id) != 0) throw new IOException("USB stream shutdown failed.");
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0) { return; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { if (Close(_owner, 0) != 0) throw new IOException("USB link shutdown failed."); }
        finally { _owner.Dispose(); }
    }

    private sealed class CableStream(NativeUsbCable owner, ulong id) : Stream
    {
        private int _closed;
        public override bool CanRead => _closed == 0;
        public override bool CanWrite => _closed == 0;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() => ObjectDisposedException.ThrowIf(_closed != 0, this); // Every native write includes a flush.
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use cancellable USB reads.");
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use cancellable USB writes.");

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_closed != 0, this);
            if (buffer.IsEmpty) return 0;
            int size = Math.Min(Maximum, buffer.Length);
            var bytes = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                var count = await owner.PerformAsync(6, id, EmptyInput, 0, bytes, size, cancellationToken).ConfigureAwait(false);
                bytes.AsMemory(0, count).CopyTo(buffer);
                return count;
            }
            finally { ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_closed != 0, this);
            if (buffer.IsEmpty) return;
            var bytes = ArrayPool<byte>.Shared.Rent(Math.Min(Maximum, buffer.Length));
            try
            {
                while (!buffer.IsEmpty)
                {
                    var size = Math.Min(Maximum, buffer.Length);
                    buffer[..size].CopyTo(bytes);
                    await owner.PerformAsync(7, id, bytes, size, new byte[1], 1, cancellationToken).ConfigureAwait(false);
                    buffer = buffer[size..];
                }
            }
            finally { ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _closed, 1) == 0) owner.Interrupt(id);
            base.Dispose(disposing);
        }
    }
}
