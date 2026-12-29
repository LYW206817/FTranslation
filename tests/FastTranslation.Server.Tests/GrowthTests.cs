using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FastTranslation.Server.Api;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class GrowthTests : IDisposable
{
    private const string Growth = "/api/v1/admin/growth";
    private const string Import = "/api/v1/admin/distribution/cdn";
    private const string Events = "/api/v1/distribution/events";
    private const string Site = "/api/v1/site/events";
    private const string Version = "1.5.15";
    private readonly ManualTimeProvider _clock = new(
        new DateTimeOffset(2026, 10, 31, 15, 59, 59, TimeSpan.Zero).ToUnixTimeSeconds());
    private readonly ServerFactory _factory;
    private readonly HttpClient _admin;
    private readonly HttpClient _client;
    private readonly Guid _id = Guid.NewGuid();

    public GrowthTests()
    {
        _factory = new ServerFactory { Clock = _clock };
        _admin = _factory.CreateClient();
        _admin.DefaultRequestHeaders.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _admin.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task Sensitive_queries_and_transfer_receipts_require_admin_and_validate_ranges()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.GetAsync(Growth)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.PostAsJsonAsync(Import, Batch(0, 100))).StatusCode);
        foreach (var q in new[] { "days=0", "days=91", "days=2&from=2026-10-30&to=2026-10-31",
            "from=2026-10-25", "from=2026-10-30&to=2026-11-01", "from=2026-07-01&to=2026-10-31" })
            Assert.Equal(HttpStatusCode.BadRequest, (await _admin.GetAsync(Growth + "?" + q)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync(Import, Batch(50, 51))).StatusCode);
        using var response = await _admin.GetAsync(Growth + "?days=1");
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var data = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Empty(data.GetProperty("distribution").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("days")[0].GetProperty("web").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("firstDistribution").ValueKind);
    }

    [Fact]
    public async Task Log_ranges_require_matching_click_version_and_every_byte_even_after_restart()
    {
        Assert.Equal(0, await ImportAsync(Batch(0, 100)));
        _client.DefaultRequestHeaders.Add("Origin", "http://localhost");
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("SiteBrowser/1.0");
        var click = new SiteEvent(Guid.NewGuid(), "direct", "windows", "download", _id, Version);
        (await _client.PostAsJsonAsync(Site, click)).EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync(Site, click)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Site, click with { Kind = "view" })).StatusCode);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0, await ImportAsync(Batch(0, 100) with { Version = "9.0.0" }));
        Assert.Equal(0, await ImportAsync(Batch(0, 65)));
        Assert.Equal(0, await ImportAsync(Batch(0, 65)));
        Assert.Equal(0, await ImportAsync(Batch(66, 34)));
        Assert.Equal(0, await ImportAsync(Batch(0, 65) with { Size = 65 }));
        _factory.Services.GetRequiredService<ServerDatabase>().Initialize();
        Assert.Equal(1, await ImportAsync(Batch(64, 5)));
        Assert.Equal(0, await ImportAsync(Batch(0, 100)));
        var response = await ReadAsync("days=2");
        Assert.Equal(1, response.GetProperty("days")[0].GetProperty("web").GetProperty("clicks").GetInt32());
        Assert.Equal(1, Count(response, "web", "click"));
        Assert.Equal(1, Count(response, "web", "started"));
        Assert.Equal(1, Count(response, "web", "complete"));
        Assert.Equal(0, Count(await ReadAsync("days=1"), "web", "complete"));
        Assert.DoesNotContain(_id.ToString(), response.GetRawText());
    }

    [Fact]
    public async Task Completed_visitors_use_the_click_day_even_if_both_downloads_finish_tomorrow()
    {
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        _client.DefaultRequestHeaders.Add("Origin", "http://localhost");
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("SiteBrowser/1.0");
        var item = new SiteEvent(Guid.NewGuid(), "direct", "windows", "download", _id, Version);
        (await _client.PostAsJsonAsync(Site, item)).EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync(Site, item with { Transfer = second })).EnsureSuccessStatusCode();
        _clock.Advance(TimeSpan.FromSeconds(1));
        (await _client.PostAsJsonAsync(Site, item with { Transfer = third })).EnsureSuccessStatusCode();
        var site = await _admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/site-stats?all=true");
        var pending = site.GetProperty("days")[0].GetProperty("transfer");
        Assert.Equal(2, pending.GetProperty("tracked").GetInt32());
        Assert.Equal(JsonValueKind.Null, pending.GetProperty("completedVisitors").ValueKind);
        var database = _factory.Services.GetRequiredService<ServerDatabase>();
        using (var connection = database.Open())
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM distribution_day_visitors";
            Assert.Equal(1L, cmd.ExecuteScalar());
        }
        Assert.Equal(3, await ImportAsync(new TransferBatch(Version, 100,
            [new(second, 0, 100), new(third, 0, 100), new(_id, 0, 100)])));
        var report = await ReadAsync("days=2");
        Assert.Equal(3, Count(report, "web", "complete"));
        Assert.Equal(2, Count(report, "web", "completedVisitors"));
        Assert.Equal(1, Count(await ReadAsync("days=1"), "web", "completedVisitors"));
        site = await _admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/site-stats?all=true");
        var firstDay = site.GetProperty("days")[0].GetProperty("transfer");
        Assert.Equal(2, firstDay.GetProperty("complete").GetInt32());
        Assert.Equal(2, firstDay.GetProperty("started").GetInt32());
        Assert.Equal(1, firstDay.GetProperty("completedVisitors").GetInt32());
        Assert.Equal(1, site.GetProperty("days")[1].GetProperty("transfer").GetProperty("completedVisitors").GetInt32());
        Assert.DoesNotContain(_id.ToString(), site.GetRawText());
        _clock.Advance(TimeSpan.FromDays(8));
        Assert.Equal(0, await ImportAsync(Batch(0, 100)));
        Assert.Equal(2, Count(await ReadAsync("days=14"), "web", "completedVisitors"));
    }

    [Fact]
    public async Task Anonymous_events_reject_extra_fields_bad_clocks_and_browser_spoofed_completions()
    {
        var data = Event("installed");
        foreach (object invalid in new object[] { data with { Channel = "web", Kind = "complete" },
            data with { At = _clock.Unix + 301 }, data with { At = _clock.Unix - 604801 },
            data with { Version = "bad" }, data with { Attempt = Guid.Empty }, data with { Launch = "manual" },
            data with { Kind = "firstOpen" }, new { data.Attempt, data.Version, data.Channel, data.Kind, data.At, email = "x" } })
            Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Events, invalid)).StatusCode);
        _client.DefaultRequestHeaders.Add("Origin", "http://localhost");
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.PostAsJsonAsync(Events, data)).StatusCode);
    }

    [Fact]
    public async Task Out_of_order_retry_nested_launch_and_update_never_inflate_new_installs()
    {
        var setup = Event("setup");
        var install = Event("installed");
        _clock.Advance(TimeSpan.FromSeconds(1));
        var open = Event("firstOpen") with { Launch = "setup" };
        await SendAsync(open, open, install, setup, install, setup, Event("cancelled"), install with { Channel = "upgrade" });
        var upgrade = Event("installed") with { Channel = "upgrade", Attempt = Guid.NewGuid() };
        await SendAsync(upgrade, upgrade with { Kind = "firstOpen", Launch = "update" },
            upgrade with { Attempt = Guid.NewGuid(), Kind = "verified" },
            Event("active") with { Channel = "client", Launch = "manual", Attempt = Guid.NewGuid() });
        var data = await ReadAsync("days=2");
        foreach (var key in new[] { "installed", "setup", "firstOpen", "firstOpen.setup", "succeeded24h", "opened7d" })
            Assert.Equal(1, Count(data, "new", key));
        Assert.Equal(0, Count(data, "new", "cancelled"));
        Assert.Equal(1, Count(data, "upgrade", "verified"));
        Assert.Equal(1, Count(data, "upgrade", "installed"));
        Assert.Equal(1, Count(data, "upgrade", "firstOpen.update"));
        Assert.Equal(1, Count(data, "client", "active.manual"));
        data = await ReadAsync("days=1");
        Assert.Equal(0, Count(data, "new", "installed"));
        Assert.Equal(1, Count(data, "new", "firstOpen"));
        Assert.Equal(0, Count(data, "new", "opened7d"));
    }

    [Fact]
    public async Task Late_open_is_reported_without_backdating_the_seven_day_rate_or_replaying_deleted_receipts()
    {
        var installed = Event("installed");
        await SendAsync(installed);
        _clock.Advance(TimeSpan.FromDays(7));
        await SendAsync(Event("firstOpen") with { Launch = "manual" }, installed);
        _clock.Advance(TimeSpan.FromDays(9));
        await SendAsync(Event("cancelled") with { Attempt = Guid.NewGuid(), Channel = "repair" });
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Events, installed)).StatusCode);
        var data = await ReadAsync("days=30");
        Assert.Equal(1, Count(data, "new", "installed"));
        Assert.Equal(0, Count(data, "new", "opened7d"));
        Assert.Equal(1, Count(data, "new", "firstOpen.manual"));
        Assert.Equal(1, Count(data, "repair", "cancelled"));
    }

    [Fact]
    public async Task Dedicated_probe_cannot_inflate_activity_signup_or_retention()
    {
        var accounts = _factory.Services.GetRequiredService<AccountStore>();
        var probe = accounts.CreateUser("check@example.test", "h", PlanTier.Free);
        var real = accounts.CreateUser("person@example.test", "h", PlanTier.Free);
        var device = Assert.IsType<DeviceRecord>(
            accounts.RegisterDevice(probe.Id, "ft-synthetic-probe", "synthetic-probe").Device);
        var day = _clock.Unix;
        Assert.True(accounts.RecordUsage(probe.Id, device.Id, 1, "synthetic", 1, 1, 1, day, "gateway"));
        Record(real, day, "ft-synthetic-probe");
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.True(accounts.RecordUsage(probe.Id, device.Id, 1, "synthetic", 1, 1, 1, _clock.Unix, "gateway"));
        _clock.Advance(TimeSpan.FromDays(1));
        var data = await ReadAsync("days=3");
        var row = data.GetProperty("days")[0];
        Assert.Equal(1, row.GetProperty("active").GetInt32());
        Assert.Equal(1, row.GetProperty("registered").GetInt32());
        Assert.Equal(1, row.GetProperty("firstUse").GetInt32());
        Assert.Equal(0, row.GetProperty("d1").GetInt32());
        Assert.Equal(1, data.GetProperty("activity").GetProperty("period").GetInt32());
    }

    [Fact]
    public async Task Active_windows_and_day_retention_use_distinct_accounts_and_only_mature_cohorts()
    {
        _clock.Advance(TimeSpan.FromSeconds(1));
        var accounts = _factory.Services.GetRequiredService<AccountStore>();
        var a = accounts.CreateUser("a@example.test", "h", PlanTier.Free);
        var b = accounts.CreateUser("b@example.test", "h", PlanTier.Free);
        var start = _clock.Unix;
        Record(a, start, "a1");
        Record(a, start + 1, "a2");
        Record(b, start + 2, "b1");
        await ConfirmAsync(a, "paid");
        await ConfirmAsync(b, "test");
        _clock.Advance(TimeSpan.FromDays(1));
        Record(a, _clock.Unix, "a1");
        var latest = (await ReadAsync("days=2")).GetProperty("days")[0];
        Assert.Equal(2, latest.GetProperty("firstUse").GetInt32());
        Assert.Equal(JsonValueKind.Null, latest.GetProperty("d1").ValueKind);
        _clock.Advance(TimeSpan.FromDays(6));
        Record(a, _clock.Unix, "a2");
        _clock.Advance(TimeSpan.FromDays(23));
        Record(b, _clock.Unix, "b1");
        _clock.Advance(TimeSpan.FromDays(1));
        var report = await ReadAsync("from=2026-11-01&to=2026-11-01");
        var day = report.GetProperty("days")[0];
        foreach (var key in new[] { "d1", "d7", "d30", "paid7d" })
            Assert.Equal(1, day.GetProperty(key).GetInt32());
        Assert.Equal(2, day.GetProperty("registered").GetInt32());
        Assert.Equal(2, day.GetProperty("used24h").GetInt32());
        Assert.DoesNotContain("@example.test", report.GetRawText());
        var activity = (await ReadAsync("days=32")).GetProperty("activity");
        Assert.Equal(0, activity.GetProperty("daily").GetInt32());
        Assert.Equal(1, activity.GetProperty("weekly").GetInt32());
        Assert.Equal(2, activity.GetProperty("monthly").GetInt32());
        Assert.Equal(2, activity.GetProperty("period").GetInt32());
        var later = await ReadAsync("from=2026-11-02&to=2026-11-02");
        Assert.Equal(0, later.GetProperty("days")[0].GetProperty("firstUse").GetInt32());
    }

    private DistributionEvent Event(string kind) => new(_id, Version, "new", kind, _clock.Unix, null);
    private TransferBatch Batch(long start, long bytes) => new(Version, 100, [new(_id, start, bytes)]);
    private async Task<JsonElement> ReadAsync(string args) => await _admin.GetFromJsonAsync<JsonElement>(Growth + "?" + args);

    private static long Count(JsonElement data, string channel, string metric) =>
        data.GetProperty("distribution").EnumerateArray().Where(row => row.GetProperty("channel").GetString() == channel
            && row.GetProperty("key").GetString() == metric).Sum(row => row.GetProperty("count").GetInt64());

    private async Task<int> ImportAsync(TransferBatch batch)
    {
        using var response = await _admin.PostAsJsonAsync(Import, batch);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("completed").GetInt32();
    }

    private async Task SendAsync(params DistributionEvent[] events)
    {
        foreach (var item in events)
            Assert.Equal(HttpStatusCode.NoContent, (await _client.PostAsJsonAsync(Events, item)).StatusCode);
    }

    private void Record(UserRecord user, long time, string fingerprint)
    {
        var accounts = _factory.Services.GetRequiredService<AccountStore>();
        var device = Assert.IsType<DeviceRecord>(accounts.RegisterDevice(user.Id, fingerprint, "pc").Device);
        Assert.True(accounts.RecordUsage(user.Id, device.Id, 1, "synthetic", 1, 1, 1, time, "gateway"));
    }

    private async Task ConfirmAsync(UserRecord user, string receipt)
    {
        var orders = _factory.Services.GetRequiredService<OrderStore>();
        var order = Assert.IsType<OrderRecord>(orders.Create(user.Id, PlanTier.Light, "monthly", 30, 500, _clock.Unix));
        Assert.Equal(OrderStore.SubmitResult.Ok, orders.Submit(order.Id, user.Id, "wechat", $"ref-{order.Id:N}", _clock.Unix));
        using var response = await _admin.PostAsync($"/api/v1/admin/orders/{order.Id}/confirm?receipt={receipt}", null);
        response.EnsureSuccessStatusCode();
    }
}
