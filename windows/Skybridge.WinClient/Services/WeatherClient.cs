using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Skybridge.WinClient.Services;

// Use the configured coordinate provider first, then wttr.in by location or
// explicitly approximate IP. A provider is usable only with real temperature,
// humidity and wind readings. Optional observations stay independent.
public interface IWeatherClient
{
    string BuildInitialStatus();

    string BuildPendingStatus();

    string BuildCompletedStatus(WeatherSnapshot snapshot);

    string BuildCompletedStatusMessage();

    Task<WeatherSnapshot> BuildReadOnlySnapshotAsync();
}

public sealed partial class WeatherClient : IWeatherClient
{
    private readonly HttpClient _http;
    private readonly Func<Task<(double Latitude, double Longitude)?>> _coordinates;
    private readonly Func<string> _apiKey;

    internal WeatherClient(HttpClient http, Func<Task<(double Latitude, double Longitude)?>> coordinates, Func<string> apiKey)
    {
        _http = http;
        _coordinates = coordinates;
        _apiKey = apiKey;
    }

    private static readonly TimeSpan PrimaryTimeout = TimeSpan.FromSeconds(5);

    public string BuildInitialStatus() => DefaultInitialStatus;

    public string BuildPendingStatus() => DefaultPendingStatus;

    public string BuildCompletedStatus(WeatherSnapshot snapshot) =>
        BuildDefaultCompletedStatus(snapshot);

    public string BuildCompletedStatusMessage() => DefaultCompletedStatusMessage;

    public static string DefaultInitialStatus { get; } = "Loading weather...";

    public static string DefaultPendingStatus { get; } = "Refreshing weather...";

    public static string DefaultCompletedStatusMessage { get; } = "Weather updated";

    public static string BuildDefaultCompletedStatus(WeatherSnapshot snapshot) =>
        $"{snapshot.Location} - {snapshot.Condition} {snapshot.Temperature}";

    public async Task<WeatherSnapshot> BuildReadOnlySnapshotAsync()
    {
        // Windows location consent must start on the captured UI thread.
        var coordinates = await _coordinates().ConfigureAwait(false);

        if (coordinates is { Latitude: >= -90 and <= 90, Longitude: >= -180 and <= 180 } point)
        {
            // Strategy 1a: OpenWeatherMap BY COORDINATES — the SAME provider the Mac uses
            // (api.openweathermap.org, units=metric, lang=zh_cn). Only when a real device fix
            // AND an API key are present; with no key we skip straight to wttr.in (no key
            // needed) so the card never depends on the key being configured.
            var apiKey = _apiKey();
            if (!string.IsNullOrEmpty(apiKey))
            {
                var owm = await TryFetchOpenWeatherMapAsync(point, apiKey).ConfigureAwait(false);
                if (owm is not null)
                {
                    return owm;
                }
            }

            // Strategy 1b: wttr.in BY COORDINATES (real device fix, no key). Immune to proxy/VPN IP.
            var byCoords = await TryFetchWttrAsync(BuildCoordinateLocation(point), approximate: false)
                .ConfigureAwait(false);
            if (byCoords is not null)
            {
                return byCoords;
            }
            // Coordinate query failed (network/parse) — fall through to the IP default so a
            // transient hiccup on the lat,lon path still yields a forecast.
        }

        // Strategy 1b: wttr.in IP-geolocated default (empty path). Used when the device
        // location is unavailable/denied, or the coordinate query failed. Flagged
        // approximate so the card can honestly note the location may be off behind a VPN.
        var wttr = await TryFetchWttrAsync(location: string.Empty, approximate: true)
            .ConfigureAwait(false);
        if (wttr is not null)
        {
            return wttr;
        }

        // Every configured source has now been tried at most once per location.
        throw new WeatherUnavailableException(
            "Weather is currently unavailable. Check your network connection and retry.");
    }

