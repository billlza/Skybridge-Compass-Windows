using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

internal static class NativeWeatherCloudValidation
{
    private sealed record CloudFrame(float Time, float Quality, double[][] MeanRGB);
    private sealed record Reference(string SignedMacCDHash, string AtlasSHA256, int Width, int Height, CloudFrame[] Frames);

    // Read the exact blobs embedded in the release without activating WinUI or loading the client's dependencies.
    internal static byte[] Resource(PEReader pe, string name)
    {
        var md = pe.GetMetadataReader();
        var item = md.ManifestResources.Select(md.GetManifestResource).Single(r => r.Implementation.IsNil && md.GetString(r.Name) == name);
        var data = pe.GetSectionData(pe.PEHeaders.CorHeader!.ResourcesDirectory.RelativeVirtualAddress)
            .GetContent().AsSpan()[(int)item.Offset..];
        return data.Slice(4, BinaryPrimitives.ReadInt32LittleEndian(data)).ToArray();
    }

    internal static void Run(string assemblyPath, string referencePath, string outputDir)
    {
        var reference = JsonSerializer.Deserialize<Reference>(File.ReadAllText(referencePath), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Missing signed cloud reference.");
        using var layout = JsonDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(referencePath)!, "signed-mac.json")));
        if (reference.SignedMacCDHash != layout.RootElement.GetProperty("mac").GetProperty("CDHash").GetString() ||
            reference.Width != 160 || reference.Height != 96 || reference.Frames.Length != 3)
            throw new InvalidDataException("Cloud reference does not belong to the accepted signed Mac capture.");
        using var file = File.OpenRead(assemblyPath);
        using var pe = new PEReader(file);
        var density = Resource(pe, "Skybridge.Weather.CloudDensity.rgba");
        if (density.Length != 528 * 528 * 4 || Convert.ToHexString(SHA256.HashData(density)).ToLowerInvariant() != reference.AtlasSHA256)
            throw new InvalidDataException("Shipped cloud density differs from the signed Mac atlas.");

        D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_0], out ID3D11Device device, out ID3D11DeviceContext context).CheckError();
        using var ownedDevice = device;
        using var ownedContext = context;
        using var vertex = device.CreateVertexShader(Resource(pe, "Skybridge.Weather.VSMain.cso"));
        using var pixel = device.CreatePixelShader(Resource(pe, "Skybridge.Weather.PSMain.cso"));
        using var atlas = Texture(device, 528, 528, density);
        using var atlasView = device.CreateShaderResourceView(atlas);
        using var wallpaper = Texture(device, 2, 2, [230, 18, 201, 255, 9, 150, 50, 255, 170, 8, 25, 255, 15, 40, 210, 255]);
        using var wallpaperView = device.CreateShaderResourceView(wallpaper);
        var width = reference.Width;
        var height = reference.Height;
        var description = new Texture2DDescription { Width = (uint)width, Height = (uint)height, MipLevels = 1,
            ArraySize = 1, Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1,0),
            Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget };
        using var target = device.CreateTexture2D(description);
        using var view = device.CreateRenderTargetView(target);
        description.Usage = ResourceUsage.Staging;
        description.BindFlags = BindFlags.None;
        description.CPUAccessFlags = CpuAccessFlags.Read;
        using var readback = device.CreateTexture2D(description);
        using var sampler = device.CreateSamplerState(SamplerDescription.LinearClamp);
        using var rasterizer = device.CreateRasterizerState(RasterizerDescription.CullNone);
        context.RSSetState(rasterizer);
        context.RSSetViewport(0f, 0f, width, height);
        context.OMSetRenderTargets(view);
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        context.VSSetShader(vertex);
        context.PSSetShader(pixel);
        context.PSSetShaderResource(1, atlasView);
        context.PSSetShaderResource(2, wallpaperView);
        context.PSSetSampler(0, sampler);
        context.PSSetSampler(1, sampler);
        Directory.CreateDirectory(outputDir);
        var errors = new List<double>();
        foreach (var frame in reference.Frames)
        {
            foreach (int backdrop in new[] { 0, 5 })
            {
                var constants = new byte[96 + 16 * 48];
                BitConverter.TryWriteBytes(constants.AsSpan(0), frame.Time);
                BitConverter.TryWriteBytes(constants.AsSpan(4), (float)width);
                BitConverter.TryWriteBytes(constants.AsSpan(8), (float)height);
                BitConverter.TryWriteBytes(constants.AsSpan(12), 1); // Cloudy, render pass zero, no pointer displacement.
                BitConverter.TryWriteBytes(constants.AsSpan(28), 0.1f);
                BitConverter.TryWriteBytes(constants.AsSpan(84), backdrop);
                BitConverter.TryWriteBytes(constants.AsSpan(88), 1.0f);
                BitConverter.TryWriteBytes(constants.AsSpan(92), frame.Quality);
                using var uniform = device.CreateBuffer(constants, BindFlags.ConstantBuffer);
                context.PSSetConstantBuffer(0, uniform);
                context.Draw(3, 0);
                context.CopyResource(readback, target);
                var mapped = context.Map(readback, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                var bytes = new byte[width * height * 4];
                try
                {
                    for (int y = 0; y < height; y++)
                        Marshal.Copy(mapped.DataPointer + checked((int)(y * mapped.RowPitch)), bytes, y * width * 4, width * 4);
                }
                finally { context.Unmap(readback, 0); }
                File.WriteAllBytes(Path.Combine(outputDir, $"frame-{errors.Count}.bgra"), bytes);
                double error = MaxTileError(frame, bytes, width, height);
                errors.Add(error);
            }
        }
        File.WriteAllText(Path.Combine(outputDir, "comparison.json"), JsonSerializer.Serialize(new {
            reference.SignedMacCDHash, reference.AtlasSHA256, releaseAssemblySHA256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assemblyPath))),
            renderPass = "shipped DXBC cloud source, D3D11 WARP", maxChannelErrorByFrame = errors }));
        if (errors.Any(value => value > 3))
            throw new InvalidDataException($"Cloud tile colors diverged from the signed Mac by up to {errors.Max():F2} on the 8-bit scale.");
    }

    internal static ID3D11Texture2D Texture(ID3D11Device device, int width, int height, byte[] pixels)
    {
        var desc = new Texture2DDescription { Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
            Format = Format.R8G8B8A8_UNorm, SampleDescription = new SampleDescription(1,0),
            Usage = ResourceUsage.Immutable, BindFlags = BindFlags.ShaderResource };
        var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { return device.CreateTexture2D(desc, [new SubresourceData(pin.AddrOfPinnedObject(), (uint)(width * 4))]); }
        finally { pin.Free(); }
    }

    private static double MaxTileError(CloudFrame frame, byte[] bgra, int width, int height)
    {
        if (frame.MeanRGB.Length != 20 || frame.MeanRGB.Any(tile => tile.Length != 3))
            throw new InvalidDataException("Expected twenty independent RGB tiles.");
        double largest = 0;
        for (int tile = 0; tile < 20; tile++)
        {
            int cx = (2 * (tile % 5) + 1) * width / 10;
            int cy = (2 * (tile / 5) + 1) * height / 8;
            for (int c = 0; c < 3; c++)
            {
                int sum = 0;
                for (int y = cy - 2; y <= cy + 2; y++)
                    for (int x = cx - 2; x <= cx + 2; x++)
                        sum += bgra[(y * width + x) * 4 + 2 - c];
                largest = Math.Max(largest, Math.Abs(sum / 25.0 - frame.MeanRGB[tile][c]));
            }
        }
        return largest;
    }
}
