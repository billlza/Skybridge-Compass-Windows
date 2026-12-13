using System;

namespace Skybridge.WinClient.Services;

internal static class WeatherPresentationPolicy
{
    // -1 means the user's home background, with no weather or wet-glass layer.
    public static int Condition(bool enabled, string? condition) => enabled ? condition?.Trim().ToLowerInvariant() switch
    {
        "clear" or "sunny" or "fair" => 0,
        "cloudy" or "clouds" or "overcast" or "partlycloudy" or "mostlycloudy" => 1,
        "rainy" or "rain" or "drizzle" or "showers" => 2,
        "stormy" or "storm" or "thunderstorm" or "thunder" => 3,
        "snowy" or "snow" or "sleet" or "blizzard" => 4,
        "foggy" or "fog" or "mist" => 5,
        "haze" or "hazy" or "smoke" or "dust" => 6,
        _ => -1
    } : -1;

    public static int Background(int selection, bool weatherAvailable) =>
        selection == 0 && !weatherAvailable ? 1 : selection;

    // Wallpaper targets are separate from the negotiated desktop video rate.
    public static int? FrameTarget(string? mode) => mode switch
    {
        "extreme" => 60,
        "balanced" => 30,
        "powerSaving" => 15,
        _ => null
    };

    public static int FrameLimit(string mode, bool energySaver)
    {
        int selected = FrameTarget(mode) ?? throw new ArgumentOutOfRangeException(nameof(mode));
        return energySaver ? Math.Min(selected, 15) : selected;
    }

    public static bool MotionAllowed(bool appAnimations, bool systemAnimations) => appAnimations && systemAnimations;

    public static bool ShouldAnimateScene(bool weatherEnabled, int background, bool visible, bool systemAnimationsEnabled) =>
        ShouldAnimate(weatherEnabled || background is >= 1 and <= 4, visible, systemAnimationsEnabled);

    public static bool ShouldAnimate(bool enabled, bool visible, bool systemAnimationsEnabled) =>
        enabled && visible && systemAnimationsEnabled;
}
