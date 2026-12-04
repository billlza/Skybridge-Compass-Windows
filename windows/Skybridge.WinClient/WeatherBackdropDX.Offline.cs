using System;
using Microsoft.UI.Xaml;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using static Skybridge.WinClient.OfflineWallpaperScene;

namespace Skybridge.WinClient;

public sealed partial class WeatherBackdropDX
{
    private const int SceneSrv = 3; // t3 is also the finished image read by the weather / glass shader
    private static int OfflineSrv(int index) => index == 0 ? SceneSrv : SceneSrv + 1 + index; // t4 contains the material color cube
    private const int SceneRtv = BufferCount + 1;
    private static readonly Format BlurFormat = Format.R16G16B16A16_Float;
    private ID3D12RootSignature? _offlineRoot;
    private readonly ID3D12PipelineState?[] _offlinePsos = new ID3D12PipelineState?[Enum.GetValues<Pass>().Length];
    private readonly ID3D12Resource?[] _offlineTextures = new ID3D12Resource?[3];
    private uint _blurWidth, _blurHeight;
    private bool _sizedForProcedural;
    private readonly float?[] _themeEpochs = new float?[5];

    private int EffectiveBackground => Services.WeatherPresentationPolicy.Background(_backgroundMode,
        Services.WeatherPresentationPolicy.Condition(IsAnimationEnabled, Condition) >= 0);
    private bool UsesProceduralTheme => EffectiveBackground is >= 1 and <= 4;
    private float BackBufferScale => !IsAnimationEnabled && UsesProceduralTheme ? 1f : RenderScale;

    private void CreateOfflinePipeline()
    {
        var device = _device ?? throw new InvalidOperationException("Missing wallpaper device.");
        var constants = new RootParameter1(new RootConstants(0, 0, 9), ShaderVisibility.All);
        var source = new RootParameter1(new RootDescriptorTable1(new DescriptorRange1(DescriptorRangeType.ShaderResourceView,
            1, 0, 0, 0, DescriptorRangeFlags.DataVolatile)), ShaderVisibility.Pixel);
        _offlineRoot = device.CreateRootSignature(new RootSignatureDescription1(RootSignatureFlags.None,
            [constants, source], [new StaticSamplerDescription(SamplerDescription.LinearClamp, ShaderVisibility.Pixel, 0, 0)]));
        foreach (var pass in Enum.GetValues<Pass>())
        {
            var stages = Stages(pass);
            BlendDescription blend = pass switch
            {
                Pass.Screen => new(Blend.One, Blend.InverseSourceColor, Blend.One, Blend.InverseSourceAlpha),
                Pass.Add or Pass.StarsAdd or Pass.OverlayAdd => new(Blend.One, Blend.One),
                Pass.StarsOver or Pass.Overlay => new(Blend.One, Blend.InverseSourceAlpha),
                _ => BlendDescription.Opaque
            };
            _offlinePsos[(int)pass] = device.CreateGraphicsPipelineState<ID3D12PipelineState>(new GraphicsPipelineStateDescription
            {
                RootSignature = _offlineRoot,
                VertexShader = LoadCompiledWeatherShader(stages.Vertex),
                PixelShader = LoadCompiledWeatherShader(stages.Pixel),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RasterizerState = RasterizerDescription.CullNone,
                BlendState = blend,
                DepthStencilState = DepthStencilDescription.None,
                SampleMask = uint.MaxValue,
                RenderTargetFormats = [pass is Pass.Paint or Pass.BlurX or Pass.BlurY ? BlurFormat : BackBufferFormat],
                DepthStencilFormat = Format.Unknown,
                SampleDescription = new SampleDescription(1, 0)
            });
        }
    }