    private static string BuildCoordinateLocation((double Latitude, double Longitude) point)
    {
        // wttr.in accepts "lat,lon". Invariant-culture decimals so a comma-decimal locale
        // (e.g. de-DE) can't corrupt the path into "lat;lon" with stray commas.
        var lat = point.Latitude.ToString("0.####", CultureInfo.InvariantCulture);
        var lon = point.Longitude.ToString("0.####", CultureInfo.InvariantCulture);
        return $"{lat},{lon}";
    }

    // ---- OpenWeatherMap (Mac-parity provider, key-gated) -----------------------------

    // Queries api.openweathermap.org exactly as the Mac RealTimeWeatherService does
    // (lat/lon + appid + units=metric + lang=zh_cn) and projects the response onto the shared
    // WeatherSnapshot.Create. Wind is m/s in metric units → ×3.6 to km/h; visibility m → km.
    // AQI is omitted (this endpoint has none — same as the Mac, which shows no AQI). Any
    // network/parse failure returns null so the caller falls back to wttr.in.
    private async Task<WeatherSnapshot?> TryFetchOpenWeatherMapAsync((double Latitude, double Longitude) point, string apiKey)
    {
        try
        {
            using var cts = new CancellationTokenSource(PrimaryTimeout);
            var lat = point.Latitude.ToString("0.####", CultureInfo.InvariantCulture);
            var lon = point.Longitude.ToString("0.####", CultureInfo.InvariantCulture);
            var key = Uri.EscapeDataString(apiKey);
            var path = $"https://api.openweathermap.org/data/2.5/weather?lat={lat}&lon={lon}&appid={key}&units=metric&lang=zh_cn";

            using var response = await _http.GetAsync(path, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token).ConfigureAwait(false);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("main", out var main) || !root.TryGetProperty("wind", out var wind) ||
                ReadMeasurement(main, "temp", -100, 80) is not { } temperatureC ||
                ReadMeasurement(main, "humidity", 0, 100) is not { } humidity ||
                ReadMeasurement(wind, "speed", 0, 600, scale: 3.6) is not { } windKmph)
                return null;

            var visibilityKm = ReadMeasurement(root, "visibility", 0, 1000, scale: 0.001);
            var apiCondition = string.Empty;
            var description = string.Empty;
            if (root.TryGetProperty("weather", out var weatherArray) &&
                weatherArray.ValueKind == JsonValueKind.Array && weatherArray.GetArrayLength() != 0)
            {
                apiCondition = StringValue(weatherArray[0], "main");
                description = StringValue(weatherArray[0], "description");
            }
            var location = StringValue(root, "name");
            return WeatherSnapshot.Create(
                temperatureC,
                MapOpenWeatherCondition(apiCondition),
                humidity,
                windKmph,
                visibilityKm,
                aqi: null,
                description: description,
                location: location,
                source: "OpenWeatherMap");
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException or System.IO.IOException)
        {
            // Do not expose request URLs (including credentials) in diagnostics.
            System.Diagnostics.Trace.TraceWarning("OpenWeatherMap request failed ({0}).", error.GetType().Name);
            return null;
        }
    }

    // OpenWeatherMap weather[].main -> our WeatherCondition (mirrors the Mac mapWeatherCondition).
    private static WeatherCondition MapOpenWeatherCondition(string apiCondition) =>
        apiCondition.ToLowerInvariant() switch
        {
            "clear" => WeatherCondition.Clear,
            "clouds" => WeatherCondition.Cloudy,
            "rain" or "drizzle" => WeatherCondition.Rainy,
            "snow" => WeatherCondition.Snowy,
            "thunderstorm" => WeatherCondition.Stormy,
            "mist" or "fog" => WeatherCondition.Foggy,
            "haze" or "smoke" or "dust" or "sand" => WeatherCondition.Haze,
            _ => WeatherCondition.Unknown
        };

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(6),
            MaxResponseContentBufferSize = 256 * 1024
        };
        // wttr.in returns plain text (an ASCII art forecast) for default user-agents and
        // only serves the j1 JSON to non-browser agents like curl; mirror that so we get
        // JSON back, matching what the Mac URLSession receives.
        client.DefaultRequestHeaders.UserAgent.ParseAdd("curl/8.4.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    // ---- wttr.in (primary) ----------------------------------------------------------

    // location: "" => wttr.in geolocates by egress IP (the "IP-based default"); a "lat,lon"
    // string => wttr.in resolves the forecast at the device's real coordinates.
    // approximate: true tags the snapshot Source so the card can note the fix is IP-derived.
    private async Task<WeatherSnapshot?> TryFetchWttrAsync(string location, bool approximate)
    {
        try
        {
            using var cts = new CancellationTokenSource(PrimaryTimeout);
            // {location} is either empty (IP geolocation) or an invariant-culture "lat,lon"
            // (digits, '.', '-', ',' only — all path-safe, so no escaping needed and the
            // URL reads exactly as https://wttr.in/{lat},{lon}?format=j1).
            var path = string.IsNullOrEmpty(location)
                ? "https://wttr.in/?format=j1"
                : $"https://wttr.in/{location}?format=j1";
            using var response = await _http
                .GetAsync(path, cts.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content
                .ReadAsStreamAsync(cts.Token)
                .ConfigureAwait(false);
            using var document = await JsonDocument
                .ParseAsync(stream, cancellationToken: cts.Token)
                .ConfigureAwait(false);

            return ParseWttr(document.RootElement, approximate);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or System.IO.IOException)
        {
            System.Diagnostics.Trace.TraceWarning("wttr.in request failed ({0}).", ex.GetType().Name);
            return null;
        }
    }

    private static WeatherSnapshot? ParseWttr(JsonElement root, bool approximate)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("current_condition", out var conditions) ||
            conditions.ValueKind != JsonValueKind.Array ||
            conditions.GetArrayLength() == 0)
        {
            return null;
        }

        var current = conditions[0];

        if (ReadMeasurement(current, "temp_C", -100, 80) is not { } temperatureC ||
            ReadMeasurement(current, "humidity", 0, 100) is not { } humidity ||
            ReadMeasurement(current, "windspeedKmph", 0, 600) is not { } windKmph)
            return null;
        var visibilityKm = ReadMeasurement(current, "visibility", 0, 1000);
        var pm25 = ReadMeasurement(current, "pm2_5", 0, int.MaxValue);
        var numericCode = ReadMeasurement(current, "weatherCode", 0, int.MaxValue);
        int? weatherCode = numericCode is { } code && Math.Truncate(code) == code ? (int)code : null;
        var description = ReadWeatherDescription(current);
        var condition = WeatherConditionResolver.Resolve(weatherCode, description);

        // AQI: prefer wttr.in pm2_5 (China-standard PM2.5->AQI); else estimate from
        // visibility; else leave null so the card hides the AQI cell (graceful degrade).
        int? aqi = null;
        if (pm25 is { } pm)
        {
            aqi = WeatherAqi.FromPm25(pm);
        }
        else if (visibilityKm is { } vis)
        {
            aqi = WeatherAqi.EstimateFromVisibility(vis);
        }

        var location = ResolveWttrLocation(root);
        // Honest provenance in the source/footer: tag IP-geolocated results "(approx)" so
        // the user knows the location may be the proxy/VPN egress, not their real city. A
        // real device fix carries no tag (it's the true location). AQI presence is appended
        // exactly as before so the existing source contract is preserved otherwise.
        var baseSource = approximate ? "wttr.in (approx)" : "wttr.in";
        var source = aqi is null ? baseSource : pm25 is null ? $"{baseSource} + AQI (est.)" : $"{baseSource} + AQI";

        return WeatherSnapshot.Create(
            temperatureC,
            condition,
            humidity,
            windKmph,
            visibilityKm,
            aqi,
            description,
            location,
            source);
    }

    private static string ResolveWttrLocation(JsonElement root)
    {
        // nearest_area[0].areaName[0].value, optionally "City, Region" if region present.
        if (root.TryGetProperty("nearest_area", out var areas) &&
            areas.ValueKind == JsonValueKind.Array &&
            areas.GetArrayLength() > 0)
        {
            var area = areas[0];
            var city = ReadFirstValue(area, "areaName");
            var region = ReadFirstValue(area, "region");
            if (!string.IsNullOrWhiteSpace(city) && !string.IsNullOrWhiteSpace(region) &&
                !string.Equals(city, region, StringComparison.OrdinalIgnoreCase))
            {
                return $"{city}, {region}";
            }

            if (!string.IsNullOrWhiteSpace(city))
            {
                return city;
            }
        }

        return "Current Location";
    }

    private static string ReadFirstValue(JsonElement parent, string property)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out var array) &&
            array.ValueKind == JsonValueKind.Array &&
            array.GetArrayLength() > 0)
        {
            return StringValue(array[0], "value");
        }

        return string.Empty;
    }

    private static string ReadWeatherDescription(JsonElement current)
    {
        var description = ReadFirstValue(current, "weatherDesc");
        return string.IsNullOrWhiteSpace(description) ? string.Empty : description.Trim();
    }

    // ---- JSON helpers (wttr j1 encodes numbers as strings) --------------------------

    private static string StringValue(JsonElement parent, string property) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString() ?? string.Empty : string.Empty;

    // Match the desktop observation ranges after unit conversion. Only actual
    // numeric zero is a zero. Invalid readings make this provider unavailable.
    private static double? ReadMeasurement(JsonElement parent, string property, double minimum, double maximum, double scale = 1)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(property, out var field)) return null;
        double n;
        if (field.ValueKind == JsonValueKind.Number)
        {
            if (!field.TryGetDouble(out n)) return null;
        }
        else if (field.ValueKind != JsonValueKind.String ||
            !double.TryParse(field.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out n))
            return null;
        n *= scale;
        return double.IsFinite(n) && n >= minimum && n <= maximum ? n : null;
    }
}

