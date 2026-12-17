using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FastTranslation.Server.Api;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class AdminOverviewTests : IDisposable
{
    private const string Overview = "/api/v1/admin/overview";
    private readonly ManualTimeProvider _clock = new(
        new DateTimeOffset(2026, 12, 1, 15, 59, 59, TimeSpan.Zero).ToUnixTimeSeconds());
    private readonly ServerFactory _factory;
    private readonly HttpClient _client;
    private readonly AccountStore _accounts;

    public AdminOverviewTests()
    {
        _factory = new ServerFactory { Clock = _clock };
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
        _accounts = _factory.Services.GetRequiredService<AccountStore>();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task Overview_rejects_missing_or_incorrect_admin_token()
    {
        using var client = _factory.CreateClient();
        using var missing = await client.GetAsync(Overview);
        Assert.Equal(HttpStatusCode.Forbidden, missing.StatusCode);
        client.DefaultRequestHeaders.Add(AdminEndpoints.HeaderName, "invalid");
        using var invalid = await client.GetAsync(Overview);
        Assert.Equal(HttpStatusCode.Forbidden, invalid.StatusCode);
    }

    [Fact]
    public async Task Range_must_be_paired_valid_ordered_and_at_most_ninety_days_through_today()
    {
        foreach (var query in new[]
        {
            "from=2026-12-01", "to=2026-12-01", "from=2026-11-31&to=2026-12-01",
            "from=2026-12-01&to=2026-11-30", "from=2026-12-01&to=2026-12-02",
            "from=2026-09-02&to=2026-12-01", "from=0001-01-01&to=0001-01-01"
        })
        {
            using var response = await _client.GetAsync($"{Overview}?{query}");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        var valid = await ReadAsync("?from=2026-09-03&to=2026-12-01");
        Assert.Equal(90, valid.GetProperty("days").GetArrayLength());
    }

    [Fact]
    public async Task Beijing_midnight_splits_users_and_usage_but_not_the_rolling_activity_window()
    {
        var expired = _accounts.CreateUser("expired@example.com", "hash", PlanTier.Standard, _clock.Unix + 301);
        Record(expired, "first", _clock.Unix);
        _clock.Advance(TimeSpan.FromSeconds(1));
        var gift = _accounts.CreateUser("gift@example.com", "hash", PlanTier.Light);
        Record(gift, "boundary", _clock.Unix);
        Assert.Equal(2, (await ReadAsync()).GetProperty("active5m").GetInt32());
        _clock.Advance(TimeSpan.FromSeconds(300));
        Record(expired, "first", _clock.Unix - 299);
        Record(expired, "second", _clock.Unix);
        var future = Register("future");
        Record(future, "future", _clock.Unix + 1);
        Assert.True(_accounts.SetDisabled(gift.Id, true));

        var result = await ReadAsync();
        Assert.Equal(_clock.Unix, result.GetProperty("asOfUnix").GetInt64());
        Assert.Equal("2026-12-02", result.GetProperty("today").GetString());
        Assert.Equal(2, result.GetProperty("todayNew").GetInt32());
        Assert.Equal(1, result.GetProperty("active5m").GetInt32());
        Assert.Equal(3, result.GetProperty("totalUsers").GetInt32());
        Assert.Equal(2, result.GetProperty("plans").GetProperty("free").GetInt32());
        Assert.Equal(1, result.GetProperty("plans").GetProperty("light").GetInt32());
        var days = result.GetProperty("days");
        Assert.Equal(14, days.GetArrayLength());
        Assert.Equal("2026-12-01", days[12].GetProperty("day").GetString());
        Assert.Equal(1, days[12].GetProperty("newUsers").GetInt32());
        Assert.Equal(1, days[12].GetProperty("activeUsers").GetInt32());
        Assert.Equal(2, days[13].GetProperty("newUsers").GetInt32());
        Assert.Equal(2, days[13].GetProperty("activeUsers").GetInt32());
        Assert.DoesNotContain("@example.com", result.GetRawText());
        Assert.DoesNotContain(expired.Id.ToString("D"), result.GetRawText());
    }

    [Fact]
    public async Task Missing_coverage_and_empty_denominator_are_not_zero_conversions()
    {
        var initial = await ReadAsync("?from=2026-12-01&to=2026-12-01");
        Assert.Equal("2026-12-02", initial.GetProperty("firstReceiptDay").GetString());
        AssertMissing(initial.GetProperty("days")[0], "paidCents", "before_coverage");
        AssertMissing(initial.GetProperty("cohort"), "converted", "before_coverage");
        _clock.Advance(TimeSpan.FromDays(16));
        var covered = await ReadAsync();
        AssertMissing(covered.GetProperty("cohort"), "converted", "empty");
        Assert.Equal(0L, covered.GetProperty("days")[0].GetProperty("paidCents").GetInt64());
    }

    [Fact]
    public async Task First_payment_counts_people_once_and_excludes_tests_and_the_168th_hour_boundary()
    {
        Register("before");
        _clock.Advance(TimeSpan.FromSeconds(1));
        var payer = Register("payer");
        var late = Register("late");
        await ConfirmAsync(payer, "paid", 1234);
        await ConfirmAsync(payer, "paid", 456);
        await ConfirmAsync(Register("test"), "test", 500);
        _clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromSeconds(1));
        Register("last");
        _clock.Advance(TimeSpan.FromSeconds(1));
        Register("immature");
        await ConfirmAsync(late, "paid", 800);
        _clock.Advance(TimeSpan.FromDays(7));

        var result = await ReadAsync("?from=2026-12-02&to=2026-12-02");
        var cohort = result.GetProperty("cohort");
        Assert.Equal("2026-12-02", cohort.GetProperty("from").GetString());
        Assert.Equal("2026-12-08", cohort.GetProperty("to").GetString());
        Assert.Equal(4, cohort.GetProperty("registered").GetInt32());
        Assert.Equal(1, cohort.GetProperty("converted").GetInt32());
        Assert.Equal(1690L, result.GetProperty("days")[0].GetProperty("paidCents").GetInt64());
        Assert.Equal(0, result.GetProperty("todayNew").GetInt32());
        Assert.DoesNotContain("synthetic-ref", result.GetRawText());
        Assert.True(_accounts.DeleteUser(payer.Id, payer.Email));
        var after = await ReadAsync("?from=2026-12-02&to=2026-12-02");
        Assert.Equal(1690L, after.GetProperty("days")[0].GetProperty("paidCents").GetInt64());
        Assert.Equal(3, after.GetProperty("cohort").GetProperty("registered").GetInt32());
        Assert.Equal(0, after.GetProperty("cohort").GetProperty("converted").GetInt32());
    }

    [Fact]
    public async Task Unclassified_confirmation_invalidates_its_day_and_affected_cohort()
    {
        _clock.Advance(TimeSpan.FromSeconds(1));
        await ConfirmAsync(Register("legacy"), null, 200);
        _clock.Advance(TimeSpan.FromDays(14));
        var result = await ReadAsync("?from=2026-12-02&to=2026-12-03");
        AssertMissing(result.GetProperty("days")[0], "paidCents", "unclassified");
        AssertMissing(result.GetProperty("cohort"), "converted", "unclassified");
        Assert.Equal(0L, result.GetProperty("days")[1].GetProperty("paidCents").GetInt64());
    }

    private static void AssertMissing(JsonElement row, string field, string reason)
    {
        Assert.Equal(JsonValueKind.Null, row.GetProperty(field).ValueKind);
        Assert.Equal(reason, row.GetProperty("reason").GetString());
    }

    private Task<JsonElement> ReadAsync(string range = "") => _client.GetFromJsonAsync<JsonElement>(Overview + range);

    private UserRecord Register(string name) => _accounts.CreateUser($"{name}@example.com", "hash", PlanTier.Free);

    private void Record(UserRecord user, string fingerprint, long at)
    {
        var device = Assert.IsType<DeviceRecord>(_accounts.RegisterDevice(user.Id, fingerprint, "pc").Device);
        Assert.True(_accounts.RecordUsage(user.Id, device.Id, 1, "synthetic", 1, 1, 1, at, "gateway"));
    }

    private async Task ConfirmAsync(UserRecord user, string? receipt, int cents)
    {
        var orders = _factory.Services.GetRequiredService<OrderStore>();
        var order = Assert.IsType<OrderRecord>(orders.Create(user.Id, PlanTier.Light, "monthly", 30, cents, _clock.Unix));
        Assert.Equal(OrderStore.SubmitResult.Ok,
            orders.Submit(order.Id, user.Id, "wechat", $"synthetic-ref-{order.Id:N}", _clock.Unix));
        var query = receipt is null ? "" : $"?receipt={receipt}";
        using var response = await _client.PostAsync($"/api/v1/admin/orders/{order.Id}/confirm{query}", null);
        response.EnsureSuccessStatusCode();
    }
}
