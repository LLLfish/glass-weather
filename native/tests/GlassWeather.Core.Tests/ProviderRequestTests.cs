using System.Net;
using System.Text.Json;
using GlassWeather.Core.Providers;
using Xunit;
using static GlassWeather.Core.WeatherJson;

namespace GlassWeather.Core.Tests;

// What the providers ask for and what they keep: request addresses, caching, history rows. Their parsing is in GoldenTests.
public sealed class ProviderRequestTests
{
    [Fact]
    public async Task NearbyStationsKeepsADefaultAndAWiderSearchApart()
    {
        var loc = new Coordinates(12.34, 56.78);
        object Row(string id, double north) =>
            new { icaoId = id, site = id, siteType = new[] { "METAR" }, lat = loc.Lat + north, lon = loc.Lon, elev = 10 };
        var http = new Http(new[] { Row("AAAA", .01), Row("BBBB", .45), Row("CCCC", 1.2) });
        var metar = new Metar(http);

        var near = await metar.NearbyStationsAsync(loc, 0, default);
        Assert.Equal(["AAAA", "BBBB"], near.Select(s => s.Id));   // 60 km
        Assert.All(near, s => Assert.True(s.Km <= Metar.MaxKm));
        var far = await metar.NearbyStationsAsync(loc, 0, default, maxKm: 200, limit: 1);
        Assert.Equal("AAAA", Assert.Single(far).Id);
        Assert.Equal(2, http.Urls.Count);   // other options, another cache entry

        Assert.Equal(far, await metar.NearbyStationsAsync(loc, 0, default, maxKm: 200, limit: 1));
        Assert.Equal(near, await metar.NearbyStationsAsync(loc, 0, default));
        Assert.Equal(2, http.Urls.Count);
    }

    [Fact]
    public async Task OpenMeteoSendsAKnownElevationOnly()
    {
        var http = new Http(new { hourly = new { time = Array.Empty<string>() }, daily = new { time = Array.Empty<string>() } });
        var openMeteo = new OpenMeteo(http);

        await openMeteo.FetchModelsAsync(["om_ecmwf"], new(1, 2), 0, default, elevation: 123);
        Assert.Matches("[?&]elevation=123(?:&|$)", http.Urls[0]);
        await openMeteo.FetchModelsAsync(["om_ecmwf"], new(1, 2), 0, default);
        Assert.DoesNotContain("elevation=", http.Urls[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task MetarHistoryKeepsEveryDatedReport()
    {
        const long hour = 3_600_000;
        var t = DateTimeOffset.Parse("2026-11-17T06:00:00Z").ToUnixTimeMilliseconds();
        var http = new Http(new object[]
        {
            new { icaoId = "ZGGG", obsTime = t / 1000, temp = 18, dewp = 9, wspd = 10, cover = "CAVOK" },
            new { icaoId = "ZGSZ", obsTime = (t + hour) / 1000, temp = 19, dewp = 10, wspd = 12 },
            new { icaoId = "ZGSZ", reportTime = "2026-11-17T08:00:00.000Z", temp = 20, dewp = 11, wspd = 8 },
            new { icaoId = "ZGGG", obsTime = (t + 2 * hour) / 1000, temp = (int?)null, wxString = "-SHRA" },
            new { icaoId = "ZGGG", reportTime = "not a date", temp = 21 }
        });

        var reports = await new Metar(http).HistoryAsync(["ZGGG", "ZGSZ"], 72, default);

        Assert.Equal("https://aviationweather.gov/api/data/metar?ids=ZGGG,ZGSZ&format=json&hours=72", Assert.Single(http.Urls));
        Assert.Equal(4, reports.Count);   // the undated one is dropped
        Assert.Equal(("ZGGG", t, 18d, 9d, false),
            (reports[0].Station, reports[0].T, reports[0].Temp!.Value, reports[0].Dewpoint!.Value, reports[0].Wet));
        Assert.Equal(10 * 1.852, reports[0].Wind!.Value, 9);
        Assert.Equal("ZGSZ", reports[1].Station);
        Assert.Equal(t + 2 * hour, reports[2].T);
        // without a temperature it still says whether it rained
        Assert.Equal(new MetarReport("ZGGG", t + 2 * hour, null, null, null, true), reports[3]);
    }

    private sealed class Http(object body) : IWeatherHttp
    {
        public List<string> Urls { get; } = [];

        public Task<WeatherResponse> GetAsync(string url, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, string>? headers = null)
        {
            Urls.Add(url);
            return Task.FromResult(new WeatherResponse(HttpStatusCode.OK, ToJson(body)));
        }
    }
}