// =====================================================================================
//  Snapshot + metric records — same record-snapshot shape as DashboardMetricsSnapshot/
//  DashboardMetric. All display strings are pre-formatted (integer-truncated, with the
//  Mac's units) so the XAML binds raw text and the VM never formats.
// =====================================================================================

public sealed record WeatherSnapshot(
    DateTimeOffset CapturedAt,
    string Location,
    string Temperature,
    string Condition,
    string ConditionKey,
    string Humidity,
    string WindSpeed,
    string? Visibility,
    int? Aqi,
    string AqiValue,
    string Source,
    IReadOnlyList<WeatherMetricSnapshot> Metrics)
{
    public static WeatherSnapshot Create(
        double temperatureC,
        WeatherCondition condition,
        double humidity,
        double windKmph,
        double? visibilityKm,
        int? aqi,
        string description,
        string location,
        string source)
    {
        // Integer-truncated display, Mac units: temp "NN°" (no C), humidity "NN%",
        // wind "NNkm/h", visibility "NNkm". Truncation via (int) matches Swift Int(...).
        var temperature = $"{(int)temperatureC}°";
        var humidityText = $"{(int)humidity}%";
        var windText = $"{(int)windKmph}km/h";
        var visibilityText = visibilityKm is { } vis ? $"{(int)vis}km" : null;
        var aqiText = aqi?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

        // Metric grid order matches the Mac: Humidity, Wind speed, then Visibility and
        // AQI only when present (conditionally rendered, so the grid shows 2/3/4 cells).
        var metrics = new List<WeatherMetricSnapshot>
        {
            // Glyph E9CA = a raindrop/humidity mark ~ SF "humidity.fill" (cyan).
            new("Humidity", "Humidity", humidityText, "", WeatherMetricTint.Humidity),
            // Glyph E9CB = wind/breeze lines ~ SF "wind" (mint/green).
            new("Wind speed", "Wind speed", windText, "", WeatherMetricTint.Wind)
        };

        if (visibilityText is not null)
        {
            // Glyph E7B3 = an eye ~ SF "eye.fill" (blue).
            metrics.Add(new("Visibility", "Visibility", visibilityText, "", WeatherMetricTint.Visibility));
        }

        if (aqi is { } aqiValue)
        {
            // Glyph E9CA-adjacent E714 = a small gauge/quality mark ~ SF "aqi.medium"
            // (tint keyed off the AQI value via the AQI brush converter).
            metrics.Add(new("AQI", "AQI", aqiText, "", WeatherAqi.TintKey(aqiValue)));
        }

        return new WeatherSnapshot(
            DateTimeOffset.UtcNow,
            string.IsNullOrWhiteSpace(location) ? "Current Location" : location,
            temperature,
            WeatherConditionResolver.DisplayName(condition),
            condition.ToString(),
            humidityText,
            windText,
            visibilityText,
            aqi,
            aqiText,
            source,
            metrics);
    }
}

