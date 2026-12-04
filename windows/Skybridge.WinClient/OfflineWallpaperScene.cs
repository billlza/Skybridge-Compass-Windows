using System;
using System.Collections.Generic;

namespace Skybridge.WinClient;

// One draw list for the product's D3D12 swap chain and the release shader readback test.
// Targets 1 and 2 carry premultiplied color at four points per texel. The final scene
// (target 0) retains native pixel resolution for the stars, meteor trails and grid.
internal static class OfflineWallpaperScene
{
    internal enum Pass { Base, Paint, BlurX, BlurY, Screen, Add, StarsOver, StarsAdd, Overlay, OverlayAdd }
    internal readonly record struct Draw(Pass Pass, int Target, int Source, uint Layer, float Blur, uint Vertices = 3, uint Instances = 1);
    private static readonly Draw[][] Themes = [[], Make(1), Make(2), Make(3), Make(4)];

    internal static ReadOnlySpan<Draw> For(int theme) =>
        theme is >= 1 and <= 4 ? Themes[theme] : throw new ArgumentOutOfRangeException(nameof(theme));

    private static Draw[] Make(int theme)
    {
        var draws = new List<Draw> { new(Pass.Base, 0, -1, 0, 0) };
        int layers = theme switch { 1 => 2, 3 => 3, _ => 1 };
        for (uint i = 0; i < layers; i++)
        {
            float blur = theme == 3 ? 30 : theme == 1 && i == 0 ? 60 : 80;
            draws.Add(new(Pass.Paint, 1, -1, i, blur));
            draws.Add(new(Pass.BlurX, 2, 1, i, blur));
            draws.Add(new(Pass.BlurY, 1, 2, i, blur));
            draws.Add(new(theme == 3 && i == 2 ? Pass.Add : Pass.Screen, 0, 1, i, blur));
        }

        uint[] counts = theme switch { 1 => [350,120,40], 2 => [200,100,40], 3 => [50], _ => [] };
        for (uint i = 0; i < counts.Length; i++)
            draws.Add(new(i == 2 ? Pass.StarsAdd : Pass.StarsOver, 0, -1, i, 0, 6, counts[i]));
        if (theme is 1 or 2) draws.Add(new(theme == 2 ? Pass.OverlayAdd : Pass.Overlay, 0, -1, 0, 0));
        return draws.ToArray();
    }

    internal static (string Vertex, string Pixel) Stages(Pass pass) => pass switch
    {
        Pass.Base => ("VSMain","WallpaperBasePS"),
        Pass.Paint => ("VSMain","WallpaperPaintPS"),
        Pass.BlurX => ("VSMain","WallpaperBlurXPS"),
        Pass.BlurY => ("VSMain","WallpaperBlurYPS"),
        Pass.Screen or Pass.Add => ("VSMain","WallpaperCompositePS"),
        Pass.StarsOver or Pass.StarsAdd => ("WallpaperStarVS","WallpaperStarPS"),
        Pass.Overlay or Pass.OverlayAdd => ("VSMain","WallpaperOverlayPS"),
        _ => throw new ArgumentOutOfRangeException(nameof(pass))
    };
}
