using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FastTranslation.Server.Api;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class AuthRefreshGraceTests(RefreshGraceFactory factory) : IClassFixture<RefreshGraceFactory>
{
    private const string Password = "sample-password-123";

    [Fact]
    public async Task Recent_rotation_replay_returns_the_same_token_and_chain_continues()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "desktop");

        using var first = await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(auth.RefreshToken));
        first.EnsureSuccessStatusCode();
        var rotated = (await first.Content.ReadFromJsonAsync<AuthResponse>())!;
        Assert.NotEqual(auth.RefreshToken, rotated.RefreshToken);

        // 模拟服务端已轮换但客户端因更新退出/网络切换没收到回包：拿旧令牌重放返回同一组结果。
        using var replay = await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(auth.RefreshToken));
        replay.EnsureSuccessStatusCode();
        var replayed = (await replay.Content.ReadFromJsonAsync<AuthResponse>())!;
        Assert.Equal(rotated.RefreshToken, replayed.RefreshToken);
        Assert.Equal(rotated.AccessToken, replayed.AccessToken);

        using var next = await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(replayed.RefreshToken));
        next.EnsureSuccessStatusCode();
        var nextAuth = (await next.Content.ReadFromJsonAsync<AuthResponse>())!;
        Assert.NotEqual(rotated.RefreshToken, nextAuth.RefreshToken);
        await AssertSignedInAsync(client, nextAuth.AccessToken);
    }

    [Fact]
    public async Task Concurrent_rotation_requests_for_the_same_token_all_succeed()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "concurrent");

        var tasks = Enumerable.Range(0, 8)
            .Select(_ => client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(auth.RefreshToken)))
            .ToArray();
        var responses = await Task.WhenAll(tasks);
        try
        {
            var tokens = new List<string>();
            foreach (var response in responses)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var body = await response.Content.ReadFromJsonAsync<AuthResponse>();
                tokens.Add(body!.RefreshToken);
            }
            Assert.Single(tokens.Distinct());
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    [Fact]
    public async Task After_the_grace_window_old_token_is_rejected_but_current_token_still_works()
    {
        using var client = factory.CreateClient();
        var auth = await RegisterAsync(client, "expiry");

        using var first = await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(auth.RefreshToken));
        first.EnsureSuccessStatusCode();
        var rotated = (await first.Content.ReadFromJsonAsync<AuthResponse>())!;

        factory.ClockTime.Advance(TimeSpan.FromSeconds(61));

        using var late = await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(auth.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, late.StatusCode);

        using var current = await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(rotated.RefreshToken));
        current.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Logout_ends_only_that_session_and_blocks_its_cached_replay()
    {
        using var desktop = factory.CreateClient();
        using var laptop = factory.CreateClient();
        var sessionA = await RegisterAsync(desktop, "pc-a");
        using var loginB = await laptop.PostAsJsonAsync("/api/v1/auth/login",
            new LoginRequest(sessionA.Account.Email, Password, "fp-pc-b", "laptop"));
        loginB.EnsureSuccessStatusCode();
        var sessionB = (await loginB.Content.ReadFromJsonAsync<AuthResponse>())!;

        // 先在会话 A 里做一次正常轮换，让旧令牌进入宽限缓存。
        using var rotatedA = await desktop.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(sessionA.RefreshToken));
        rotatedA.EnsureSuccessStatusCode();
        var currentA = (await rotatedA.Content.ReadFromJsonAsync<AuthResponse>())!;

        using var logout = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/logout");
        logout.Headers.Authorization = new AuthenticationHeaderValue("Bearer", currentA.AccessToken);
        using var logoutResponse = await desktop.SendAsync(logout);
        logoutResponse.EnsureSuccessStatusCode();

        // A 的宽限缓存也不能把已退出的会话救回来；A 的新令牌同样失效。
        using var cachedReplay = await desktop.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(sessionA.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, cachedReplay.StatusCode);
        using var currentReplay = await desktop.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(currentA.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, currentReplay.StatusCode);

        // B 设备不受影响，照常刷新并保持登录。
        using var refreshB = await laptop.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(sessionB.RefreshToken));
        refreshB.EnsureSuccessStatusCode();
        var renewedB = (await refreshB.Content.ReadFromJsonAsync<AuthResponse>())!;
        await AssertSignedInAsync(laptop, renewedB.AccessToken);
    }

    [Fact]
    public async Task Password_change_immediately_invalidates_cached_replay_for_all_sessions()
    {
        using var desktop = factory.CreateClient();
        using var laptop = factory.CreateClient();
        var sessionA = await RegisterAsync(desktop, "pc-pw-a");
        using var loginB = await laptop.PostAsJsonAsync("/api/v1/auth/login",
            new LoginRequest(sessionA.Account.Email, Password, "fp-pw-b", "laptop"));
        loginB.EnsureSuccessStatusCode();
        var sessionB = (await loginB.Content.ReadFromJsonAsync<AuthResponse>())!;

        using var rotatedA = await desktop.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(sessionA.RefreshToken));
        rotatedA.EnsureSuccessStatusCode();
        var currentA = (await rotatedA.Content.ReadFromJsonAsync<AuthResponse>())!;

        using var changed = await desktop.PostAsJsonAsync("/api/v1/account/password",
            new ChangePasswordRequest(Password, "changed-password-789", "fp-pw-a", "desktop"));
        changed.EnsureSuccessStatusCode();

        using var replayA = await desktop.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(sessionA.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, replayA.StatusCode);
        using var replayOldB = await laptop.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(sessionB.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, replayOldB.StatusCode);
        using var replayCurrentA = await laptop.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(currentA.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, replayCurrentA.StatusCode);
    }

    private static async Task<AuthResponse> RegisterAsync(HttpClient client, string tag)
    {
        var email = $"grace-{tag}-{Guid.NewGuid():N}@example.com";
        using var response = await client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest(email, Password, null, $"fp-{tag}", tag));
        response.EnsureSuccessStatusCode();
        var auth = (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth;
    }

    private static async Task AssertSignedInAsync(HttpClient client, string accessToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/account/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}


public sealed class RefreshGraceFactory : ServerFactory
{
    public RefreshGraceFactory()
    {
        Clock = new ManualTimeProvider(1_800_000_000);
    }

    internal ManualTimeProvider ClockTime => (ManualTimeProvider)Clock!;

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Server:RefreshTokenReuseIntervalSeconds"] = "60",
            }));
    }
}
