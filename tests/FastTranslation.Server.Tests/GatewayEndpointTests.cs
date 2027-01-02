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

public class GatewayEndpointTests : IClassFixture<GatewayFactory>
{
    private readonly GatewayFactory _factory;

    public GatewayEndpointTests(GatewayFactory factory)
    {
        _factory = factory;
    }

    /// <summary>按桌面客户端的方式发送聊天请求:Bearer 令牌 + 设备头。</summary>
    private static Task<HttpResponseMessage> ChatAsync(HttpClient client, int chars, string? device = null, string model = "qwen-mt-flash")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent.Create(new
            {
                model,
                messages = new[] { new { role = "user", content = new string('a', chars) } },
                translation_options = new { source_lang = "en", target_lang = "zh" },
            }),
        };

        if (device is not null)
        {
            request.Headers.Add(GatewayEndpointConstants.DeviceHeader, device);
        }

        return client.SendAsync(request);
    }

    /// <summary>带自定义 translation_options 的聊天请求，用来验证术语表也计入额度。</summary>
    private static Task<HttpResponseMessage> ChatWithOptionsAsync(HttpClient client, int chars, object translationOptions) =>
        client.PostAsJsonAsync("/v1/chat/completions", new
        {
            model = "qwen-mt-flash",
            messages = new[] { new { role = "user", content = new string('a', chars) } },
            translation_options = translationOptions,
        });

    private async Task<HttpClient> SignedInClientAsync(PlanTier plan, string? device = null, int? planDays = null)
    {
        var client = _factory.CreateClient();
        var email = $"gw-{Guid.NewGuid():N}@example.com";
        var fingerprint = device ?? "fp-" + Guid.NewGuid().ToString("N");

        var register = await client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest(email, "password123", null, fingerprint, "test-pc"));
        register.EnsureSuccessStatusCode();
        var auth = (await register.Content.ReadFromJsonAsync<AuthResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        if (plan != PlanTier.Free || planDays is not null)
        {
            using var upgrade = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/accounts/{email}/plan")
            {
                Content = JsonContent.Create(new PlanChangeRequest(Plans.ToWire(plan), planDays)),
            };
            upgrade.Headers.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
            (await client.SendAsync(upgrade)).EnsureSuccessStatusCode();
        }

        return client;
    }

    private static async Task<UsageDto> ReadUsageAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/v1/account/usage");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<UsageDto>())!;
    }

    private async Task<int> CallCountAsync()
    {
        await Task.Yield();
        return _factory.Upstream.Calls.Count;
    }

    [Fact]
    public async Task Gateway_RequiresAuthentication()
    {
        var anonymous = _factory.CreateClient();
        var response = await ChatAsync(anonymous, 10);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Image_NormalizesThePayloadAndChargesEachOperationOnlyOnce()
    {
        const string pixel = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNIN9kBAAJZAVQiG9q1AAAAAElFTkSuQmCC";
        using var client = await SignedInClientAsync(PlanTier.Light);
        client.DefaultRequestHeaders.Add(GatewayEndpoints.RequestIdHeaderName, Guid.NewGuid().ToString("D"));
        var accounts = _factory.Services.GetRequiredService<AccountStore>();
        var before = accounts.ReadUsageTotals(0);
        var calls = _factory.Upstream.Calls.Count;

        using var response = await client.PostAsJsonAsync("/v1/image", new
        {
            input = new { image_url = pixel, target_lang = "zh", ignored = true },
        });
        response.EnsureSuccessStatusCode();
        var call = _factory.Upstream.Calls[calls];
        Assert.Equal("http://upstream.test/image", call.Url);
        using var payload = JsonDocument.Parse(call.Body);
        Assert.Equal(Pricing.DefaultImageModel, payload.RootElement.GetProperty("model").GetString());
        var input = payload.RootElement.GetProperty("input");
        Assert.Equal(pixel, input.GetProperty("image_url").GetString());
        Assert.Equal("auto", input.GetProperty("source_lang").GetString());
        Assert.Equal("zh", input.GetProperty("target_lang").GetString());
        Assert.False(input.TryGetProperty("ignored", out _));

        // 同一操作标识在三个入口共用，重试时应先检查标识再读包。
        using var retry = await client.PostAsync("/v1/ocr", new StringContent("not-json"));
        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        Assert.Equal("already_processed", Assert.Single(retry.Headers.GetValues(GatewayEndpoints.RequestOutcomeHeaderName)));
        Assert.Equal(calls + 1, _factory.Upstream.Calls.Count);
        Assert.Equal(_factory.Services.GetRequiredService<GatewayOptions>().ImageQuotaChars,
            (await ReadUsageAsync(client)).UsedMonthlyChars);
        Assert.Equal(before.CostMicros + Pricing.ImageCostMicros(Pricing.DefaultImageModel), accounts.ReadUsageTotals(0).CostMicros);
    }

    [Theory]
    [InlineData("/v1/chat/completions", """{"model":"other","model":"invalid"}""", "body_invalid")]
    [InlineData("/v1/image", """{"input":{"image_url":"a","image_url":"b"},"model":"other"}""", "body_invalid")]
    [InlineData("/v1/ocr", "[]", "body_invalid")]
    [InlineData("/v1/chat/completions", """{"model":"other","max_tokens":-1}""", "text_required")]
    [InlineData("/v1/image", """{"model":"other"}""", "model_not_allowed")]
    [InlineData("/v1/ocr", """{"model":"other"}""", "model_not_allowed")]
    public async Task InvalidRequests_KeepTheFirstErrorAndRecordOneFailure(string endpoint, string json, string error)
    {
        using var client = await SignedInClientAsync(PlanTier.Free);
        var diagnostics = _factory.Services.GetRequiredService<GatewayDiagnostics>();
        var before = diagnostics.SnapshotGateway();
        var calls = _factory.Upstream.Calls.Count;

        using var response = await client.PostAsync(endpoint, new StringContent(json, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(error, (await response.Content.ReadFromJsonAsync<ErrorResponse>())?.Error);
        var after = diagnostics.SnapshotGateway();
        Assert.Equal(before.Failures + 1, after.Failures);
        Assert.Equal(error, after.LastFailureReason);
        Assert.Equal(calls, _factory.Upstream.Calls.Count);
        Assert.Equal(0, (await ReadUsageAsync(client)).UsedMonthlyChars);
    }

    [Fact]
    public async Task Chat_UsesTheLargerOutputLimitAndOnlyChargesAllowedGlossaryFields()
    {
        using var client = await SignedInClientAsync(PlanTier.Light);
        var terms = new[] { new { source = "book", target = "书" } };
        var calls = _factory.Upstream.Calls.Count;
        using var response = await client.PostAsJsonAsync("/v1/chat/completions", new
        {
            model = Pricing.DefaultModel,
            messages = new[] { new { role = "user", content = "book" } },
            max_tokens = 8,
            max_completion_tokens = 12,
            translation_options = new { source_lang = "en", target_lang = "zh", terms, ignored = "discard" },
        });

        response.EnsureSuccessStatusCode();
        using var payload = JsonDocument.Parse(_factory.Upstream.Calls[calls].Body);
        Assert.Equal(12, payload.RootElement.GetProperty("max_tokens").GetInt32());
        var options = payload.RootElement.GetProperty("translation_options");
        Assert.False(options.TryGetProperty("ignored", out _));
        var serializedTerms = JsonSerializer.Serialize(terms);
        Assert.Equal(serializedTerms, options.GetProperty("terms").GetRawText());
        Assert.Equal("book".Length + serializedTerms.Length, (await ReadUsageAsync(client)).UsedMonthlyChars);
    }

    [Fact]
    public async Task Chat_ForwardsToDashScopeWithDeveloperKey()
    {
        var client = await SignedInClientAsync(PlanTier.Light);
        var before = await CallCountAsync();

        var response = await ChatAsync(client, 20);

        response.EnsureSuccessStatusCode();
        var call = _factory.Upstream.Calls[before];
        Assert.Equal("http://upstream.test/v1/chat/completions", call.Url);
        // 客户端自己的 Bearer 令牌绝不能转发出去;开发者 Key 会替换它。
        Assert.Equal(GatewayFactory.UpstreamKey, call.Authorization);
        Assert.Contains("translation_options", call.Body);
        using var payload = JsonDocument.Parse(call.Body);
        Assert.InRange(payload.RootElement.GetProperty("max_tokens").GetInt32(), 1, 64);
    }

    [Fact]
    public async Task Chat_ChargesTheAccountAndReturnsUpstreamBody()
    {
        var client = await SignedInClientAsync(PlanTier.Light);
        var before = await ReadUsageAsync(client);

        var response = await ChatAsync(client, 120);

        response.EnsureSuccessStatusCode();
        Assert.Contains("translated", await response.Content.ReadAsStringAsync());

        var after = await ReadUsageAsync(client);
        Assert.Equal(before.UsedMonthlyChars + 120, after.UsedMonthlyChars);
        Assert.Equal(before.RemainingMonthlyChars - 120, after.RemainingMonthlyChars);
    }

    [Fact]
    public async Task Chat_ChargesGlossaryOptions()
    {
        // 免费档日额度 2,000：先花掉 1,900，只剩 100。
        var client = await SignedInClientAsync(PlanTier.Free);
        (await ChatAsync(client, 1_900)).EnsureSuccessStatusCode();

        // 正文只有 1 字符，但 500 字的术语表必须一起计入额度——否则夹带大术语表
        // 就能用几乎为零的额度烧上游。修前这条会以 200 通过。
        var withGlossary = await ChatWithOptionsAsync(client, 1,
            new { source_lang = "en", target_lang = "zh", domains = new string('d', 500) });

        Assert.Equal(HttpStatusCode.TooManyRequests, withGlossary.StatusCode);
        Assert.Equal("daily_quota_exhausted", withGlossary.Headers.GetValues("X-FT-Quota-Reason").Single());
    }

    [Fact]
    public async Task RefreshResponse_KeepsTheFreeDailyUsage()
    {
        var client = _factory.CreateClient();
        var email = $"gw-refresh-{Guid.NewGuid():N}@example.com";
        var register = await client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest(email, "password123", null, "fp-" + Guid.NewGuid().ToString("N"), "pc"));
        register.EnsureSuccessStatusCode();
        var auth = (await register.Content.ReadFromJsonAsync<AuthResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        (await ChatAsync(client, 120)).EnsureSuccessStatusCode();

        using var fresh = _factory.CreateClient();
        var refresh = await fresh.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(auth.RefreshToken));
        refresh.EnsureSuccessStatusCode();
        var refreshed = (await refresh.Content.ReadFromJsonAsync<AuthResponse>())!;

        // 修前 refresh 固定按 deviceId=null 读用量，这里会得到 0。
        Assert.Equal(120, (int?)refreshed.Usage.UsedDailyChars);
    }

    [Fact]
    public async Task PlusChat_BillsFlashEquivalentChars()
    {
        var client = await SignedInClientAsync(PlanTier.Light);
        var before = await ReadUsageAsync(client);

        (await ChatAsync(client, 100, model: "qwen-mt-plus")).EnsureSuccessStatusCode();

        var after = await ReadUsageAsync(client);
        Assert.Equal(before.UsedMonthlyChars + 270, after.UsedMonthlyChars);
    }

    [Fact]
    public async Task PlusPrecheck_ReservesTheMultipliedQuota_WhileFlashStillFits()
    {
        // 只改记账不改预检的话,plus 能把剩余额度透支掉:闸门按 100 放行,账上却记 270。
        // 这里把日额度压到剩 200,同一个额度下 plus(需 270)必须被拒、flash(需 100)必须能过。
        var client = await SignedInClientAsync(PlanTier.Free);
        (await ChatAsync(client, 1800)).EnsureSuccessStatusCode();

        var plus = await ChatAsync(client, 100, model: "qwen-mt-plus");
        Assert.Equal(HttpStatusCode.TooManyRequests, plus.StatusCode);

        (await ChatAsync(client, 100)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Chat_UsesReportedUsageWhenUpstreamSuppliesIt()
    {
        var client = await SignedInClientAsync(PlanTier.Light);
        var email = await EmailAsync(client);
        _factory.Upstream.Responder = (_, _) => StubUpstreamHandler.Json("""
            {"choices":[{"message":{"content":"ok"}}],"usage":{"prompt_tokens":900,"completion_tokens":100}}
            """);

        try
        {
            (await ChatAsync(client, 10)).EnsureSuccessStatusCode();
        }
        finally
        {
            _factory.Upstream.Reset();
        }

        // 上报的 token 数必须压过基于字符的估算,否则成本统计就是虚的。
        var accounts = _factory.Services.GetRequiredService<AccountStore>();
        var user = accounts.FindUserByEmail(email)!;
        var (tokensIn, tokensOut, costMicros) = LastUsageEvent(user.Id);

        Assert.Equal(900, tokensIn);
        Assert.Equal(100, tokensOut);
        Assert.Equal(Pricing.TextCostMicros("qwen-mt-flash", 900, 100), costMicros);
        Assert.True(costMicros > 0);
    }

    private (long TokensIn, long TokensOut, long CostMicros) LastUsageEvent(Guid userId)
    {
        var database = _factory.Services.GetRequiredService<ServerDatabase>();
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT tokens_in, tokens_out, cost_micros FROM usage_events
            WHERE user_id = $userId ORDER BY id DESC LIMIT 1
            """;
        command.Parameters.AddWithValue("$userId", userId.ToString("D"));
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    [Fact]
    public async Task Chat_RefusesWhenMonthlyQuotaIsSpent()
    {
        // Light 没有每日上限,所以这能单独隔离出月度闸门。循环次数跟着额度常量走，
        // 改套餐额度时不要在这里再写一个会悄悄失真的固定次数。
        var client = await SignedInClientAsync(PlanTier.Light);

        for (var i = 0; i < Plans.LightMonthlyChars / 5_000; i++)
        {
            (await ChatAsync(client, 5_000)).EnsureSuccessStatusCode();
        }

        var refused = await ChatAsync(client, 1);

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal("monthly_quota_exhausted", refused.Headers.GetValues("X-FT-Quota-Reason").Single());
        Assert.Contains("monthly_quota_exhausted", await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Chat_RefusesWhenFreeDailyQuotaIsSpent()
    {
        var client = await SignedInClientAsync(PlanTier.Free);

        (await ChatAsync(client, 2_000)).EnsureSuccessStatusCode();

        var refused = await ChatAsync(client, 1);

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal("daily_quota_exhausted", refused.Headers.GetValues("X-FT-Quota-Reason").Single());
    }

    [Fact]
    public async Task Both_quota_denial_and_a_reservation_error_release_the_budget_for_retry()
    {
        // 只容一笔的预算能暴露预留泄漏：任一次拒绝或异常未归还，下一次就会被预算闸门挡住。
        using var factory = new TinyBudgetGatewayFactory();
        using var client = await BudgetTestClient.RegisterAsync(factory, PlanTier.Free);
        using var refused = await ChatAsync(client, Plans.FreeDailyChars + 1);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal("daily_quota_exhausted", Assert.Single(refused.Headers.GetValues("X-FT-Quota-Reason")));

        using var connection = factory.Services.GetRequiredService<ServerDatabase>().Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER interrupt_reservation BEFORE INSERT ON quota_reservations
            BEGIN SELECT RAISE(ABORT, 'interrupted'); END;
            """;
        command.ExecuteNonQuery();
        using var failed = await ChatAsync(client, 100);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Empty(factory.Upstream.Calls);
        Assert.Equal(0, (await ReadUsageAsync(client)).UsedMonthlyChars);

        command.CommandText = "DROP TRIGGER interrupt_reservation";
        command.ExecuteNonQuery();
        using var retry = await ChatAsync(client, 100);
        retry.EnsureSuccessStatusCode();
        Assert.Single(factory.Upstream.Calls);
        Assert.Equal(100, (await ReadUsageAsync(client)).UsedMonthlyChars);
    }

    [Fact]
    public async Task Chat_RejectsOverlongAndEmptyText()
    {
        var client = await SignedInClientAsync(PlanTier.Light);
        var before = await CallCountAsync();

        var tooLong = await ChatAsync(client, 5_001);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLong.StatusCode);
        Assert.Contains("text_too_long", await tooLong.Content.ReadAsStringAsync());

        var empty = await ChatAsync(client, 0);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Contains("text_required", await empty.Content.ReadAsStringAsync());

        // 两个请求都不能到达 DashScope——被拒绝的请求绝不能花钱。
        Assert.Equal(before, await CallCountAsync());
    }

    [Fact]
    public async Task Chat_ForwardsUpstreamFailureWithoutCharging()
    {
        var client = await SignedInClientAsync(PlanTier.Light);
        var before = await ReadUsageAsync(client);
        _factory.Upstream.Responder = (_, _) => StubUpstreamHandler.Json("""{"error":{"message":"nope"}}""", HttpStatusCode.Unauthorized);

        try
        {
            var response = await ChatAsync(client, 50);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("upstream", Assert.Single(response.Headers.GetValues("X-FT-Error-Origin")));
            var after = await ReadUsageAsync(client);
            Assert.Equal(before.UsedMonthlyChars, after.UsedMonthlyChars);
        }
        finally
        {
            _factory.Upstream.Reset();
        }
    }

    [Fact]
    public async Task Chat_ChargesAgainstTheSendingDevice()
    {
        var device = "fp-" + Guid.NewGuid().ToString("N");
        var client = await SignedInClientAsync(PlanTier.Free, device);
        var email = await EmailAsync(client);

        (await ChatAsync(client, 1_500, device)).EnsureSuccessStatusCode();

        // 每日账本按设备记账,所以要通过服务端自己使用的 store 去读。
        var accounts = _factory.Services.GetRequiredService<AccountStore>();
        var user = accounts.FindUserByEmail(email)!;
        var registered = accounts.FindDeviceByFingerprint(user.Id, device)!;

        var response = await client.GetAsync($"/api/v1/account/usage?deviceId={registered.Id:D}");
        response.EnsureSuccessStatusCode();
        var usage = (await response.Content.ReadFromJsonAsync<UsageDto>())!;
        Assert.Equal(1_500, usage.UsedDailyChars);
    }

    [Fact]
    public async Task Usage_ResolvesTheDeviceFromTheFingerprint()
    {
        var device = "fp-" + Guid.NewGuid().ToString("N");
        var client = await SignedInClientAsync(PlanTier.Free, device);

        (await ChatAsync(client, 1_200, device)).EnsureSuccessStatusCode();

        // 客户端只知道自己的 fingerprint,永远不知道服务端的 device id。
        var response = await client.GetAsync($"/api/v1/account/usage?fingerprint={device}");
        response.EnsureSuccessStatusCode();
        var usage = (await response.Content.ReadFromJsonAsync<UsageDto>())!;
        Assert.Equal(1_200, usage.UsedDailyChars);
    }

    // 设备名额用满时，携带未登记指纹的网关请求仍按认证会话绑定的设备记账。
    [Fact]
    public async Task Chat_AtDeviceLimit_ChargesTheAuthenticatedDevice()
    {
        var fingerprint = "fp-" + Guid.NewGuid().ToString("N");
        using var client = await SignedInClientAsync(PlanTier.Free, fingerprint);
        var email = await EmailAsync(client);
        for (var i = 1; i < Plans.MaxDevicesPerAccount; i++)
        {
            using var login = await client.PostAsJsonAsync("/api/v1/auth/login",
                new LoginRequest(email, "password123", $"fp-extra-{i}-{Guid.NewGuid():N}", "extra-pc"));
            login.EnsureSuccessStatusCode();
        }

        using var response = await ChatAsync(client, 20, "fp-over-limit");

        response.EnsureSuccessStatusCode();
        var usage = await client.GetFromJsonAsync<UsageDto>($"/api/v1/account/usage?fingerprint={fingerprint}");
        Assert.NotNull(usage);
        Assert.Equal(20, usage.UsedDailyChars);
        Assert.Equal(20, usage.UsedMonthlyChars);
    }

    [Fact]
    public async Task Chat_RejectsAnUnknownModelBeforeCallingUpstream()
    {
        var client = await SignedInClientAsync(PlanTier.Free);
        var before = await CallCountAsync();

        var response = await ChatAsync(client, 20, model: "gpt-4o");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("model_not_allowed", await response.Content.ReadAsStringAsync());
        Assert.Equal(before, await CallCountAsync());
        Assert.Equal(0, (await ReadUsageAsync(client)).UsedMonthlyChars);
    }

    [Fact]
    public async Task Chat_RejectsAModelPaddedWithWhitespace()
    {
        // 首尾空格能通过 IsChatModel 的话，价目表与额度倍率仍按未命中的名字回落 flash，
        // plus 就能按 1:1 记额度、按 flash 记成本。
        var client = await SignedInClientAsync(PlanTier.Free);
        var before = await CallCountAsync();

        var response = await ChatAsync(client, 20, model: " qwen-mt-plus ");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("model_not_allowed", await response.Content.ReadAsStringAsync());
        Assert.Equal(before, await CallCountAsync());
    }

    [Fact]
    public async Task Chat_TreatsZeroMaxTokensAsUnspecified()
    {
        // 有些 OpenAI 客户端把「不指定」序列化成 0；0 不能当成真实上限传给上游或估算成本。
        var client = await SignedInClientAsync(PlanTier.Free);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent.Create(new
            {
                model = "qwen-mt-flash",
                messages = new[] { new { role = "user", content = "hello" } },
                max_tokens = 0,
            }),
        };

        using var response = await client.SendAsync(request);

        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Chat_RejectsMaxTokensAboveTheCap()
    {
        var client = await SignedInClientAsync(PlanTier.Free);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent.Create(new
            {
                model = "qwen-mt-flash",
                messages = new[] { new { role = "user", content = "hello" } },
                max_tokens = 100_000,
            }),
        };

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("max_tokens_too_large", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Chat_RejectsMaxTokensOutOfProportionToTheInput()
    {
        // 5 字符输入的相对上限只有 64 token；1000 虽低于绝对上限 4096，仍必须拒绝。
        var client = await SignedInClientAsync(PlanTier.Free);
        var before = await CallCountAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent.Create(new
            {
                model = "qwen-mt-flash",
                messages = new[] { new { role = "user", content = "hello" } },
                max_tokens = 1_000,
            }),
        };

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("max_tokens_too_large", await response.Content.ReadAsStringAsync());
        Assert.Equal(before, await CallCountAsync());
        Assert.Equal(0, (await ReadUsageAsync(client)).UsedMonthlyChars);
    }

    [Fact]
    public async Task Chat_AllowsMaxTokensWithinTheRelativeLimit()
    {
        // 4000 字符的相对上限是 min(4096, 8000)=4096；长文本不能被相对上限误杀。
        var client = await SignedInClientAsync(PlanTier.Light);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent.Create(new
            {
                model = "qwen-mt-flash",
                messages = new[] { new { role = "user", content = new string('a', 4_000) } },
                max_tokens = 4_096,
            }),
        };

        using var response = await client.SendAsync(request);

        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Chat_RejectsAnOversizedBody()
    {
        var client = await SignedInClientAsync(PlanTier.Free);
        var before = await CallCountAsync();

        // 超过默认 256 KB 上限；服务端应在转发前就 413，而不是把整份 body 读完再判断。
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    model = "qwen-mt-flash",
                    messages = new[] { new { role = "user", content = new string('a', 300_000) } },
                }),
                Encoding.UTF8,
                "application/json"),
        };

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Contains("body_too_large", await response.Content.ReadAsStringAsync());
        Assert.Equal(before, await CallCountAsync());
    }

    private static async Task<string> EmailAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/v1/account/me");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AccountDto>())!.Email;
    }
}

/// <summary>与 <c>GatewayEndpoints.DeviceHeaderName</c> 一致,供测试侧使用。</summary>
internal static class GatewayEndpointConstants
{
    public const string DeviceHeader = "X-FT-Device";
}
