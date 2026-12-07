using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Skybridge.WinClient;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

internal static class NativeOfflineWallpaperValidation
{
    private sealed record Reference(string SignedMacCDHash, bool WeatherAPI, int Columns, int Rows, Frame[] Frames);
    private sealed record Frame(int Theme, int Width, int Height, float Time, string MeanRGB, int[][] Stars);
    private sealed record AuroraFrame(int Width, float Time, int[][] Stars);
    private sealed record Measurement(double Mean, int P99, int Max, int MatchedStars, int TestedStars)
    {
        internal bool Passed => Mean <= 2 && P99 <= 6 && Max <= 12 && MatchedStars >= (int)Math.Ceiling(TestedStars * .85);
    }

    internal static void Run(string assemblyPath, string referencePath, string output)
    {
        using var compressed = File.OpenRead(referencePath);
        using var stream = new GZipStream(compressed,CompressionMode.Decompress);
        var reference = JsonSerializer.Deserialize<Reference>(stream,JsonSerializerOptions.Web) ?? throw new InvalidDataException("Missing SwiftUI wallpaper measurements.");
        using var baseline = JsonDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(referencePath)!,"signed-mac.json")));
        var required = from width in new[]{1280,1440} from time in new[]{.25f,2,6.4f} from theme in Enumerable.Range(1,4) select (width,theme,time);
        if (reference.SignedMacCDHash != baseline.RootElement.GetProperty("mac").GetProperty("CDHash").GetString() ||
            reference.WeatherAPI || reference.Columns!=64 || reference.Rows!=40 || reference.Frames.Length!=24 ||
            !required.ToHashSet().SetEquals(reference.Frames.Select(f=>(f.Width,f.Theme,f.Time))))
            throw new InvalidDataException("Offline wallpaper reference coverage or provenance is incomplete.");
        var aurora = JsonSerializer.Deserialize<AuroraFrame[]>(File.ReadAllText(Path.Combine(
            Path.GetDirectoryName(referencePath)!,"mac-offline-aurora-stars.json")),JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Missing native aurora star positions.");
        if (aurora.Length != 6 || aurora.Any(a => a.Stars.Length < 12))
            throw new InvalidDataException("Incomplete native aurora star coverage.");
        Directory.CreateDirectory(output);
        using var file = File.OpenRead(assemblyPath);
        using var pe = new PEReader(file);
        byte[] Resource(string name) => NativeWeatherCloudValidation.Resource(pe,name);
        byte[] Stage(string name) => Resource("Skybridge.Weather."+name+".cso");
        var source = Resource("Skybridge.Weather.Offline.hlsl");
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(source)),System.Text.Encoding.ASCII.GetString(Resource("Skybridge.Weather.Offline.sha256")).Trim(),StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Offline shader source and staged hash differ.");

        D3D11.D3D11CreateDevice(null,DriverType.Warp,DeviceCreationFlags.BgraSupport,[FeatureLevel.Level_11_0],
            out ID3D11Device device,out ID3D11DeviceContext context).CheckError();
        using var ownedDevice=device; using var ownedContext=context;
        var material=Resource("Skybridge.Weather.ClassicMaterial.rgba");
        if (material.Length!=289*34*4) throw new InvalidDataException("Wrong native material calibration size.");
        using var materialTexture=NativeWeatherCloudValidation.Texture(device,289,34,material);
        using var materialView=device.CreateShaderResourceView(materialTexture);
        using var fullVertex=device.CreateVertexShader(Stage("VSMain"));
        using var starVertex=device.CreateVertexShader(Stage("WallpaperStarVS"));
        var passes=Enum.GetValues<OfflineWallpaperScene.Pass>();
        var pixels=passes.Select(OfflineWallpaperScene.Stages).Select(s=>s.Pixel).Distinct().ToDictionary(name=>name,name=>device.CreatePixelShader(Stage(name)));
        using var finalPixel=device.CreatePixelShader(Stage("PSMain"));
        using var linear=device.CreateSamplerState(SamplerDescription.LinearClamp);
        using var raster=device.CreateRasterizerState(RasterizerDescription.CullNone);
        using var normal=device.CreateBlendState(new BlendDescription(Blend.One,Blend.InverseSourceAlpha));
        using var add=device.CreateBlendState(new BlendDescription(Blend.One,Blend.One));
        using var screen=device.CreateBlendState(new BlendDescription(Blend.One,Blend.InverseSourceColor,Blend.One,Blend.InverseSourceAlpha));
        context.RSSetState(raster);
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        context.PSSetSampler(0,linear);
        var results=new List<object>();
        var failed=new List<string>();
        var firstFrame=new Dictionary<(int Theme,int Width),byte[]>();
        var frozenRejected=new HashSet<int>();
        try
        {
            NativeGlassValidation.Run(device, context, fullVertex, finalPixel, output);
            var scenes=reference.Frames.Select(f => (Frame:f, Scale:1)).Concat(reference.Frames
                .Where(f => f.Width == 1280 && f.Time == .25f).Select(f => (Frame:f, Scale:2)));
            foreach (var (f, scale) in scenes)
            {
                if (f.Height != (f.Width==1280?772:820)) throw new InvalidDataException("Reference aspect changed.");
                uint w=(uint)(f.Width*scale), h=(uint)(f.Height*scale), sw=((uint)f.Width+3)/4, sh=((uint)f.Height+3)/4;
                ID3D11Texture2D Target(uint width,uint height,Format fmt,bool read=false) => device.CreateTexture2D(new Texture2DDescription
                {
                    Width=width,Height=height,MipLevels=1,ArraySize=1,Format=fmt,SampleDescription=new(1,0),
                    Usage=read?ResourceUsage.Staging:ResourceUsage.Default,
                    BindFlags=read?BindFlags.None:BindFlags.RenderTarget|BindFlags.ShaderResource,
                    CPUAccessFlags=read?CpuAccessFlags.Read:CpuAccessFlags.None
                });
                using var scene=Target(w,h,Format.B8G8R8A8_UNorm);
                using var first=Target(sw,sh,Format.R16G16B16A16_Float);
                using var second=Target(sw,sh,Format.R16G16B16A16_Float);
                using var finished=Target(w,h,Format.B8G8R8A8_UNorm);
                using var readback=Target(w,h,Format.B8G8R8A8_UNorm,true);
                var tex=new[]{scene,first,second};
                var targets=tex.Select(t=>device.CreateRenderTargetView(t)).ToArray();
                var sources=tex.Select(t=>device.CreateShaderResourceView(t)).ToArray();
                try
                {
                    foreach (var draw in OfflineWallpaperScene.For(f.Theme))
                    {
                        var stages=OfflineWallpaperScene.Stages(draw.Pass);
                        var uniforms=new byte[48];
                        void Float(int offset,float v)=>BitConverter.TryWriteBytes(uniforms.AsSpan(offset),v);
                        void UInt(int offset,uint v)=>BitConverter.TryWriteBytes(uniforms.AsSpan(offset),v);
                        Float(0,f.Width);Float(4,f.Height);Float(8,sw);Float(12,sh);Float(16,f.Time);UInt(20,(uint)f.Theme);
                        UInt(24,draw.Layer);Float(28,draw.Blur);UInt(32,1);
                        using var cb=device.CreateBuffer(uniforms,BindFlags.ConstantBuffer);
                        context.VSSetConstantBuffer(0,cb);context.PSSetConstantBuffer(0,cb);
                        context.PSUnsetShaderResource(0);
                        context.OMSetRenderTargets(targets[draw.Target]);
                        if(draw.Source>=0)context.PSSetShaderResource(0,sources[draw.Source]);
                        context.OMSetBlendState(draw.Pass switch {
                            OfflineWallpaperScene.Pass.Screen=>screen,
                            OfflineWallpaperScene.Pass.StarsOver or OfflineWallpaperScene.Pass.Overlay=>normal,
                            OfflineWallpaperScene.Pass.StarsAdd or OfflineWallpaperScene.Pass.OverlayAdd or OfflineWallpaperScene.Pass.Add=>add,
                            _=>null });
                        context.RSSetViewport(0,0,draw.Target==0?w:sw,draw.Target==0?h:sh);
                        context.VSSetShader(stages.Vertex=="VSMain"?fullVertex:starVertex);
                        context.PSSetShader(pixels[stages.Pixel]);
                        context.DrawInstanced(draw.Vertices,draw.Instances,0,0);
                    }
                    using var finalTarget=device.CreateRenderTargetView(finished);
                    const int end=96+16*48;
                    var weather=new byte[end+16];
                    BitConverter.TryWriteBytes(weather.AsSpan(end),(float)f.Width);
                    BitConverter.TryWriteBytes(weather.AsSpan(end+4),(float)f.Height);
                    BitConverter.TryWriteBytes(weather.AsSpan(end+8),1f);
                    BitConverter.TryWriteBytes(weather.AsSpan(0),f.Time);
                    BitConverter.TryWriteBytes(weather.AsSpan(4),(float)w);
                    BitConverter.TryWriteBytes(weather.AsSpan(8),(float)h);
                    BitConverter.TryWriteBytes(weather.AsSpan(12),-1);
                    BitConverter.TryWriteBytes(weather.AsSpan(40),1);
                    BitConverter.TryWriteBytes(weather.AsSpan(84),f.Theme);
                    using var finalUniform=device.CreateBuffer(weather,BindFlags.ConstantBuffer);
                    context.PSUnsetShaderResource(0);
                    context.OMSetRenderTargets(finalTarget);context.OMSetBlendState(null);
                    context.RSSetViewport(0,0,w,h);context.VSSetShader(fullVertex);context.PSSetShader(finalPixel);
                    context.PSSetShaderResource(3,sources[0]);context.PSSetShaderResource(4,materialView);context.PSSetConstantBuffer(0,finalUniform);
                    context.Draw(3,0);
                    context.PSUnsetShaderResource(3);
                    context.CopyResource(readback,finished);
                    var mapped=context.Map(readback,0,MapMode.Read,Vortice.Direct3D11.MapFlags.None);
                    var bytes=new byte[w*h*4];
                    try { for(int y=0;y<h;y++)Marshal.Copy(mapped.DataPointer+checked((int)(y*mapped.RowPitch)),bytes,y*(int)w*4,(int)w*4); }
                    finally {context.Unmap(readback,0);}
                    if (scale==2) bytes=ToLogicalPixels(bytes,f.Width,f.Height);
                    var tiles=MeasureTiles(f,bytes,reference.Columns,reference.Rows);
                    var expected=Convert.FromHexString(f.MeanRGB);
                    var detail = f.Theme==3 ? aurora.Single(a=>a.Width==f.Width && a.Time==f.Time).Stars : f.Stars;
                    var (matched,total)=InspectStars(f,detail,bytes);
                    var score=Compare(tiles,expected,matched,total);
                    string key=$"theme-{f.Theme}-{f.Width}-t{(int)MathF.Round(100*f.Time)}";
                    if (scale!=1) key+="-2x";
                    results.Add(new{key,scale,score});
                    File.WriteAllBytes(Path.Combine(output,key+".rgb"),tiles);
                    if (!score.Passed)failed.Add(key);
                    if (scale==1 && !firstFrame.TryAdd((f.Theme,f.Width),tiles) &&
                        !Compare(firstFrame[(f.Theme,f.Width)],expected,0,0).Passed)frozenRejected.Add(f.Theme);
                }
                finally
                {
                    foreach(var v in sources)v.Dispose();
                    foreach(var v in targets)v.Dispose();
                }
            }
        }
        finally { foreach(var shader in pixels.Values)shader.Dispose(); }
        File.WriteAllText(Path.Combine(output,"comparison.json"),JsonSerializer.Serialize(new {
            reference.SignedMacCDHash,releaseAssemblySHA256=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assemblyPath))),
            columns=reference.Columns,rows=reference.Rows,frames=results,frozenRejected=frozenRejected.Order() }));
        if(failed.Count>0 || frozenRejected.Count!=4)throw new InvalidDataException($"Offline wallpaper mismatch in {failed.Count}/{results.Count} frames, frozen counterexample rejected for {frozenRejected.Count}/4 themes. See comparison.json.");
    }

    private static byte[] ToLogicalPixels(byte[] physical, int width, int height)
    {
        var logical=new byte[width*height*4];
        for (int y=0;y<height;y++)
            for (int x=0;x<width;x++)
            {
                int source=(2*y*2*width+2*x)*4, target=(width*y+x)*4;
                for(int c=0;c<4;c++) logical[target+c]=(byte)((physical[source+c]+physical[source+4+c]+
                    physical[source+8*width+c]+physical[source+8*width+4+c]+2)/4);
            }
        return logical;
    }

    private static byte[] MeasureTiles(Frame f,byte[] b,int columns,int rows)
    {
        var tiles=new byte[columns*rows*3];
        for(int row=0;row<rows;row++)for(int col=0;col<columns;col++)
        {
            int x0=col*f.Width/columns,x1=(col+1)*f.Width/columns,y0=row*f.Height/rows,y1=(row+1)*f.Height/rows;
            int count=(x1-x0)*(y1-y0),index=(row*columns+col)*3;
            for(int c=0;c<3;c++){
                int sum=0;
                for(int y=y0;y<y1;y++)for(int x=x0;x<x1;x++)sum+=b[(y*f.Width+x)*4+2-c];
                tiles[index+c]=(byte)((sum+count/2)/count);
            }
        }
        return tiles;
    }
    private static Measurement Compare(byte[] actual,byte[] expected,int matched,int total)
    {
        if(actual.Length!=expected.Length)throw new InvalidDataException("Reference cell count changed.");
        var diffs=actual.Zip(expected,(a,b)=>Math.Abs(a-b)).Order().ToArray();
        return new(diffs.Average(),diffs[(diffs.Length*99)/100],diffs[^1],matched,total);
    }
    private static (int,int) InspectStars(Frame f,int[][] stars,byte[] image)
    {
        int count=0;
        foreach(var star in stars)
        {
            int x=star[0],y=star[1];
            if(x<0||y<6||x>=f.Width||y>=f.Height-6)throw new InvalidDataException("Invalid reference star coordinates.");
            double Luma(int px,int py) {int i=(py*f.Width+px)*4;return image[i+2]*.299+image[i+1]*.587+image[i]*.114;}
            double background=f.Theme==3 ? (Luma(x,y-5)+Luma(x,y+5))/2 :
                (Luma(x-5,y)+Luma(x+5,y)+Luma(x,y-5)+Luma(x,y+5))/4;
            double peak=0;
            for(int dy=-1;dy<=1;dy++)for(int dx=Math.Max(-1,-x);dx<=Math.Min(1,f.Width-1-x);dx++)peak=Math.Max(peak,Luma(x+dx,y+dy)-background);
            if(peak>=star[2]*.65)count++;
        }
        return (count,stars.Length);
    }
}
