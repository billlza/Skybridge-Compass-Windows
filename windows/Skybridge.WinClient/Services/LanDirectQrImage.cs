using QRCoder;

namespace Skybridge.WinClient.Services;

/// <summary>Render the exact LAN v1 hint, including a four-module quiet zone.</summary>
internal sealed record LanDirectQrImage(byte[] Png, int Pixels)
{
    internal static LanDirectQrImage Render(string route, double scale)
    {
        if (!route.StartsWith("skybridge://lan/v1/", StringComparison.Ordinal) || route.Length > 2048)
            throw new ArgumentException("Expected a bounded LAN v1 route.", nameof(route));
        if (!double.IsFinite(scale) || scale is < .5 or > 10)
            throw new ArgumentOutOfRangeException(nameof(scale));
        using var data = QRCodeGenerator.GenerateQrCode(route, QRCodeGenerator.ECCLevel.M);
        var modules = data.ModuleMatrix.Count;
        int block = Math.Min(12, (int)Math.Floor(280 * scale / modules));
        if (block < 2) throw new InvalidOperationException("The QR code would not fit legibly.");
        using var qr = new PngByteQRCode(data);
        return new(qr.GetGraphic(block, drawQuietZones: true), checked(block * modules));
    }
}
