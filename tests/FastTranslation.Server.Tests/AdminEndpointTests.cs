using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FastTranslation.Server.Api;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using FastTranslation.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

public class AdminEndpointTests : IClassFixture<ServerFactory>
{
    private readonly ServerFactory _factory;
    private readonly HttpClient _client;

    public AdminEndpointTests(ServerFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static string UniqueEmail() => $"admin-{Guid.NewGuid():N}@example.com";

    private static async Task<AuthResponse> RegisterAsync(HttpClient client, string email)
    {
        var response = await client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest(email, "password123", null, "fp-" + Guid.NewGuid().ToString("N"), "test-pc"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<HttpResponseMessage> AdminAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await client.SendAsync(request);
    }

    private static async Task<T> GetAuthorizedAsync<T>(HttpClient client, string path, string accessToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    [Fact]
    public async Task Admin_usage_aggregates_by_source_and_day()
    {
        var auth = await RegisterAsync(_client, UniqueEmail());
        var store = _factory.Services.GetRequiredService<AccountStore>();
        var database = _factory.Services.GetRequiredService<ServerDatabase>();
        var device = store.ListDevices(auth.Account.Id).Single();
        var now = database.NowUnix;

        store.RecordUsage(auth.Account.Id, device.Id, 120, "qwen-mt-flash", 10, 5, 1_000, now, GatewayBuckets.Free);
        store.RecordUsage(auth.Account.Id, device.Id, 60, "qwen-mt-flash", 6, 4, 500, now, GatewayBuckets.Paid);
        store.RecordUsage(auth.Account.Id, device.Id, 240, "qwen-audio-3.1-asr-flash-streaming", 20, 10, 2_000, now, GatewayBuckets.FreeSpeech);

        var response = await AdminAsync(_client, HttpMethod.Get, "/api/v1/admin/usage?days=1");
        response.EnsureSuccessStatusCode();
        var usage = (await response.Content.ReadFromJsonAsync<AdminUsageResponse>())!;

        Assert.Equal(1, usage.Days);
        Assert.True(usage.Total.Requests >= 2);
        Assert.True(usage.Total.Chars >= 360);
        Assert.True(usage.Total.CostMicros >= 3_000);
        Assert.True(usage.BySource.Single(row => row.Source == "gateway").Chars >= 120);
        Assert.True(usage.BySource.Single(row => row.Source == "speech_free").Chars >= 240);
        var today = Assert.Single(usage.ByDay);
        Assert.True(today.Requests >= 2);
        // 会员仍要看到当天成本，但不能把运营告警阈值冒充成预算上限。
        var freeBucket = usage.Buckets.Single(row => row.Source == "gateway");
        var speechBucket = usage.Buckets.Single(row => row.Source == "speech_free");
        Assert.True(freeBucket.CostMicros >= 1_000);
        Assert.True(speechBucket.CostMicros >= 2_000);
        Assert.True(freeBucket.BudgetMicros > 0 && speechBucket.BudgetMicros > 0);
        var member = usage.Buckets.Single(row => row.Source == GatewayBuckets.Paid);
        Assert.Equal(0, member.BudgetMicros);
        Assert.True(member.CostMicros >= 500);

        var invalid = await AdminAsync(_client, HttpMethod.Get, "/api/v1/admin/usage?days=0");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task Admin_accounts_supports_prefix_search_pagination_and_filters()
    {
        var prefix = $"acct-{Guid.NewGuid():N}";
        var firstEmail = $"{prefix}-a@example.com";
        var secondEmail = $"{prefix}-b@example.com";
        var thirdEmail = $"{prefix}-c@example.com";
        await RegisterAsync(_client, firstEmail);
        await RegisterAsync(_client, secondEmail);
        await RegisterAsync(_client, thirdEmail);

        using (var upgrade = await AdminAsync(_client, HttpMethod.Post,
                   $"/api/v1/admin/accounts/{secondEmail}/plan", new PlanChangeRequest("standard")))
        {
            upgrade.EnsureSuccessStatusCode();
        }

        using (var disable = await AdminAsync(_client, HttpMethod.Post,
                   $"/api/v1/admin/accounts/{thirdEmail}/disable"))
        {
            disable.EnsureSuccessStatusCode();
        }

        var response = await AdminAsync(_client, HttpMethod.Get,
            $"/api/v1/admin/accounts?query={Uri.EscapeDataString(prefix)}&limit=10");
        response.EnsureSuccessStatusCode();
        var page = (await response.Content.ReadFromJsonAsync<AdminAccountPageResponse>())!;
        Assert.Equal(3, page.Total);
        Assert.Equal(3, page.Items.Count);
        Assert.All(page.Items, item => Assert.StartsWith(prefix, item.Email));
        var standard = page.Items.Single(item => item.Email == secondEmail);
        Assert.Equal("standard", standard.Plan);
        Assert.Equal("standard", standard.EffectivePlan);
        Assert.True(page.Items.Single(item => item.Email == thirdEmail).Disabled);

        var firstPage = await AdminAsync(_client, HttpMethod.Get,
            $"/api/v1/admin/accounts?query={Uri.EscapeDataString(prefix)}&limit=1&offset=0");
        var secondPage = await AdminAsync(_client, HttpMethod.Get,
            $"/api/v1/admin/accounts?query={Uri.EscapeDataString(prefix)}&limit=1&offset=1");
        var first = (await firstPage.Content.ReadFromJsonAsync<AdminAccountPageResponse>())!;
        var second = (await secondPage.Content.ReadFromJsonAsync<AdminAccountPageResponse>())!;
        Assert.Equal(3, first.Total);
        Assert.Single(first.Items);
        Assert.Single(second.Items);
        Assert.NotEqual(first.Items[0].Email, second.Items[0].Email);

        var capped = await AdminAsync(_client, HttpMethod.Get, "/api/v1/admin/accounts?limit=500");
        capped.EnsureSuccessStatusCode();
        var cappedPage = (await capped.Content.ReadFromJsonAsync<AdminAccountPageResponse>())!;
        Assert.Equal(200, cappedPage.Limit);

        // % 必须被转义成字面量，不能变成「查所有」。
        var wildcard = await AdminAsync(_client, HttpMethod.Get, "/api/v1/admin/accounts?query=%25");
        wildcard.EnsureSuccessStatusCode();
        var wildcardPage = (await wildcard.Content.ReadFromJsonAsync<AdminAccountPageResponse>())!;
        Assert.Equal(0, wildcardPage.Total);
    }

    [Fact]
    public async Task Admin_accounts_filters_current_entitlements_before_counting_and_paging()
    {
        var clock = new ManualTimeProvider(1_800_000_000);
        using var factory = new ServerFactory { Clock = clock };
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<AccountStore>();
        var basic = store.CreateUser("tier-a@example.com", "fake-hash", PlanTier.Free);
        var expired = store.CreateUser("tier-b@example.com", "fake-hash", PlanTier.Standard, clock.Unix);
        var active = store.CreateUser("tier-c@example.com", "fake-hash", PlanTier.Standard, clock.Unix + 1);
        var gift = store.CreateUser("tier-d@example.com", "fake-hash", PlanTier.Light);
        store.SetDisabled(gift.Id, true);
        store.CreateUser("outside@example.com", "fake-hash", PlanTier.Free);

        async Task<AdminAccountPageResponse> PageAsync(string filter)
        {
            using var response = await AdminAsync(client, HttpMethod.Get, $"/api/v1/admin/accounts?query=tier-&{filter}");
            response.EnsureSuccessStatusCode();
            return Assert.IsType<AdminAccountPageResponse>(await response.Content.ReadFromJsonAsync<AdminAccountPageResponse>());
        }

        var first = await PageAsync("effectivePlan=free&limit=1");
        var second = await PageAsync("effectivePlan=free&limit=1&offset=1");
        Assert.Equal(2, first.Total);
        Assert.Equal(2, second.Total);
        Assert.Equal(basic.Email, Assert.Single(first.Items).Email);
        var downgraded = Assert.Single(second.Items);
        Assert.Equal(expired.Email, downgraded.Email);
        Assert.Equal("standard", downgraded.Plan);
        Assert.Equal("free", downgraded.EffectivePlan);
        Assert.Equal(2, (await PageAsync("plan=standard")).Total);
        Assert.Equal(expired.Email, Assert.Single((await PageAsync("plan=standard&effectivePlan=free")).Items).Email);
        Assert.Equal(active.Email, Assert.Single((await PageAsync("effectivePlan=standard")).Items).Email);
        var permanent = Assert.Single((await PageAsync("effectivePlan=light")).Items);
        Assert.Equal(gift.Email, permanent.Email);
        Assert.True(permanent.Disabled);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0, (await PageAsync("effectivePlan=standard")).Total);
    }

    [Fact]
    public async Task Admin_accounts_requires_admin_token_before_validating_effective_plan()
    {
        const string path = "/api/v1/admin/accounts?effectivePlan=invalid";
        using var denied = await _client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var invalid = await AdminAsync(_client, HttpMethod.Get, path);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("plan_invalid", (await invalid.Content.ReadFromJsonAsync<ErrorResponse>())?.Error);
    }

    [Fact]
    public async Task Admin_disable_blocks_existing_tokens_and_enable_restores_login()
    {
        var email = UniqueEmail();
        var auth = await RegisterAsync(_client, email);

        using (var disable = await AdminAsync(_client, HttpMethod.Post,
                   $"/api/v1/admin/accounts/{email}/disable"))
        {
            disable.EnsureSuccessStatusCode();
        }

        // 幂等：再禁一次仍然是 200。
        using (var again = await AdminAsync(_client, HttpMethod.Post,
                   $"/api/v1/admin/accounts/{email}/disable"))
        {
            again.EnsureSuccessStatusCode();
        }

        using (var me = new HttpRequestMessage(HttpMethod.Get, "/api/v1/account/me"))
        {
            me.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
            Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(me)).StatusCode);
        }

        var refresh = await _client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(auth.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);

        var login = await _client.PostAsJsonAsync("/api/v1/auth/login",
            new LoginRequest(email, "password123", "fp-after-disable", "pc"));
        Assert.Equal(HttpStatusCode.Forbidden, login.StatusCode);
        Assert.Equal("account_disabled", (await login.Content.ReadFromJsonAsync<ErrorResponse>())!.Error);

        using (var enable = await AdminAsync(_client, HttpMethod.Post,
                   $"/api/v1/admin/accounts/{email}/enable"))
        {
            enable.EnsureSuccessStatusCode();
        }

        var restored = await _client.PostAsJsonAsync("/api/v1/auth/login",
            new LoginRequest(email, "password123", "fp-after-enable", "pc"));
        restored.EnsureSuccessStatusCode();

        var missing = await AdminAsync(_client, HttpMethod.Post,
            $"/api/v1/admin/accounts/missing-{Guid.NewGuid():N}@example.com/disable");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Admin_endpoints_require_token()
    {
        var response = await _client.GetAsync("/api/v1/admin/usage");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Admin_diagnostics_reports_database_and_counters()
    {
        var response = await AdminAsync(_client, HttpMethod.Get, "/api/v1/admin/diagnostics");
        response.EnsureSuccessStatusCode();
        var diagnostics = (await response.Content.ReadFromJsonAsync<AdminDiagnosticsResponse>())!;

        Assert.True(diagnostics.StartedAtUnix > 0);
        Assert.True(diagnostics.UptimeSeconds >= 0);
        Assert.True(diagnostics.Database.SizeBytes > 0);
        Assert.True(diagnostics.Gateway.Requests >= 0);
        Assert.NotNull(diagnostics.Gateway.ByReason);
    }

    [Fact]
    public async Task Admin_upgrade_preserves_expiry_and_monthly_usage()
    {
        var email = UniqueEmail();
        var auth = await RegisterAsync(_client, email);
        var store = _factory.Services.GetRequiredService<AccountStore>();
        var database = _factory.Services.GetRequiredService<ServerDatabase>();
        var device = store.ListDevices(auth.Account.Id).Single();

        using (var plan = await AdminAsync(_client, HttpMethod.Post,
                   $"/api/v1/admin/accounts/{email}/plan", new PlanChangeRequest("light", 30)))
        {
            plan.EnsureSuccessStatusCode();
        }

        // 升级前的当月用量必须原样保留：标准额度减去它，而不是从 0 重新发额度。
        store.RecordUsage(auth.Account.Id, device.Id, 12_000, "qwen-mt-flash", 10, 5, 3_000, database.NowUnix, "gateway");
        var before = await GetAuthorizedAsync<AccountDto>(_client, "/api/v1/account/me", auth.AccessToken);
        var beforeUsage = await GetAuthorizedAsync<UsageDto>(_client, "/api/v1/account/usage", auth.AccessToken);
        Assert.Equal("light", before.Plan);

        using (var upgrade = await AdminAsync(_client, HttpMethod.Post,
                   $"/api/v1/admin/accounts/{email}/plan", new PlanChangeRequest("standard")))
        {
            upgrade.EnsureSuccessStatusCode();
        }

        var after = await GetAuthorizedAsync<AccountDto>(_client, "/api/v1/account/me", auth.AccessToken);
        var afterUsage = await GetAuthorizedAsync<UsageDto>(_client, "/api/v1/account/usage", auth.AccessToken);

        Assert.Equal("standard", after.Plan);
        Assert.Equal(before.PlanExpiresAt, after.PlanExpiresAt);
        Assert.Equal(beforeUsage.UsedMonthlyChars, afterUsage.UsedMonthlyChars);
        Assert.Equal(Plans.StandardMonthlyChars, afterUsage.QuotaMonthlyChars);
        Assert.Equal(Plans.StandardMonthlyChars - beforeUsage.UsedMonthlyChars, afterUsage.RemainingMonthlyChars);
    }

    /// <summary>v127: 负天数曾落进 switch 的兜底分支，把账号改成永久有效。</summary>
    [Fact]
    public async Task Admin_rejects_a_negative_duration()
    {
        var email = UniqueEmail();
        var auth = await RegisterAsync(_client, email);

        using var response = await AdminAsync(_client, HttpMethod.Post,
            $"/api/v1/admin/accounts/{email}/plan", new PlanChangeRequest("light", -30));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var account = await GetAuthorizedAsync<AccountDto>(_client, "/api/v1/account/me", auth.AccessToken);
        Assert.Equal("free", account.Plan);
        Assert.Null(account.PlanExpiresAt);
    }

    [Fact]
    public async Task Admin_rate_limit_blocks_after_the_configured_limit()
    {
        using var factory = new AdminRateLimitFactory();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK,
            (await AdminAsync(client, HttpMethod.Get, "/api/v1/admin/overview")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await AdminAsync(client, HttpMethod.Get, "/api/v1/admin/metrics")).StatusCode);
    }

    [Theory]
    [InlineData("/api/v1/admin/accounts")]
    [InlineData("/api/v1/admin/orders?status=pending_review")]
    public async Task Presence_has_a_bounded_limit_independent_of_admin_actions(string path)
    {
        using var factory = new AdminRateLimitFactory();
        using var client = factory.CreateClient();

        using var snapshot = await AdminAsync(client, HttpMethod.Get, "/api/v1/admin/presence");
        using var excessPoll = await AdminAsync(client, HttpMethod.Get, "/api/v1/admin/presence");
        using var action = await AdminAsync(client, HttpMethod.Get, path);
        using var excessAction = await AdminAsync(client, HttpMethod.Get, "/api/v1/admin/overview");

        Assert.Equal(HttpStatusCode.OK, snapshot.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, excessPoll.StatusCode);
        Assert.Equal(HttpStatusCode.OK, action.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, excessAction.StatusCode);
    }

    private sealed class AdminRateLimitFactory : ServerFactory
    {
        protected override int AdminRequestsPerMinute => 1;
    }
}
