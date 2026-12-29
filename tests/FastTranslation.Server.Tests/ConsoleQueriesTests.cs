using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FastTranslation.Server.Api;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class ConsoleQueriesTests : IDisposable
{
    private const string Prefix = "/api/v1/admin/console/";
    private readonly ManualTimeProvider _clock = new(1_798_531_200);
    private readonly ServerFactory _factory;
    private readonly HttpClient _admin;
    private readonly AccountStore _accounts;

    public ConsoleQueriesTests()
    {
        _factory = new ServerFactory { Clock = _clock };
        _admin = _factory.CreateClient();
        _admin.DefaultRequestHeaders.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
        _accounts = _factory.Services.GetRequiredService<AccountStore>();
        _clock.Advance(TimeSpan.FromDays(1));
    }

    [Fact]
    public async Task All_views_require_admin_and_reject_invalid_or_unbounded_searches()
    {
        using var anonymous = _factory.CreateClient();
        foreach (var view in new[] { "orders", "codes", "accounts" })
        {
            using var denied = await anonymous.PostAsJsonAsync(Prefix + view, new { });
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            foreach (var filter in new object[] { new { limit = 201 }, new { offset = -1 }, new { status = "INVALID" },
                new { query = new string('a', 321) }, new { email = "  " }, new { method = "invalid" } })
            {
                using var invalid = await _admin.PostAsJsonAsync(Prefix + view, filter);
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            }
        }
    }

    [Fact]
    public async Task Accounts_match_effective_tier_expiry_and_literal_search_across_pages()
    {
        var user = _accounts.CreateUser("a_b@example.test", "private", PlanTier.Standard, _clock.Unix + 604800);
        _accounts.CreateUser("axb@example.test", "private", PlanTier.Standard, _clock.Unix);
        _accounts.CreateUser("m@example.test", "private", PlanTier.Max);
        _accounts.SetDisabled(user.Id, true);
        var page = await Read("accounts", new { status = "expire", query = "_b", plan = "standard" });
        Assert.Equal(1, page.GetProperty("total").GetInt32());
        Assert.Equal(2, page.GetProperty("summary").GetProperty("member").GetInt32());
        Assert.Equal(1, page.GetProperty("summary").GetProperty("off").GetInt32());
        Assert.Equal(Plans.StandardMonthlyChars, page.GetProperty("summary").GetProperty("quotas").GetProperty("standard").GetInt32());
        Assert.DoesNotContain("private", page.GetRawText());
        var matched = await Read("accounts", new { plan = "free" });
        Assert.Equal("axb@example.test", matched.GetProperty("items")[0].GetProperty("email").GetString());
        var second = await Read("accounts", new { limit = 1, offset = 1 });
        Assert.Equal(3, second.GetProperty("total").GetInt32());
        Assert.Single(second.GetProperty("items").EnumerateArray());
        Assert.Equal(0, (await Read("accounts", new { email = "b@example.test" })).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Orders_search_by_reference_owner_or_id_and_do_not_count_test_receipts()
    {
        var orders = _factory.Services.GetRequiredService<OrderStore>();
        var owner = _accounts.CreateUser("one@example.test", "private", PlanTier.Free);
        var id = Guid.Empty;
        foreach (var receipt in new[] { "paid", "test", null })
        {
            var order = orders.Create(owner.Id, PlanTier.Light, "monthly", 30, 1234, _clock.Unix)!;
            id = order.Id;
            var mark = receipt ?? "review";
            Assert.Equal(OrderStore.SubmitResult.Ok, orders.Submit(id, owner.Id, "wechat", $"reference-{mark}", _clock.Unix));
            if (receipt is not null)
                Assert.Equal(OrderStore.ConfirmResult.Ok, orders.Confirm(id, _clock.Unix, receipt));
        }

        var page = await Read("orders", new { method = "wechat", query = "ce-PAID", status = "fulfilled" });
        var summary = page.GetProperty("summary");
        Assert.Equal(1, summary.GetProperty("pendingReview").GetInt32());
        Assert.Equal(1234, summary.GetProperty("todayPaidCents").GetInt32());
        Assert.Equal(1, summary.GetProperty("todayTest").GetInt32());
        var overview = await _admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/overview");
        var totals = overview.GetProperty("orders");
        Assert.Equal(1234, totals.GetProperty("todayPaidCents").GetInt32());
        Assert.Equal(1, totals.GetProperty("periodPaidOrders").GetInt32());
        Assert.Equal(_clock.Unix, totals.GetProperty("oldestSubmittedAt").GetInt64());
        Assert.Equal("paid", page.GetProperty("items")[0].GetProperty("receipt").GetString());
        Assert.Equal("light", page.GetProperty("items")[0].GetProperty("effectivePlan").GetString());
        Assert.Equal(3, (await Read("orders", new { email = owner.Email })).GetProperty("total").GetInt32());
        Assert.Equal(1, (await Read("orders", new { query = id.ToString("N") })).GetProperty("total").GetInt32());
        Assert.Equal(0, (await Read("orders", new { method = "alipay" })).GetProperty("total").GetInt32());
        Assert.Equal(OrderStore.ConfirmResult.Ok, orders.Confirm(id, _clock.Unix));
        var unknown = (await Read("orders", new { })).GetProperty("summary");
        Assert.Equal(JsonValueKind.Null, unknown.GetProperty("todayPaidCents").ValueKind);
    }

    [Fact]
    public async Task Code_search_and_exact_owner_exclude_others_and_keep_all_status_totals()
    {
        var codes = _factory.Services.GetRequiredService<RedeemStore>();
        var owner = _accounts.CreateUser("use@example.test", "private", PlanTier.Free);
        codes.CreateCodes(["SAMPLE1", "SAMPLE2", "SAMPLE3"], PlanTier.Max, 40, "百分比%_示例", _clock.Unix);
        Assert.True(codes.TryClaim("SAMPLE1", owner.Id, _clock.Unix));
        Assert.True(codes.Revoke("SAMPLE2", _clock.Unix));
        var page = await Read("codes", new { status = "used", email = owner.Email, plan = "max", query = "%_" });
        Assert.Equal(1, page.GetProperty("total").GetInt32());
        Assert.Equal("SAMPLE1", page.GetProperty("items")[0].GetProperty("code").GetString());
        foreach (var name in new[] { "open", "used", "revoked", "todayUsed" })
            Assert.Equal(1, page.GetProperty("summary").GetProperty(name).GetInt32());
        Assert.Equal(1, (await Read("codes", new { query = "sam-ple2" })).GetProperty("total").GetInt32());
        Assert.Equal(0, (await Read("codes", new { email = "se@example.test" })).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task All_site_days_preserve_daily_privacy_and_include_more_than_ninety_days()
    {
        var database = _factory.Services.GetRequiredService<ServerDatabase>();
        var visitor = Guid.NewGuid();
        SiteStatsStore.Record(database, visitor, "direct", "windows", "download");
        _clock.Advance(TimeSpan.FromDays(95));
        SiteStatsStore.Record(database, visitor, "bing", "windows", "download");
        var report = await _admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/site-stats?all=true");
        var days = report.GetProperty("days");
        Assert.Equal(96, days.GetArrayLength());
        Assert.Equal(2, days.EnumerateArray().Sum(d => d.GetProperty("totals").GetProperty("downloaders").GetInt32()));
        Assert.DoesNotContain(visitor.ToString(), report.GetRawText());
        using var conflict = await _admin.GetAsync("/api/v1/admin/site-stats?days=7&all=true");
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
    }

    private async Task<JsonElement> Read(string name, object body)
    {
        using var response = await _admin.PostAsJsonAsync(Prefix + name, body);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }
}
