using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FastTranslation.Server.Api;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using FastTranslation.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class ExtensionStatsTests : IDisposable
{
    private const string Events = "/api/v1/account/extension-events";
    private const string Report = "/api/v1/admin/extension-stats";
    private const string Heartbeat = "/api/v1/account/heartbeat";
    private const string Browser = "browser-extension";
    private const string Email = "extension-test@example.com";
    private const string Password = "fixture-password";
    private readonly ManualTimeProvider _clock = new(
        new DateTimeOffset(2026, 12, 31, 15, 59, 59, TimeSpan.Zero).ToUnixTimeSeconds());
    private readonly ServerFactory _factory;
    private readonly HttpClient _client;
    private readonly HttpClient _admin;

    public ExtensionStatsTests()
    {
        _factory = new ServerFactory { Clock = _clock };
        _client = _factory.CreateClient();
        _admin = _factory.CreateClient();
        _admin.DefaultRequestHeaders.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
    }

    public void Dispose()
    {
        _admin.Dispose();
        _client.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task Only_extension_sessions_can_report_and_only_admins_can_read()
    {
        using var anonymous = await _client.PostAsJsonAsync(Events, Sample());
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var unknown = await _client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest(Email, Password, null, "fixture", "Browser", "other-kind"));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        // 旧客户端不传 clientKind。设备名称、请求头均不能给已有会话换来源。
        var old = await SignInAsync(_client, "register", new
        {
            email = Email, password = Password, deviceFingerprint = "legacy", deviceName = Browser,
        });
        _client.DefaultRequestHeaders.Add("X-FT-Client-Kind", Browser);
        using var denied = await _client.PostAsJsonAsync(Events, Sample());
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        await SignInAsync(_client, "refresh", new { old.RefreshToken, clientKind = Browser });
        using var changed = await _client.PostAsJsonAsync(Events, Sample());
        Assert.Equal(HttpStatusCode.Forbidden, changed.StatusCode);
        using var report = await _client.GetAsync(Report);
        Assert.Equal(HttpStatusCode.Forbidden, report.StatusCode);
        using var invalidRange = await _admin.GetAsync(Report + "?days=365");
        Assert.Equal(HttpStatusCode.BadRequest, invalidRange.StatusCode);
        var empty = await ReadAsync(_admin);
        Assert.Equal(7, empty.GetProperty("days").GetInt32());
        Assert.Equal(0, Count(empty, "logins"));
        Assert.Equal(0, Count(empty, "events"));
        Assert.Empty(empty.GetProperty("features").EnumerateArray());
    }

    [Fact]
    public async Task Refresh_and_password_change_preserve_attribution_without_incrementing_logins()
    {
        var first = await RegisterAsync(_client);
        await SignInAsync(_client, "refresh", new RefreshRequest(first.RefreshToken));
        await PostEventAsync(_client, Sample());
        using var change = await _client.PostAsJsonAsync("/api/v1/account/password",
            new ChangePasswordRequest(Password, "replacement-password", "extension-profile", "Browser"));
        await UseCredentialsAsync(_client, change);
        await PostEventAsync(_client, Sample());
        var data = await ReadAsync(_admin);
        Assert.Equal(1, Count(data, "registrations"));
        Assert.Equal(1, Count(data, "logins"));
        Assert.Equal(2, Count(data, "events"));
        Assert.Equal(1, Count(data, "firstUsers"));
        Assert.Equal(0, Count(data, "billedChars"));
        Assert.DoesNotContain(Email, data.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(first.Account.Id.ToString("D"), data.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("extension-profile", data.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Extension_presence_filters_by_session_and_rechecks_logout_and_expiry()
    {
        await RegisterAsync(_client);
        using var desktop = _factory.CreateClient();
        await SignInAsync(desktop, "login", new LoginRequest(Email, Password, "desktop", "pc"));
        using var desktopBeat = await desktop.PostAsync(Heartbeat, null);
        desktopBeat.EnsureSuccessStatusCode();
        Assert.Equal(0, (await ReadAsync(_admin)).GetProperty("onlineUsers").GetInt32());
        using var firstBeat = await _client.PostAsync(Heartbeat, null);
        firstBeat.EnsureSuccessStatusCode();
        using var second = _factory.CreateClient();
        await SignInAsync(second, "login", new LoginRequest(Email, Password, "other-profile", "Browser", Browser));
        using var secondBeat = await second.PostAsync(Heartbeat, null);
        secondBeat.EnsureSuccessStatusCode();
        var online = await ReadAsync(_admin);
        Assert.Equal(1, online.GetProperty("onlineUsers").GetInt32());
        Assert.Equal(2, Count(online, "logins"));
        Assert.Equal(0, Count(online, "activeUsers"));
        using var firstExit = await _client.PostAsync("/api/v1/auth/logout", null);
        firstExit.EnsureSuccessStatusCode();
        _clock.Advance(TimeSpan.FromSeconds(119));
        Assert.Equal(1, (await ReadAsync(_admin)).GetProperty("onlineUsers").GetInt32());
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0, (await ReadAsync(_admin)).GetProperty("onlineUsers").GetInt32());
        using var beat = await second.PostAsync(Heartbeat, null);
        beat.EnsureSuccessStatusCode();
        using var secondExit = await second.PostAsync("/api/v1/auth/logout", null);
        secondExit.EnsureSuccessStatusCode();
        Assert.Equal(0, (await ReadAsync(_admin)).GetProperty("onlineUsers").GetInt32());
        using var revoked = await second.PostAsJsonAsync(Events, Sample());
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Fact]
    public async Task Event_ids_are_unique_per_account_and_activation_uses_the_first_success_in_beijing_time()
    {
        await RegisterAsync(_client);
        var id = Guid.NewGuid();
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => PostEventAsync(_client, Sample() with { EventId = id })));
        using var second = _factory.CreateClient();
        await RegisterAsync(second, "other-profile@example.com");
        await PostEventAsync(second, Sample() with { EventId = id, Result = "failure", DurationMs = 300 });
        _clock.Advance(TimeSpan.FromSeconds(1));
        await PostEventAsync(second, Sample() with { Feature = "selection", Provider = "google", Version = "0.7.4" });
        await PostEventAsync(_client, Sample() with { DurationMs = 200 });
        var stats = await ReadAsync(_admin, "?days=30");
        var days = stats.GetProperty("daily");
        Assert.Equal(30, days.GetArrayLength());
        Assert.Equal(JsonValueKind.Null, days[27].GetProperty("events").ValueKind);
        Assert.Equal("2026-12-31", days[28].GetProperty("day").GetString());
        Assert.Equal("2027-01-01", days[29].GetProperty("day").GetString());
        Assert.Equal(1, days[28].GetProperty("activeUsers").GetInt32());
        Assert.Equal(2, days[29].GetProperty("activeUsers").GetInt32());
        Assert.Equal(1, days[28].GetProperty("firstUsers").GetInt32());
        Assert.Equal(1, days[29].GetProperty("firstUsers").GetInt32());
        Assert.Equal(2, Count(stats, "firstUsers"));
        Assert.Equal(2, Count(stats, "activeUsers"));
        Assert.Equal(4, Count(stats, "events"));
        Assert.Equal(3, Count(stats, "successes"));
        var features = stats.GetProperty("features");
        Assert.Equal("page", features[0].GetProperty("feature").GetString());
        Assert.Equal(3, features[0].GetProperty("events").GetInt32());
        Assert.Equal(200, features[0].GetProperty("avgDurationMs").GetDouble());
        Assert.Equal(2, features[0].GetProperty("users").GetInt32());
        Assert.Equal("google", stats.GetProperty("providers")[1].GetProperty("provider").GetString());
        Assert.Equal("0.7.4", stats.GetProperty("versions")[1].GetProperty("version").GetString());
        _clock.Advance(TimeSpan.FromDays(8));
        await PostEventAsync(second, Sample());
        var returnVisit = await ReadAsync(_admin);
        Assert.Equal(1, Count(returnVisit, "activeUsers"));
        Assert.Equal(0, Count(returnVisit, "firstUsers"));
        Assert.Equal(0, returnVisit.GetProperty("daily")[0].GetProperty("events").GetInt32());
    }

    [Fact]
    public async Task Recognition_and_following_translation_batches_have_separate_units()
    {
        await RegisterAsync(_client);
        await PostEventAsync(_client, Sample() with { Feature = "ocr", Provider = "local" });
        await PostEventAsync(_client, Sample() with { Feature = "ocr-translation", Provider = "ft" });
        await PostEventAsync(_client, Sample() with { Feature = "ocr-translation", Provider = "google" });
        var features = (await ReadAsync(_admin)).GetProperty("features");
        Assert.Equal("ocr-translation", features[0].GetProperty("feature").GetString());
        Assert.Equal(2, features[0].GetProperty("events").GetInt32());
        Assert.Equal("ocr", features[1].GetProperty("feature").GetString());
        Assert.Equal(1, features[1].GetProperty("events").GetInt32());
    }

    [Fact]
    public async Task Extension_events_reject_extra_fields_invalid_values_and_oversized_payloads()
    {
        await RegisterAsync(_client);
        var valid = Sample();
        foreach (var value in new object[]
        {
            valid with { EventId = Guid.Empty }, valid with { Result = "translated text" },
            valid with { Provider = "other" }, valid with { Feature = "https://example.org/page" },
            valid with { Feature = "ocr" }, valid with { Provider = "local" }, valid with { Feature = "pair" },
            valid with { DurationMs = -1 }, valid with { DurationMs = 600_001 }, valid with { Version = "preview" },
            new { valid.EventId, valid.Result, valid.Feature, valid.Provider, valid.Version },
            new { valid.EventId, valid.Result, valid.Feature, valid.Provider, valid.Version, valid.DurationMs, url = "private" },
        })
        {
            using var denied = await _client.PostAsJsonAsync(Events, value);
            Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        }
        using var content = new StringContent(new string(' ', ExtensionStats.MaxEventBytes + 1), Encoding.UTF8, "application/json");
        using var oversized = await _client.PostAsync(Events, content);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        using var noLength = JsonContent.Create(valid with { Feature = new string('x', ExtensionStats.MaxEventBytes) });
        Assert.Null(noLength.Headers.ContentLength);
        using var chunked = await _client.PostAsync(Events, noLength);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, chunked.StatusCode);
        var fields = JsonSerializer.Serialize(valid, JsonSerializerOptions.Web);
        using var repeated = new StringContent(fields[..^1] + ",\"feature\":\"video\"}", Encoding.UTF8, "application/json");
        using var duplicate = await _client.PostAsync(Events, repeated);
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Equal(0, Count(await ReadAsync(_admin), "events"));
    }

    [Fact]
    public async Task Event_throttling_does_not_consume_login_or_admin_limits()
    {
        await RegisterAsync(_client);
        var item = Sample();
        for (var index = 0; index < 120; index++) await PostEventAsync(_client, item);
        using var limited = await _client.PostAsJsonAsync(Events, item);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        await SignInAsync(_client, "login", new LoginRequest(Email, Password, "extension-profile", "Browser", Browser));
        Assert.Equal(1, Count(await ReadAsync(_admin), "events"));
    }

    [Fact]
    public async Task Gateway_bills_the_shared_account_once_and_only_attributes_extension_requests()
    {
        using var factory = new GatewayFactory();
        using var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
        using var desktop = factory.CreateClient();
        await SignInAsync(desktop, "register", new RegisterRequest(Email, Password, null, "desktop", "pc"));
        using var browser = factory.CreateClient();
        var auth = await SignInAsync(browser, "login", new LoginRequest(Email, Password, "profile", "Browser", Browser));
        await SignInAsync(browser, "refresh", new RefreshRequest(auth.RefreshToken));
        var operation = Guid.NewGuid();
        using var first = await TranslateAsync(browser, operation, "hello");
        first.EnsureSuccessStatusCode();
        using var repeat = await TranslateAsync(browser, operation, "hello");
        Assert.Equal(HttpStatusCode.Conflict, repeat.StatusCode);
        using var other = await TranslateAsync(desktop, Guid.NewGuid(), "desk");
        other.EnsureSuccessStatusCode();
        using var rejected = await TranslateAsync(browser, Guid.NewGuid(), new string('a', 2_000));
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.Equal("daily_quota_exhausted", Assert.Single(rejected.Headers.GetValues("X-FT-Quota-Reason")));
        Assert.Equal(2, factory.Upstream.Calls.Count);
        var pc = await desktop.GetFromJsonAsync<UsageDto>("/api/v1/account/usage?fingerprint=desktop");
        var extension = await browser.GetFromJsonAsync<UsageDto>("/api/v1/account/usage");
        Assert.Equal(9, pc?.UsedMonthlyChars);
        Assert.Equal(9, extension?.UsedMonthlyChars);
        Assert.Equal(4, pc?.UsedDailyChars);
        Assert.Equal(5, extension?.UsedDailyChars);
        var defaultDesktop = await desktop.GetFromJsonAsync<UsageDto>("/api/v1/account/usage");
        Assert.Equal(0, defaultDesktop?.UsedDailyChars);
        var stats = await ReadAsync(admin);
        Assert.Equal(0, Count(stats, "registrations"));
        Assert.Equal(1, Count(stats, "logins"));
        Assert.Equal(1, Count(stats, "billedRequests"));
        Assert.Equal(5, Count(stats, "billedChars"));
        Assert.Equal(1, Count(stats, "quotaRefusals"));
        Assert.Equal(0, Count(stats, "events"));
        var usage = await admin.GetFromJsonAsync<AdminUsageResponse>("/api/v1/admin/usage?days=1");
        Assert.Equal(9, Assert.Single(usage!.BySource, item => item.Source == GatewayBuckets.Free).Chars);
    }

    [Fact]
    public async Task In_flight_desktop_request_reserves_the_shared_paid_balance_for_extension_calls()
    {
        using var factory = new GatewayFactory();
        using var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
        using var desktop = factory.CreateClient();
        var old = await SignInAsync(desktop, "register", new RegisterRequest(Email, Password, null, "desktop", "pc"));
        var store = factory.Services.GetRequiredService<AccountStore>();
        var account = old.Account.Id;
        var now = factory.Services.GetRequiredService<ServerDatabase>().NowUnix;
        Assert.True(store.SetPlan(account, PlanTier.Light, null));
        Assert.True(store.RecordUsage(account, Assert.Single(store.ListDevices(account)).Id,
            Plans.LightMonthlyChars - 50, "fixture", 1, 1, 3, now, GatewayBuckets.Paid));
        using var browser = factory.CreateClient();
        await SignInAsync(browser, "login", new LoginRequest(Email, Password, "profile", "Browser", Browser));
        // 使用独立的文档并发池，确保遇到的是同一账号的额度限制。
        browser.DefaultRequestHeaders.Add(GatewayEndpoints.WorkloadHeaderName, "document");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Upstream.BeforeReplyAsync = (_, ct) =>
        {
            started.TrySetResult();
            return release.Task.WaitAsync(ct);
        };
        var pending = TranslateAsync(desktop, Guid.NewGuid(), new string('d', 40));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var denied = await TranslateAsync(browser, Guid.NewGuid(), new string('b', 20))
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(HttpStatusCode.TooManyRequests, denied.StatusCode);
            Assert.Equal("monthly_quota_exhausted", Assert.Single(denied.Headers.GetValues("X-FT-Quota-Reason")));
            Assert.Single(factory.Upstream.Calls);
        }
        finally
        {
            release.TrySetResult();
            using var charged = await pending;
            charged.EnsureSuccessStatusCode();
        }

        using var last = await TranslateAsync(browser, Guid.NewGuid(), new string('b', 10));
        last.EnsureSuccessStatusCode();
        var usage = await desktop.GetFromJsonAsync<UsageDto>("/api/v1/account/usage");
        Assert.Equal(0, usage?.RemainingMonthlyChars);
        var stats = await ReadAsync(admin);
        Assert.Equal(1, Count(stats, "quotaRefusals"));
        Assert.Equal(1, Count(stats, "billedRequests"));
        Assert.Equal(10, Count(stats, "billedChars"));
        var buckets = await admin.GetFromJsonAsync<AdminUsageResponse>("/api/v1/admin/usage?days=1");
        Assert.Equal(Plans.LightMonthlyChars, Assert.Single(buckets!.BySource, x => x.Source == GatewayBuckets.Paid).Chars);
    }

    [Fact]
    public async Task Upstream_throttling_and_pending_outcomes_are_neither_bills_nor_personal_quota_refusals()
    {
        using var factory = new GatewayFactory();
        using var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
        using var browser = factory.CreateClient();
        await RegisterAsync(browser);
        foreach (var status in new[] { HttpStatusCode.TooManyRequests, HttpStatusCode.GatewayTimeout })
        {
            factory.Upstream.Responder = (_, _) => StubUpstreamHandler.Json("{}", status);
            using var response = await TranslateAsync(browser, Guid.NewGuid(), "hello");
            Assert.Equal(status, response.StatusCode);
            Assert.False(response.Headers.Contains("X-FT-Quota-Reason"));
        }
        var stats = await ReadAsync(admin);
        Assert.Equal(0, Count(stats, "billedRequests"));
        Assert.Equal(0, Count(stats, "billedChars"));
        Assert.Equal(0, Count(stats, "quotaRefusals"));
    }

    [Fact]
    public async Task Account_deletion_clears_extension_associations_without_losing_anonymous_gateway_costs()
    {
        using var factory = new GatewayFactory();
        using var client = factory.CreateClient();
        using var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
        await RegisterAsync(client);
        await PostEventAsync(client, Sample());
        using var translation = await TranslateAsync(client, Guid.NewGuid(), "hello");
        translation.EnsureSuccessStatusCode();
        using var declined = await TranslateAsync(client, Guid.NewGuid(), new string('x', 2_000));
        Assert.Equal(HttpStatusCode.TooManyRequests, declined.StatusCode);
        using var removal = await client.PostAsJsonAsync("/api/v1/account/delete", new DeleteAccountRequest(Password, Email));
        removal.EnsureSuccessStatusCode();
        var empty = await ReadAsync(admin, "?days=90");
        Assert.All(empty.GetProperty("totals").EnumerateObject(), property => Assert.Equal(0, property.Value.GetInt64()));
        var usage = await admin.GetFromJsonAsync<AdminUsageResponse>("/api/v1/admin/usage?days=1");
        Assert.Equal(5, usage?.Total.Chars);
    }

    [Fact]
    public async Task Existing_sessions_and_charges_remain_unattributed_after_repeatable_upgrade()
    {
        var old = await SignInAsync(_client, "register", new RegisterRequest(Email, Password, null, "desktop", "pc"));
        var store = _factory.Services.GetRequiredService<AccountStore>();
        var device = Assert.Single(store.ListDevices(old.Account.Id));
        Assert.True(store.RecordUsage(old.Account.Id, device.Id, 17, "test", 1, 1, 3, _clock.Unix, GatewayBuckets.Free));
        var database = _factory.Services.GetRequiredService<ServerDatabase>();
        // 在工厂的独立测试库还原旧结构，再走正式初始化入口，保留原账号、令牌和用量。
        using (var connection = database.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                DROP INDEX ix_usage_client_kind_time;
                ALTER TABLE usage_events DROP COLUMN client_kind;
                ALTER TABLE refresh_tokens DROP COLUMN client_kind;
                DROP TABLE extension_events;
                DROP TABLE extension_account_daily;
                DROP TABLE extension_coverage;
                """;
            command.ExecuteNonQuery();
        }
        _clock.Advance(TimeSpan.FromMinutes(1));
        var initialized = _clock.Unix;
        database.Initialize();
        await SignInAsync(_client, "refresh", new RefreshRequest(old.RefreshToken));
        using var forbidden = await _client.PostAsJsonAsync(Events, Sample());
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        await SignInAsync(_client, "login", new LoginRequest(Email, Password, "extension-profile", "Browser", Browser));
        await PostEventAsync(_client, Sample());
        _clock.Advance(TimeSpan.FromDays(1));
        database.Initialize();
        var stats = await ReadAsync(_admin);
        Assert.Equal(initialized, stats.GetProperty("coverageStartUnix").GetInt64());
        Assert.Equal(1, Count(stats, "events"));
        Assert.Equal(0, Count(stats, "billedChars"));
        var usage = await _client.GetFromJsonAsync<UsageDto>("/api/v1/account/usage");
        Assert.Equal(17, usage?.UsedMonthlyChars);
    }

    private static async Task<HttpResponseMessage> TranslateAsync(HttpClient client, Guid operation, string text)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions");
        request.Headers.Add(GatewayEndpoints.RequestIdHeaderName, operation.ToString("D"));
        request.Content = JsonContent.Create(new
        {
            model = "qwen-mt-flash",
            messages = new[] { new { role = "user", content = text } },
            translation_options = new { source_lang = "en", target_lang = "zh" },
        });
        return await client.SendAsync(request);
    }

    private static ExtensionEvent Sample() => new(Guid.NewGuid(), "page", "microsoft", "success", 100, "0.7.3");

    private static async Task PostEventAsync(HttpClient client, ExtensionEvent data)
    {
        using var response = await client.PostAsJsonAsync(Events, data);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static Task<AuthResponse> RegisterAsync(HttpClient client, string email = Email)
        => SignInAsync(client, "register", new RegisterRequest(email, Password, null, "extension-profile", "Browser", Browser));

    private static async Task<AuthResponse> SignInAsync(HttpClient client, string action, object body)
    {
        using var response = await client.PostAsJsonAsync("/api/v1/auth/" + action, body);
        return await UseCredentialsAsync(client, response);
    }

    private static async Task<AuthResponse> UseCredentialsAsync(HttpClient client, HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        var auth = Assert.IsType<AuthResponse>(await response.Content.ReadFromJsonAsync<AuthResponse>());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth;
    }

    private static async Task<JsonElement> ReadAsync(HttpClient admin, string query = "")
    {
        using var response = await admin.GetAsync(Report + query);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static long Count(JsonElement response, string metric) => response.GetProperty("totals").GetProperty(metric).GetInt64();
}