public sealed record WeatherMetricSnapshot(
    string Key,
    string Label,
    string Value,
    string Glyph,
    string TintKey);

// Stable tint keys consumed by the WeatherMetricTintToBrushConverter (resolve to the
// theme weather brushes). Kept as constants so client + converter never drift.
internal static class WeatherMetricTint
{
    public const string Humidity = "SkyBridgeWeatherHumidityBrush";   // cyan
    public const string Wind = "SkyBridgeWeatherWindBrush";           // mint
    public const string Visibility = "SkyBridgeWeatherVisibilityBrush"; // blue
}

// =====================================================================================
//  WeatherCondition — same enum shape as the Mac model. Display strings here are the
//  English mapping the prompt asked for (the Mac rawValue is Chinese; Windows shows
//  English: Clear/Cloudy/Rain/Snow/Fog/Haze/Storm/Unknown).
// =====================================================================================

public enum WeatherCondition
{
    Clear,
    Cloudy,
    Rainy,
    Snowy,
    Foggy,
    Haze,
    Stormy,
    Unknown
}

internal static class WeatherConditionResolver
{
    public static string DisplayName(WeatherCondition condition) =>
        condition switch
        {
            WeatherCondition.Clear => "Clear",
            WeatherCondition.Cloudy => "Cloudy",
            WeatherCondition.Rainy => "Rain",
            WeatherCondition.Snowy => "Snow",
            WeatherCondition.Foggy => "Fog",
            WeatherCondition.Haze => "Haze",
            WeatherCondition.Stormy => "Storm",
            _ => "Unknown"
        };

