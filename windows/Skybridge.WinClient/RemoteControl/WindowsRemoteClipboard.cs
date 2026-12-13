using System.Runtime.InteropServices;
using Skybridge.WinClient.Services.RemoteControl;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Skybridge.WinClient.RemoteControl;

/// <summary>The authenticated desktop channel's UI-thread adapter. No file, rich text,
/// history, or roaming access. Never display or log the clipboard's contents.</summary>
internal sealed class WindowsRemoteClipboard(Func<Action, bool> enqueue) : IRemoteClipboardPort
{
    private const int MaxPixels = 16_777_216;
    private static readonly string[] Excluded =
    [
        "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory",
        "CanUploadToCloudClipboard", "Clipboard Viewer Ignore"
    ];

    // Do not capture the publishing closure (or its connection) in a
    // clipboard event. The package needs only this one bounded pixel stream.
    private sealed class PublishedBitmap(InMemoryRandomAccessStream image) : IDisposable
    {
        private InMemoryRandomAccessStream? _stream = image;

        internal void OnDestroyed(DataPackage sender, object args) => Dispose();

        public void Dispose() => Interlocked.Exchange(ref _stream, null)?.Dispose();
    }

    public uint Sequence => GetClipboardSequenceNumber();

    // Never export this application's own connection codes or commands as
    // follow-along data. Treat an unknown source as ineligible too.
    internal static bool IsApplicationSource()
    {
        var owner = GetClipboardOwner();
        return owner == IntPtr.Zero || GetWindowThreadProcessId(owner, out uint pid) == 0 ||
            pid == 0 || pid == Environment.ProcessId;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    public Task<RemoteClipboardPayload?> ReadAsync(uint expected, Func<bool> current, CancellationToken token) =>
        OnWindowAsync<RemoteClipboardPayload?>(async () =>
        {
            bool CanRead() => !token.IsCancellationRequested && current() && Sequence == expected;
            if (!CanRead()) return null;
            foreach (var name in Excluded)
            {
                var format = RegisterClipboardFormat(name);
                if (format == 0) throw new InvalidOperationException("Cannot check clipboard privacy flags.");
                if (IsClipboardFormatAvailable(format)) return null;
            }
            if (!CanRead()) return null;
            var content = Clipboard.GetContent();
            if (!CanRead() || content.Contains(StandardDataFormats.StorageItems) ||
                Excluded.Any(content.Contains)) return null;
            if (content.Contains(StandardDataFormats.Text))
            {
                var text = await content.GetTextAsync().AsTask(token);
                if (text.Length == 0 || !CanRead()) return null;
                if (RemoteClipboardPayload.Utf8.GetByteCount(text) > RemoteClipboardPayload.MaxBytes)
                    throw new InvalidDataException("The copied text exceeds the remote clipboard limit.");
                return RemoteClipboardPayload.Create("text/plain", RemoteClipboardPayload.Utf8.GetBytes(text));
            }
            if (!content.Contains(StandardDataFormats.Bitmap)) return null;
            var reference = await content.GetBitmapAsync().AsTask(token);
            if (!CanRead()) return null;
            using var input = await reference.OpenReadAsync().AsTask(token);
            if (input.Size is 0 or > MaxPixels * 4 + 4096)
                throw new InvalidDataException("The copied bitmap is outside the input limit.");
            using var image = await DecodeAsync(input, null, token);
            using var png = await EncodeAsync(image, token);
            using var reader = new DataReader(png.GetInputStreamAt(0));
            var size = checked((uint)png.Size);
            if (await reader.LoadAsync(size).AsTask(token) != size)
                throw new EndOfStreamException("The clipboard PNG ended early.");
            if (!CanRead()) return null;
            var bytes = new byte[size];
            reader.ReadBytes(bytes);
            return RemoteClipboardPayload.Create("image/png", bytes);
        }, token);

    public Task WriteAsync(RemoteClipboardPayload payload, Func<Action, bool> commit, CancellationToken token) =>
        OnWindowAsync(async () =>
        {
            payload.Validate();
            var package = new DataPackage();
            bool Publish() => commit(() =>
            {
                token.ThrowIfCancellationRequested();
                var options = new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false };
                if (!Clipboard.SetContentWithOptions(package, options))
                    throw new IOException("Windows declined the clipboard update.");
            });

            if (payload.IsText)
            {
                // Even a URI list remains inert text. Do not resolve paths or request files.
                package.SetText(RemoteClipboardPayload.Utf8.GetString(payload.Data));
                return Publish();
            }

            using var input = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(input.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(payload.Data);
                if (await writer.StoreAsync().AsTask(token) != payload.Data.Length)
                    throw new IOException("The clipboard image was not fully staged.");
            }
            input.Seek(0);
            var codec = payload.MimeType switch
            {
                "image/png" => BitmapDecoder.PngDecoderId,
                "image/jpeg" => BitmapDecoder.JpegDecoderId,
                "image/tiff" => BitmapDecoder.TiffDecoderId,
                _ => throw new InvalidDataException("Unsupported clipboard bitmap.")
            };
            using var image = await DecodeAsync(input, codec, token);
            // Re-encode pixels only, without custom metadata or trailing content.
            // SetBitmap publishes a deferred stream reference. The clipboard
            // may open it many times after this method returns. Transfer its
            // lifetime to this DataPackage only after Windows accepts it.
            var png = await EncodeAsync(image, token);
            var owner = new PublishedBitmap(png);
            var published = false;
            try
            {
                package.SetBitmap(RandomAccessStreamReference.CreateFromStream(png));
                package.Destroyed += owner.OnDestroyed;
                published = Publish();
                return published;
            }
            finally
            {
                if (!published) owner.Dispose();
            }
        }, token);

    private static async Task<SoftwareBitmap> DecodeAsync(IRandomAccessStream input, Guid? codec, CancellationToken token)
    {
        var decoder = codec is { } id
            ? await BitmapDecoder.CreateAsync(id, input).AsTask(token)
            : await BitmapDecoder.CreateAsync(input).AsTask(token);
        if (decoder.FrameCount != 1 || decoder.PixelWidth is 0 or > 16384 || decoder.PixelHeight is 0 or > 16384 ||
            (ulong)decoder.PixelWidth * decoder.PixelHeight > MaxPixels)
            throw new InvalidDataException("Clipboard images must be a single bounded frame.");
        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied).AsTask(token);
    }

    private static async Task<InMemoryRandomAccessStream> EncodeAsync(SoftwareBitmap bitmap, CancellationToken token)
    {
        var output = new InMemoryRandomAccessStream();
        try
        {
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output).AsTask(token);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync().AsTask(token);
            if (output.Size is 0 or > RemoteClipboardPayload.MaxBytes)
                throw new InvalidDataException("The encoded image exceeds the remote clipboard limit.");
            output.Seek(0);
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private async Task<T> OnWindowAsync<T>(Func<Task<T>> action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pending = token.Register(() => completion.TrySetCanceled(token));
        if (!enqueue(async () =>
        {
            if (completion.Task.IsCompleted) return;
            try
            {
                token.ThrowIfCancellationRequested();
                var result = await action();
                if (!completion.TrySetResult(result) && result is IDisposable unused) unused.Dispose();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { completion.TrySetCanceled(token); }
            catch (Exception error) { completion.TrySetException(error); }
        })) throw new InvalidOperationException("The desktop window is no longer available for clipboard sharing.");
        return await completion.Task.ConfigureAwait(false);
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RegisterClipboardFormat(string format);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);
}
