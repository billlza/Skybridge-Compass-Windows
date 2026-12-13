using ZXing;

namespace Skybridge.WinClient.Services;

// Feed the same bounded, top-down pixel format from the Windows image decoder
// and the camera. Never follow a URL or select one of several invitations.
internal static class QrFrameReader
{
    internal const int MaximumSide = 2048;
    internal static string? Read(byte[] bgra, int width, int height, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (width is <= 0 or > MaximumSide || height is <= 0 or > MaximumSide ||
            bgra.Length != checked(width * height * 4))
            throw new InvalidDataException("Invalid QR picture dimensions.");

        var reader = new BarcodeReaderGeneric
        {
            Options = new ZXing.Common.DecodingOptions
            {
                PossibleFormats = new[] { BarcodeFormat.QR_CODE },
                TryHarder = true,
                TryInverted = true
            }
        };
        var found = reader.DecodeMultiple(bgra, width, height, RGBLuminanceSource.BitmapFormat.BGRA32);
        token.ThrowIfCancellationRequested();
        if (found is not { Length: > 0 }) return null;
        if (found.Length != 1 || found[0].BarcodeFormat != BarcodeFormat.QR_CODE ||
            found[0].Text is not string link || link.Length > CurrentPathQrInvitation.MaxLinkLength ||
            !link.StartsWith(CurrentPathQrInvitation.Prefix, StringComparison.Ordinal))
            throw new InvalidDataException("Choose one SkyBridge connection QR code.");
        return link;
    }
}
