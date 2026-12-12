using System.Collections.ObjectModel;
using System.Net;
using System.Text.Json;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.ViewModels;

internal static class WeatherReadingTests
{
    internal static readonly (string Name, Func<Task> Run)[] Cases =
    [
        ("weather rejects incomplete and nonfinite observations on both providers", Required),
        ("weather preserves real zero and negative observations and identifies a retry by IP", Valid),
        ("weather rejects invalid JSON shapes and never infers clear skies from missing observations", Shape),
        ("weather retry preserves the last reading after failure and clears the error on recovery", Retry)
    ];
    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    internal sealed class Replies(params string[] responses) : HttpMessageHandler
    {
        internal readonly List<string> Calls = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var address = request.RequestUri ?? throw new InvalidOperationException("Missing weather endpoint.");
            Calls.Add(address.Host + address.AbsolutePath);
            if (Calls.Count > responses.Length) throw new InvalidOperationException("Unexpected additional weather request.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(responses[Calls.Count - 1]) });
        }
    }

    internal static WeatherClient Create(HttpClient client, bool located) =>
        new(client, () => Task.FromResult<(double, double)?>(located ? (1, 2) : null), () => "offline");
    private static async Task<WeatherSnapshot?> Sample(bool located, params string[] replies)
    {
        using var handler = new Replies(replies);
        using var transport = new HttpClient(handler);
        WeatherSnapshot? result;
        try { result = await Create(transport, located).BuildReadOnlySnapshotAsync(); }
        catch (WeatherUnavailableException) { result = null; }
        Check(handler.Calls.Count == replies.Length, "Invalid reading changed the provider order or request count.");
        return result;
    }

    private const string Good = """{"current_condition":[{"temp_C":"21","humidity":"71","windspeedKmph":"12","weatherCode":"113"}]}""";
    private const string Incomplete = """{"current_condition":[{"humidity":"71","windspeedKmph":"12","weatherCode":"113"}]}""";

    private static async Task Required()
    {
        var failures = new List<string>();
        foreach (var field in new[] { "temperature", "humidity", "wind" })
        foreach (var invalid in new[] { "missing", "null", "\"N/A\"", "\"NaN\"", "\"-Infinity\"", "1e999", "false", "[]", "{}" })
        {
            var wt = JsonSerializer.Deserialize<JsonElement>(Good).GetProperty("current_condition")[0].Deserialize<Dictionary<string,JsonElement>>()!;
            var main = new Dictionary<string,object?> { ["humidity"]=70, ["temp"]=21 };
            var wind = new Dictionary<string,object?> { ["speed"]=3 };
            var wtKey = field switch { "temperature" => "temp_C", "wind" => "windspeedKmph", _ => "humidity" };
            var group = field == "wind" ? wind : main;
            var key = field switch { "temperature" => "temp", "wind" => "speed", _ => "humidity" };
            if (invalid == "missing") { wt.Remove(wtKey); group.Remove(key); }
            else { wt[wtKey] = JsonSerializer.Deserialize<JsonElement>(invalid); group[key] = wt[wtKey]; }
            var weather = JsonSerializer.Serialize(new { current_condition = new[] { wt } });
            var open = JsonSerializer.Serialize(new { main, wind, weather = new[] { new { main = "Clouds" } } });
            if (await Sample(false, weather) is not null) failures.Add($"wttr {field} {invalid}");
            if (await Sample(true, open, "{}", "{}") is not null) failures.Add($"open {field} {invalid}");
        }
        Check(failures.Count == 0, string.Join(",", failures));
    }
    private static async Task Valid()
    {
        var zero = await Sample(false, """{"current_condition":[{"temp_C":0,"humidity":0,"windspeedKmph":0,"weatherCode":"113"}]}""");
        Check(zero is { Temperature:"0°", Humidity:"0%", WindSpeed:"0km/h", Source:"wttr.in (approx)" }, "A real zero disappeared.");
        var subzero = await Sample(true, """{"main":{"temp":-5,"humidity":0},"wind":{"speed":5},"weather":[{"main":"Snow"}]}""");
        Check(subzero is { Temperature:"-5°", Humidity:"0%", WindSpeed:"18km/h", ConditionKey:"Snowy", Source:"OpenWeatherMap" }, "Lost signed temperature or wind units.");
        Check(await Sample(true, """{"main":{"humidity":9},"wind":{"speed":2}}""", Good)
            is { Temperature:"21°", Source:"wttr.in" }, "Did not advance to the coordinate source.");
        Check(await Sample(true, "{}", Incomplete, Good) is { Temperature:"21°", Source:"wttr.in (approx)" },
            "The IP fallback replaced its actual location source.");
    }
    private static async Task Shape()
    {
        foreach (var body in new[] { "null", "[]", "{", "{}", """{"current_condition":[null]}""", """{"current_condition":[{}]}""",
            Good.Replace("\"71\"", "101"), Good.Replace("\"12\"", "-1"), Good.Replace("\"21\"", "-101") })
            Check(await Sample(false, body) is null, "Malformed weather was accepted.");
        var unknown = await Sample(true, """{"main":{"temp":0,"humidity":10},"wind":{"speed":0}}""");
        Check(unknown is { Temperature:"0°", ConditionKey:"Unknown" }, "Missing weather type became clear skies.");
        var noCode = await Sample(false, """{"current_condition":[{"temp_C":"0","humidity":"4","windspeedKmph":"0"}]}""");
        Check(noCode?.ConditionKey == "Unknown", "Missing condition code became a real WMO zero.");
    }
    private static async Task Retry()
    {
        using var replies = new Replies(Incomplete,Good,Incomplete,Good.Replace("\"21\"", "\"9\""));
        using var transport = new HttpClient(replies);
        var metrics = new ObservableCollection<WeatherMetricView>();
        string phase = "", temperature = "", error = "", freshness = "";
        var coordinator = new WeatherStateCoordinator(Create(transport,false), metrics, v => phase=v, _=>{}, v=>temperature=v,
            _=>{}, _=>{}, _=>{}, v=>freshness=v, v=>error=v, _=>{});
        await coordinator.RefreshAsync();
        Check(phase=="Error" && temperature=="" && error!="" && metrics.Count==0, "Initial failure showed invented readings.");
        await coordinator.RefreshAsync();
        Check(phase=="Loaded" && temperature=="21°" && error=="" && metrics.Count==2, "Retry failed to recover.");
        await coordinator.RefreshAsync();
        Check(phase=="Loaded" && temperature=="21°" && error!="" && freshness=="" && metrics.Count==2, "A failure replaced the last real observation.");
        await coordinator.RefreshAsync();
        Check(phase=="Loaded" && temperature=="9°" && error=="" && freshness!="" && replies.Calls.Count==4, "Retry left stale data.");
    }
}