    private void CreateOfflineTargets()
    {
        var device = _device ?? throw new InvalidOperationException("Missing wallpaper device.");
        var rtvs = _rtvHeap ?? throw new InvalidOperationException("Missing wallpaper target descriptors.");
        var srvs = _srvHeap ?? throw new InvalidOperationException("Missing wallpaper source descriptors.");
        ReleaseOfflineTargets();
        _sizedForProcedural = UsesProceduralTheme;
        _blurWidth = _sizedForProcedural ? Math.Max(1u,(uint)Math.Ceiling(Panel.ActualWidth / 4)) : 1;
        _blurHeight = _sizedForProcedural ? Math.Max(1u,(uint)Math.Ceiling(Panel.ActualHeight / 4)) : 1;
        uint increment = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        // A valid 1x1 SRV keeps the shared weather root table complete on static/custom backgrounds.
        int count = _sizedForProcedural ? 3 : 1;
        for (int index = 0; index < count; index++)
        {
            uint width = index == 0 && _sizedForProcedural ? _width : _blurWidth;
            uint height = index == 0 && _sizedForProcedural ? _height : _blurHeight;
            var texture = device.CreateCommittedResource(HeapType.Default,
                ResourceDescription.Texture2D(index == 0 ? BackBufferFormat : BlurFormat, width, height, 1, 1, 1, 0, ResourceFlags.AllowRenderTarget),
                ResourceStates.PixelShaderResource);
            _offlineTextures[index] = texture;
            device.CreateRenderTargetView(texture, null, new CpuDescriptorHandle(rtvs.GetCPUDescriptorHandleForHeapStart(), SceneRtv + index, _rtvDescriptorSize));
            device.CreateShaderResourceView(texture, null, new CpuDescriptorHandle(srvs.GetCPUDescriptorHandleForHeapStart(), OfflineSrv(index), increment));
        }
    }

    private void ReleaseOfflineTargets()
    {
        for (int i = 0; i < _offlineTextures.Length; i++)
        {
            _offlineTextures[i]?.Dispose();
            _offlineTextures[i] = null;
        }
    }

    private void RefreshScene()
    {
        if (_ready)
        {
            TryResize(Panel.ActualWidth, Panel.ActualHeight);
            if (_shaderReady && UsesProceduralTheme != _sizedForProcedural)
            {
                WaitForGpuIdle();
                CreateOfflineTargets();
            }
        }
        RequestFrame();
    }

    private void DrawOfflineTheme(float elapsed)
    {
        if (!UsesProceduralTheme) return;
        var list = _commandList ?? throw new InvalidOperationException("Missing wallpaper command list.");
        var rtv = _rtvHeap ?? throw new InvalidOperationException("Missing wallpaper target descriptors.");
        var srv = _srvHeap ?? throw new InvalidOperationException("Missing wallpaper source descriptors.");
        if (_offlineRoot == null) throw new InvalidOperationException("Missing wallpaper root signature.");
        list.SetGraphicsRootSignature(_offlineRoot);
        uint increment = _device!.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        void Constant(uint index, float value) => list.SetGraphicsRoot32BitConstant(0, BitConverter.SingleToUInt32Bits(value), index);
        Constant(0, Math.Max(1,(float)Panel.ActualWidth)); Constant(1,Math.Max(1,(float)Panel.ActualHeight));
        Constant(2,_blurWidth); Constant(3,_blurHeight); Constant(4,elapsed - (_themeEpochs[EffectiveBackground] ??= elapsed));
        list.SetGraphicsRoot32BitConstant(0,(uint)EffectiveBackground,5);
        list.SetGraphicsRoot32BitConstant(0,ActualTheme == ElementTheme.Dark ? 1u : 0u,8);
        int active = -1;
        foreach (var draw in OfflineWallpaperScene.For(EffectiveBackground))
        {
            if (active != draw.Target)
            {
                if (active >= 0) list.ResourceBarrierTransition(_offlineTextures[active]!,ResourceStates.RenderTarget,ResourceStates.PixelShaderResource);
                active = draw.Target;
                var target = _offlineTextures[active] ?? throw new InvalidOperationException("An active wallpaper target is missing.");
                list.ResourceBarrierTransition(target,ResourceStates.PixelShaderResource,ResourceStates.RenderTarget);
                list.OMSetRenderTargets(new CpuDescriptorHandle(rtv.GetCPUDescriptorHandleForHeapStart(),SceneRtv + active,_rtvDescriptorSize),null);
                uint width = active == 0 ? _width : _blurWidth, height = active == 0 ? _height : _blurHeight;
                list.RSSetViewport(new Viewport(0,0,width,height,0,1));
                list.RSSetScissorRect(new RawRect(0,0,(int)width,(int)height));
            }
            // The cloud atlas is a valid read-only descriptor for passes with no sampled source.
            list.SetGraphicsRootDescriptorTable(1,new GpuDescriptorHandle(srv.GetGPUDescriptorHandleForHeapStart(),
                draw.Source < 0 ? 1 : OfflineSrv(draw.Source),increment));
            list.SetGraphicsRoot32BitConstant(0,draw.Layer,6);
            Constant(7,draw.Blur);
            list.SetPipelineState(_offlinePsos[(int)draw.Pass]!);
            list.DrawInstanced(draw.Vertices,draw.Instances,0,0);
        }
        list.ResourceBarrierTransition(_offlineTextures[active]!,ResourceStates.RenderTarget,ResourceStates.PixelShaderResource);
    }
}
