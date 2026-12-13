using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Channels;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage;

namespace Skybridge.WinClient.Services;

internal static class QrCapture
{
    private const long MaxImageBytes = 16 * 1024 * 1024;

    private static BitmapSize Fit(uint width, uint height, int maxSide)
    {
        if (width is 0 or > 8192 || height is 0 or > 8192 || (long)width * height > 24_000_000)
            throw new InvalidDataException("Unsupported QR image dimensions.");
        var scale = Math.Min(1d, maxSide / (double)Math.Max(width, height));
        return new BitmapSize
        {
            Width = Math.Max(1u, (uint)(scale * width)),
            Height = Math.Max(1u, (uint)(scale * height))
        };
    }

    internal static async Task<string> OpenImageAsync(string path, CancellationToken token)
    {
        var file = await StorageFile.GetFileFromPathAsync(path).AsTask(token);
        using var input = await file.OpenReadAsync().AsTask(token);
        if (input.Size is 0 or > MaxImageBytes) throw new InvalidDataException("QR image size limit.");
        var decoder = await BitmapDecoder.CreateAsync(input).AsTask(token);
        var type = decoder.DecoderInformation.CodecId;
        if (decoder.FrameCount != 1 || (type != BitmapDecoder.PngDecoderId && type != BitmapDecoder.JpegDecoderId &&
            type != BitmapDecoder.BmpDecoderId))
            throw new InvalidDataException("Expected a single PNG, JPEG or BMP image.");

        var size = Fit(decoder.PixelWidth, decoder.PixelHeight, QrFrameReader.MaximumSide);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform { ScaledWidth = size.Width, ScaledHeight = size.Height },
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(token);
        return await ReadAsync(bitmap, token) ?? throw new InvalidDataException("No QR code in the selected image.");
    }

    private static async Task<string?> ReadAsync(SoftwareBitmap bitmap, CancellationToken token)
    {
        int width = bitmap.PixelWidth;
        int height = bitmap.PixelHeight;
        if (width is < 1 or > QrFrameReader.MaximumSide || height is < 1 or > QrFrameReader.MaximumSide ||
            bitmap.BitmapPixelFormat != BitmapPixelFormat.Bgra8)
            throw new InvalidDataException("Invalid decoded image.");
        var pixels = new byte[checked(width * height * 4)];
        try
        {
            bitmap.CopyToBuffer(pixels.AsBuffer());
            return await Task.Run(() => QrFrameReader.Read(pixels, width, height, token), token);
        }
        finally { Array.Clear(pixels); }
    }

    private static bool VideoSource(MediaFrameSourceInfo source) =>
        source.SourceKind == MediaFrameSourceKind.Color &&
        source.MediaStreamType is MediaStreamType.VideoPreview or MediaStreamType.VideoRecord;

    internal static async Task<MediaFrameSourceGroup[]> CamerasAsync(CancellationToken token) =>
        (await MediaFrameSourceGroup.FindAllAsync().AsTask(token)).Where(group => group.SourceInfos.Any(VideoSource)).ToArray();

    // Capture only while the foreground dialog owns the scan. The arrival
    // callback carries no image. Slow decoding drops notifications, not memory.
    internal static async Task<string> ReadCameraAsync(MediaFrameSourceGroup group,
        Func<SoftwareBitmap, Task> display, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var camera = new MediaCapture();
        await camera.InitializeAsync(new MediaCaptureInitializationSettings
        {
            SourceGroup = group,
            StreamingCaptureMode = StreamingCaptureMode.Video,
            SharingMode = MediaCaptureSharingMode.SharedReadOnly,
            MemoryPreference = MediaCaptureMemoryPreference.Cpu
        }).AsTask(token);
        var source = camera.FrameSources.Values.Where(s => VideoSource(s.Info))
            .OrderByDescending(s => s.Info.MediaStreamType == MediaStreamType.VideoPreview).FirstOrDefault()
            ?? throw new InvalidOperationException("The selected camera has no color frames.");
        var format = source.CurrentFormat.VideoFormat;
        var size = Fit(format.Width, format.Height, 1280);
        using var reader = await camera.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8, size).AsTask(token);
        var ready = Channel.CreateBounded<bool>(1);
        void Arrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args) => ready.Writer.TryWrite(true);
        reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
        reader.FrameArrived += Arrived;
        bool started = false;
        try
        {
            if (await reader.StartAsync().AsTask(token) != MediaFrameReaderStartStatus.Success)
                throw new InvalidOperationException("The selected camera cannot deliver a preview.");
            started = true;
            while (true)
            {
                await ready.Reader.ReadAsync(token);
                token.ThrowIfCancellationRequested();
                using var frame = reader.TryAcquireLatestFrame();
                using var raw = frame?.VideoMediaFrame?.SoftwareBitmap;
                if (raw is null) continue;
                using var bitmap = SoftwareBitmap.Convert(raw, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                await display(bitmap);
                if (await ReadAsync(bitmap, token) is { } link) return link;
                await Task.Delay(100, token);
            }
        }
        finally
        {
            reader.FrameArrived -= Arrived;
            ready.Writer.TryComplete();
            if (started)
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                await reader.StopAsync().AsTask(stop.Token);
            }
        }
    }
}