    // parseWeatherCondition(code, description): description text wins, then wttr.in
    // numeric codes, then WMO codes (Open-Meteo), else unknown — exactly the Mac order.
    public static WeatherCondition Resolve(int? code, string description)
    {
        var match = ResolveFromDescription(description);
        if (match is { } fromText)
        {
            return fromText;
        }

        if (code is not { } observed) return WeatherCondition.Unknown;
        var fromWttr = ResolveFromWttrCode(observed);
        if (fromWttr is { } wttr)
        {
            return wttr;
        }

        var fromWmo = ResolveFromWmoCode(observed);
        if (fromWmo is { } wmo)
        {
            return wmo;
        }

        return WeatherCondition.Unknown;
    }

    private static WeatherCondition? ResolveFromDescription(string description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        var text = description.ToLowerInvariant();

        if (text.Contains("haze") || text.Contains("smoke") || text.Contains("mist"))
        {
            return WeatherCondition.Haze;
        }

        if (text.Contains("fog"))
        {
            return WeatherCondition.Foggy;
        }

        if (text.Contains("thunder") || text.Contains("storm"))
        {
            return WeatherCondition.Stormy;
        }

        if (text.Contains("rain") || text.Contains("drizzle") || text.Contains("shower"))
        {
            return WeatherCondition.Rainy;
        }

        if (text.Contains("snow") || text.Contains("sleet") || text.Contains("blizzard"))
        {
            return WeatherCondition.Snowy;
        }

        if (text.Contains("cloud") || text.Contains("overcast"))
        {
            return WeatherCondition.Cloudy;
        }

        if (text.Contains("clear") || text.Contains("sunny") || text.Contains("fair"))
        {
            return WeatherCondition.Clear;
        }

        return null;
    }

