using System.Runtime.InteropServices;
using System.Text.Json;
using Skybridge.WinClient;
using Vortice.Direct3D11;
using Vortice.DXGI;

internal static class NativeGlassValidation
{
    // Exercise both shipped passes, including the decimation that precedes the sidebar material.
    // The same two-DIP highlight moves across an entire eight-DIP glass texel at both DPIs.
    internal static void Run(ID3D11Device device, ID3D11DeviceContext context, ID3D11VertexShader vertex,
        ID3D11PixelShader pixel, string output)
    {
        var observations = new List<object>();
        context.VSSetShader(vertex);
        context.PSSetShader(pixel);
        context.OMSetBlendState(null);
        foreach (int scale in new[] { 1, 2 })
        {
            const int width = 96, height = 80, background = 32;
            int w = width * scale, h = height * scale;
            byte[]? floor = null;
            for (int phase = -1; phase < 8; phase++)
            {
                var rgba = new byte[w * h * 4];
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    bool lit = phase >= 0 && x >= (40 + phase) * scale && x < (42 + phase) * scale &&
                        y >= 35 * scale && y < 37 * scale;
                    int i = (y * w + x) * 4;
                    rgba[i] = rgba[i + 1] = rgba[i + 2] = lit ? (byte)255 : (byte)background;
                    rgba[i + 3] = 255;
                }
                using var scene = NativeWeatherCloudValidation.Texture(device, w, h, rgba);
                using var sceneView = device.CreateShaderResourceView(scene);
                using var reduced = Target(width / 8, height / 8);
                using var glass = Target(w, h);
                using var reducedView = device.CreateShaderResourceView(reduced);
                Render(reduced, 0, 3, sceneView);
                Render(glass, 1, 0, reducedView);
                byte[] reducedPixels = ReadRed(reduced);
                byte[] finalPixels = ReadRed(glass);
                if (phase < 0)
                {
                    if (reducedPixels.Any(v => Math.Abs(v - background) > 1))
                        throw new InvalidDataException("Native glass test did not render its uniform background.");
                    floor = finalPixels;
                    continue;
                }
                int energy = reducedPixels.Sum(v => v - background);
                int peak = finalPixels.Zip(floor!, (v, baseline) => (int)v - baseline).Max();
                // (255-32) * four square DIPs / 64 square DIPs per cell = 13.94.
                // Splitting the light at a cell boundary rounds at most two UNORM texels.
                if (Math.Abs(energy - 14) > 2 || peak is < 1 or > 8)
                    throw new InvalidDataException($"Sidebar highlight aliases at {scale}x phase {phase}: energy={energy}, peak={peak}.");
                observations.Add(new { scale, phase, energy, peak });
            }
        }
        File.WriteAllText(Path.Combine(output, "sidebar-highlight.json"), JsonSerializer.Serialize(observations));

        ID3D11Texture2D Target(int width, int height) => device.CreateTexture2D(new Texture2DDescription {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, Format = Format.R8G8B8A8_UNorm,
            SampleDescription = new(1, 0), BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget });

        void Render(ID3D11Texture2D target, int pass, int slot, ID3D11ShaderResourceView input)
        {
            var desc = target.Description;
            var data = new byte[WeatherGlassGeometry.ConstantSlotBytes];
            void Float(int offset, float value) => BitConverter.TryWriteBytes(data.AsSpan(offset), value);
            Float(4, desc.Width); Float(8, desc.Height);
            BitConverter.TryWriteBytes(data.AsSpan(12), -1);
            BitConverter.TryWriteBytes(data.AsSpan(40), pass);
            Float(44, 16f / 96); Float(56, 1); Float(60, 1);
            BitConverter.TryWriteBytes(data.AsSpan(84), 1);
            Float(96 + 48 * WeatherGlassGeometry.MaximumSurfaceCount, 96);
            Float(100 + 48 * WeatherGlassGeometry.MaximumSurfaceCount, 80);
            using var cb = device.CreateBuffer(data, BindFlags.ConstantBuffer);
            using var rt = device.CreateRenderTargetView(target);
            context.OMSetRenderTargets(rt);
            context.RSSetViewport(0, 0, desc.Width, desc.Height);
            context.PSSetConstantBuffer(0, cb);
            context.PSSetShaderResource((uint)slot, input);
            context.Draw(3, 0);
            context.PSUnsetShaderResource((uint)slot);
        }

        byte[] ReadRed(ID3D11Texture2D texture)
        {
            var desc = texture.Description;
            desc.BindFlags = BindFlags.None; desc.Usage = ResourceUsage.Staging; desc.CPUAccessFlags = CpuAccessFlags.Read;
            using var staging = device.CreateTexture2D(desc);
            context.CopyResource(staging, texture);
            var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            var values = new byte[desc.Width * desc.Height];
            try
            {
                var row = new byte[desc.Width * 4];
                for (int y = 0; y < desc.Height; y++)
                {
                    Marshal.Copy(mapped.DataPointer + checked((int)(y * mapped.RowPitch)), row, 0, row.Length);
                    for (int x = 0; x < desc.Width; x++) values[y * desc.Width + x] = row[x * 4];
                }
            }
            finally { context.Unmap(staging, 0); }
            return values;
        }
    }
}
