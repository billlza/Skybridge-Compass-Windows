using System;
using System.Net.Http;
using System.Threading.Tasks;
using Windows.Devices.Geolocation;

namespace Skybridge.WinClient.Services;

public sealed partial class WeatherClient
{
    private static readonly HttpClient SharedClient = CreateHttpClient();

    public WeatherClient() : this(SharedClient, TryGetDeviceCoordinatesAsync, ResolveOpenWeatherApiKey) { }

    // Device-location budget: ~3 km accuracy is plenty for a city-level forecast. We accept a
    // fix up to 10 minutes old (weather doesn't move that fast, so reusing the OS-cached fix
    // avoids a cold re-acquire on most refreshes) and wait up to 22 s for a fresh fix before
    // falling back to IP geolocation. The longer timeout matters on a cold GPS/Wi-Fi warm-up:
    // an 8 s budget would expire mid-acquire and bounce to the (wrong) IP city; 22 s lets the
    // real fix land. Weather fetch is async/off the UI thread, so the longer wait only delays
    // the card populating, never the app.
    private static readonly uint LocationDesiredAccuracyInMeters = 3000;

    private static readonly TimeSpan LocationMaximumAge = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan LocationTimeout = TimeSpan.FromSeconds(22);

    // ---- Windows Location Service (device GPS/Wi-Fi fix) -----------------------------

    private static async Task<(double Latitude, double Longitude)?> TryGetDeviceCoordinatesAsync()
    {
        try
        {
            // RequestAccessAsync surfaces the OS consent state for the unpackaged app and
            // requires a UI/STA-friendly context; it returns Allowed only when the global
            // Windows Location setting is ON and this app is permitted. Anything else
            // (Denied/Unspecified) means we honestly cannot use the device fix.
            var access = await Geolocator.RequestAccessAsync();
            if (access != GeolocationAccessStatus.Allowed)
            {
                return null;
            }

            var geolocator = new Geolocator
            {
                DesiredAccuracyInMeters = LocationDesiredAccuracyInMeters
            };

            // maxAge accepts a recent OS-cached fix (instant); timeout bounds a cold warm-up
            // so a missing/blocked sensor can never wedge the refresh. The WinRT projection
            // returns a non-null Geoposition on success; any failure threw above and is
            // caught below, so we read the coordinate point directly.
            var position = await geolocator.GetGeopositionAsync(LocationMaximumAge, LocationTimeout);
            var point = position.Coordinate.Point.Position;
            return (point.Latitude, point.Longitude);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Runtime.InteropServices.COMException
            or InvalidOperationException or TimeoutException or OperationCanceledException or System.IO.IOException)
        {
            System.Diagnostics.Trace.TraceWarning("Location unavailable ({0}).", error.GetType().Name);
            return null;
        }
    }

    private static string ResolveOpenWeatherApiKey()
    {
        try
        {
            var env = Environment.GetEnvironmentVariable("WEATHER_API_KEY");
            if (!string.IsNullOrWhiteSpace(env))
            {
                return env.Trim();
            }

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localAppData))
            {
                var keyPath = System.IO.Path.Combine(localAppData, "SkyBridge", "openweather.key");
                if (System.IO.File.Exists(keyPath))
                {
                    var contents = System.IO.File.ReadAllText(keyPath).Trim();
                    if (!string.IsNullOrEmpty(contents))
                    {
                        return contents;
                    }
                }
            }
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            System.Diagnostics.Trace.TraceWarning("Weather provider configuration unavailable ({0}).", error.GetType().Name);
        }

        return string.Empty;
    }
}
