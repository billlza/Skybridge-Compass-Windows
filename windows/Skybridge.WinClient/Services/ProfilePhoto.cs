using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Skybridge.WinClient.Services;

internal static class ProfilePhoto
{
    // Re-encode only the visible pixels. A filename, EXIF or original location must
    // never be copied into the public profile object.
    internal static async Task<byte[]> EncodeAsync(string path, int byteLimit, CancellationToken token)
    {
        var file = await StorageFile.GetFileFromPathAsync(path).AsTask(token);
        using var input = await file.OpenReadAsync().AsTask(token);
        if (input.Size is 0 or > 12 * 1024 * 1024) throw new InvalidDataException("Unsupported photo size.");
        var decoder = await BitmapDecoder.CreateAsync(input).AsTask(token);
        if ((decoder.DecoderInformation.CodecId != BitmapDecoder.JpegDecoderId &&
             decoder.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId) ||
            decoder.FrameCount != 1 || decoder.PixelWidth == 0 || decoder.PixelHeight == 0 ||
            (ulong)decoder.PixelWidth * decoder.PixelHeight > 32UL * 1024 * 1024)
            throw new InvalidDataException("Choose a still JPEG or PNG photo.");

        var ratio = Math.Min(1.0, 768.0 / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        using var image = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            new BitmapTransform
            {
                ScaledWidth = Math.Max(1, (uint)Math.Round(decoder.PixelWidth * ratio)),
                ScaledHeight = Math.Max(1, (uint)Math.Round(decoder.PixelHeight * ratio)),
                InterpolationMode = BitmapInterpolationMode.Fant
            }, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output).AsTask(token);
        encoder.SetSoftwareBitmap(image);
        await encoder.FlushAsync().AsTask(token);
        if (output.Size == 0 || output.Size > (ulong)byteLimit) throw new InvalidDataException("Photo exceeds the upload limit.");
        using var reader = new DataReader(output.GetInputStreamAt(0));
        var size = checked((uint)output.Size);
        if (await reader.LoadAsync(size).AsTask(token) != size) throw new EndOfStreamException("Incomplete encoded photo.");
        var jpeg = new byte[size];
        reader.ReadBytes(jpeg);
        return jpeg;
    }
}
