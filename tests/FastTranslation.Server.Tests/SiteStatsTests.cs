using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FastTranslation.Server.Api;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class SiteStatsTests : IDisposable
{
    private const string Report = "/api/v1/admin/site-stats";
    private const string Events = "/api/v1/site/events";
    private readonly ManualTimeProvider _clock = new(
        new DateTimeOffset(2026, 12, 1, 15, 59, 59, TimeSpan.Zero).ToUnixTimeSeconds());
    private readonly ServerFactory _factory;
    private readonly HttpClient _site;
    private readonly HttpClient _admin;
    private readonly Guid _visitor = Guid.NewGuid();

    public SiteStatsTests()
    {
        _factory = new ServerFactory { Clock = _clock };
        _site = _factory.CreateClient();
        _site.DefaultRequestHeaders.Add("Origin", "http://localhost");
        _site.DefaultRequestHeaders.UserAgent.ParseAdd("ExampleBrowser/1.0");
        _admin = _factory.CreateClient();
        _admin.DefaultRequestHeaders.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
    }

    [Fact]
    public async Task Report_requires_admin_and_never_substitutes_zero_before_collection()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await _site.GetAsync(Report)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.GetAsync(Report + "?days=100")).StatusCode);
        using var response = await _admin.GetAsync(Report);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var data = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, data.GetProperty("firstEventUnix").ValueKind);
        Assert.Equal(7, data.GetProperty("days").GetArrayLength());
        Assert.All(data.GetProperty("days").EnumerateArray(),
            day => Assert.Equal(JsonValueKind.Null, day.GetProperty("totals").ValueKind));
    }

    [Fact]
    public async Task First_source_wins_and_repeat_downloads_count_as_one_downloader()
    {
        await SendAsync("view");
        await SendAsync("view", source: "direct");
        await SendAsync("intent");
        await SendAsync("download", source: "direct");
        await SendAsync("download");
        await SendAsync("view", Guid.NewGuid(), "baidu", "android");
        foreach (var kind in new[] { "full", "speech", "copy" }) await SendAsync(kind);

        var data = await _admin.GetFromJsonAsync<JsonElement>(Report + "?days=30");
        Assert.DoesNotContain(_visitor.ToString(), data.GetRawText());
        Assert.Equal(_clock.Unix, data.GetProperty("firstEventUnix").GetInt64());
        var today = data.GetProperty("days")[29];
        var totals = today.GetProperty("totals");
        Assert.Equal(2, totals.GetProperty("visitors").GetInt32());
        Assert.Equal(3, totals.GetProperty("views").GetInt32());
        Assert.Equal(1, totals.GetProperty("downloaders").GetInt32());
        Assert.Equal(2, totals.GetProperty("downloads").GetInt32());
        foreach (var key in new[] { "intents", "full", "speech", "copy" })
            Assert.Equal(1, totals.GetProperty(key).GetInt32());
        var sources = today.GetProperty("sources").EnumerateArray().ToDictionary(x => x.GetProperty("key").GetString()!);
        Assert.Equal(2, sources.Count);
        Assert.Equal(1, sources["github"].GetProperty("downloaders").GetInt32());
        Assert.Equal(0, sources["baidu"].GetProperty("downloaders").GetInt32());
        Assert.Equal(2, today.GetProperty("devices").GetArrayLength());
    }

    [Fact]
    public async Task Beijing_midnight_restarts_distinct_counts_without_losing_preceding_days()
    {
        await SendAsync("view");
        await SendAsync("intent");
        _clock.Advance(TimeSpan.FromSeconds(1));
        await SendAsync("download", source: "bing");
        _clock.Advance(TimeSpan.FromDays(2));
        await SendAsync("view");
        var days = (await _admin.GetFromJsonAsync<JsonElement>(Report + "?days=90")).GetProperty("days");
        Assert.Equal(JsonValueKind.Null, days[85].GetProperty("totals").ValueKind);
        Assert.Equal("2026-12-01", days[86].GetProperty("day").GetString());
        Assert.Equal(1, days[86].GetProperty("totals").GetProperty("visitors").GetInt32());
        Assert.Equal(0, days[86].GetProperty("totals").GetProperty("downloads").GetInt32());
        Assert.Equal(1, days[87].GetProperty("totals").GetProperty("downloaders").GetInt32());
        Assert.Equal("bing", days[87].GetProperty("sources")[0].GetProperty("key").GetString());
        Assert.Equal(0, days[88].GetProperty("totals").GetProperty("visitors").GetInt32());
        Assert.Equal(1, days[89].GetProperty("totals").GetProperty("visitors").GetInt32());
    }

    [Fact]
    public async Task Overlapping_clicks_do_not_duplicate_a_visitor()
    {
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => SendAsync("download")));
        var data = await _admin.GetFromJsonAsync<JsonElement>(Report);
        var totals = data.GetProperty("days")[6].GetProperty("totals");
        Assert.Equal(1, totals.GetProperty("visitors").GetInt32());
        Assert.Equal(1, totals.GetProperty("downloaders").GetInt32());
        Assert.Equal(6, totals.GetProperty("downloads").GetInt32());
    }

    [Fact]
    public async Task Rejects_foreign_origins_and_unbounded_dimensions_and_ignores_crawlers()
    {
        var body = new { visitor = _visitor, source = "direct", device = "ios", kind = "view" };
        foreach (var bad in new[] { body with { visitor = Guid.Empty }, body with { kind = "other" },
            body with { source = "https://example.com/private" }, body with { device = "custom" } })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await _site.PostAsJsonAsync(Events, bad)).StatusCode);
        }
        _site.DefaultRequestHeaders.UserAgent.ParseAdd("ExampleBot/1.0");
        await SendAsync("view");
        _site.DefaultRequestHeaders.Remove("Origin");
        _site.DefaultRequestHeaders.Add("Origin", "https://example.com");
        Assert.Equal(HttpStatusCode.Forbidden, (await _site.PostAsJsonAsync(Events, body)).StatusCode);
        var data = await _admin.GetFromJsonAsync<JsonElement>(Report);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("firstEventUnix").ValueKind);
    }

    private async Task SendAsync(string kind, Guid? visitor = null, string source = "github", string device = "windows")
    {
        using var response = await _site.PostAsJsonAsync(Events, new { visitor = visitor ?? _visitor, source, device, kind });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    public void Dispose()
    {
        _site.Dispose();
        _admin.Dispose();
        _factory.Dispose();
    }
}