    private static WeatherCondition? ResolveFromWttrCode(int code)
    {
        switch (code)
        {
            case 113:
                return WeatherCondition.Clear;
            case 116:
            case 119:
            case 122:
                return WeatherCondition.Cloudy;
            case 143:
                return WeatherCondition.Haze;
            case 248:
            case 260:
                return WeatherCondition.Foggy;
        }

        if (WttrRainCodes.Contains(code))
        {
            return WeatherCondition.Rainy;
        }

        if (WttrSnowCodes.Contains(code))
        {
            return WeatherCondition.Snowy;
        }

        if (WttrThunderCodes.Contains(code))
        {
            return WeatherCondition.Stormy;
        }

        return null;
    }

    private static WeatherCondition? ResolveFromWmoCode(int code)
    {
        if (code == 0)
        {
            return WeatherCondition.Clear;
        }

        if (code is >= 1 and <= 3)
        {
            return WeatherCondition.Cloudy;
        }

        if (code is 45 or 48)
        {
            return WeatherCondition.Foggy;
        }

        if (code is >= 51 and <= 67)
        {
            return WeatherCondition.Rainy;
        }

        if (code is (>= 71 and <= 77) or 85 or 86)
        {
            return WeatherCondition.Snowy;
        }

        if (code is >= 95 and <= 99)
        {
            return WeatherCondition.Stormy;
        }

        return null;
    }

    private static readonly HashSet<int> WttrRainCodes = new()
    {
        176, 263, 266, 281, 284, 293, 296, 299, 302, 305, 308, 311, 314, 353, 356, 359
    };

    private static readonly HashSet<int> WttrSnowCodes = new()
    {
        179, 227, 230, 320, 323, 326, 329, 332, 335, 338, 350, 368, 371, 374, 377
    };

    private static readonly HashSet<int> WttrThunderCodes = new()
    {
        200, 386, 389, 392, 395
    };
}

// =====================================================================================
//  AQI — China-standard PM2.5->AQI (matches the Mac calculateAQI), visibility estimate,
//  and the AQI-color threshold buckets (green/yellow/orange/red/purple/brown).
// =====================================================================================

internal static class WeatherAqi
{
    public static int FromPm25(double pm25)
    {
        if (pm25 <= 0)
        {
            return 0;
        }

        double aqi = pm25 switch
        {
            <= 35 => pm25 * 50 / 35,
            <= 75 => 50 + (pm25 - 35) * 50 / 40,
            <= 115 => 100 + (pm25 - 75) * 50 / 40,
            <= 150 => 150 + (pm25 - 115) * 50 / 35,
            <= 250 => 200 + (pm25 - 150),
            _ => 300 + (pm25 - 250) * 200 / 250
        };

        return (int)aqi;
    }

    public static int EstimateFromVisibility(double visibilityKm) =>
        visibilityKm switch
        {
            >= 10 => 50,
            >= 7 => 100,
            >= 4 => 150,
            >= 2 => 200,
            >= 1 => 250,
            _ => 300
        };

    // 0-49 green | 50-99 yellow | 100-149 orange | 150-199 red | 200-299 purple | >=300 brown
    public static string TintKey(int aqi) =>
        aqi switch
        {
            < 50 => "SkyBridgeWeatherAqiGreenBrush",
            < 100 => "SkyBridgeWeatherAqiYellowBrush",
            < 150 => "SkyBridgeWeatherAqiOrangeBrush",
            < 200 => "SkyBridgeWeatherAqiRedBrush",
            < 300 => "SkyBridgeWeatherAqiPurpleBrush",
            _ => "SkyBridgeWeatherAqiBrownBrush"
        };
}

// Distinct exception type so the VM coordinator can show the message verbatim in the
// error/retry state without leaking a raw HttpRequestException stack to the UI.
public sealed class WeatherUnavailableException : Exception
{
    public WeatherUnavailableException(string message)
        : base(message)
    {
    }
}
