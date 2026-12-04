using System;
using System.IO;
using Skybridge.WinClient.Services;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Skybridge.WinClient;

public sealed partial class WeatherBackdropDX
{
    private int _backgroundMode;
    private WallpaperPixels? _backgroundImage;
    private ID3D12Resource? _wallpaperTexture;

    public void SetBackground(string theme, WallpaperPixels? image)
    {
        int mode = theme switch
        {
            "weather" => 0, "starryNight" => 1, "deepSpace" => 2,
            "aurora" => 3, "classic" => 4, "custom" => 5,
            _ => throw new ArgumentOutOfRangeException(nameof(theme))
        };
        if (mode == 5 && image is null) throw new ArgumentException("A custom background requires decoded pixels.", nameof(image));
        if (image is not null && (image.Width is <= 0 or > 4096 || image.Height is <= 0 or > 4096
            || image.Rgba.Length != checked(image.Width * image.Height * 4)))
            throw new ArgumentException("Wallpaper pixels do not match their dimensions.", nameof(image));
        if (_ready && !ReferenceEquals(image, _backgroundImage)) CreateWallpaperTexture(image);
        _backgroundImage = image;
        _backgroundMode = mode;
        RefreshScene();
    }

    private void CreateWallpaperTexture(WallpaperPixels? image)
    {
        var next = UploadRgbaTexture(2,image?.Width ?? 1,image?.Height ?? 1,image?.Rgba ?? [0,0,0,255]);
        _wallpaperTexture?.Dispose();
        _wallpaperTexture = next;
    }

    private ID3D12Resource? _classicMaterial;
    private void CreateClassicMaterial()
    {
        const int width = 17*17, height = 2*17;
        using var resource = typeof(WeatherBackdropDX).Assembly.GetManifestResourceStream("Skybridge.Weather.ClassicMaterial.rgba")
            ?? throw new InvalidDataException("Missing native Classic material calibration.");
        if (resource.Length != width*height*4) throw new InvalidDataException("Invalid Classic material calibration dimensions.");
        var pixels = new byte[width*height*4];
        resource.ReadExactly(pixels);
        _classicMaterial = UploadRgbaTexture(4,width,height,pixels);
    }

    private ID3D12Resource UploadRgbaTexture(int slot, int width, int height, byte[] pixels)
    {
        if (_device == null || _queue == null || _commandList == null || _srvHeap == null)
            throw new InvalidOperationException("Texture upload requires an initialized graphics device.");
        var allocator = _allocators[0] ?? throw new InvalidOperationException("Texture command allocator is unavailable.");
        int rowBytes = checked(width * 4), rowPitch = (rowBytes + 255) & ~255;
        int uploadBytes = checked(rowPitch * height);
        // This wait happens only on a user-requested image change/device creation.
        // No old texture or descriptor may be replaced while a frame uses it.
        WaitForGpuIdle();
        var next = _device.CreateCommittedResource(HeapType.Default,
            ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, checked((uint)width), checked((uint)height), 1, 1), ResourceStates.CopyDest);
        try
        {
            using var upload = _device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(checked((ulong)uploadBytes)), ResourceStates.GenericRead);
            Span<byte> destination = upload.Map<byte>(0, uploadBytes);
            try
            {
                for (int row = 0; row < height; row++) pixels.AsSpan(row * rowBytes, rowBytes).CopyTo(destination.Slice(row * rowPitch, rowBytes));
            }
            finally { upload.Unmap(0); }
            allocator.Reset();
            _commandList.Reset(allocator, null);
            var footprint = new PlacedSubresourceFootPrint
            {
                Offset = 0,
                Footprint = new SubresourceFootPrint(Format.R8G8B8A8_UNorm, checked((uint)width), checked((uint)height), 1, checked((uint)rowPitch))
            };
            _commandList.CopyTextureRegion(new TextureCopyLocation(next, 0), 0, 0, 0, new TextureCopyLocation(upload, footprint), null);
            _commandList.ResourceBarrierTransition(next, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
            _commandList.Close();
            _queue.ExecuteCommandList(_commandList);
            WaitForGpuIdle();
            uint increment = _device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
            _device.CreateShaderResourceView(next, null, new CpuDescriptorHandle(_srvHeap.GetCPUDescriptorHandleForHeapStart(), slot, increment));
            return next;
        }
        catch { next.Dispose(); throw; }
    }
}
