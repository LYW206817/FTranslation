using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FastTranslation.Server.Api;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class AccountSessionEndpointTests(ServerFactory factory) : IClassFixture<ServerFactory>
{
    private const string Password = "sample-password-123";
    private const string Fingerprint = "test-desktop";
    private const string Me = "/api/v1/account/me";

    [Fact]
    public async Task Password_change_rejects_both_old_access_tokens_and_accepts_the_replacement()
    {
        using var desktop = factory.CreateClient();
        using var laptop = factory.CreateClient();
        var original = await RegisterAsync(desktop);
        using var login = await laptop.PostAsJsonAsync("/api/v1/auth/login",
            new LoginRequest(original.Account.Email, Password, "test-laptop", "laptop"));
        await UseSessionAsync(laptop, login);
        Assert.Equal(original.Account, await laptop.GetFromJsonAsync<AccountDto>(Me));

        using var changed = await desktop.PostAsJsonAsync("/api/v1/account/password",
            new ChangePasswordRequest(Password, "replacement-password-456", Fingerprint, "desktop"));
        changed.EnsureSuccessStatusCode();

        // 同一台设备也要换用改密回包中的新令牌，不能因设备未变而放行旧会话。
        using var previous = await desktop.GetAsync(Me);
        using var other = await laptop.GetAsync(Me);
        Assert.Equal(HttpStatusCode.Unauthorized, previous.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, other.StatusCode);
        await UseSessionAsync(desktop, changed);
        Assert.Equal(original.Account, await desktop.GetFromJsonAsync<AccountDto>(Me));
    }

    [Fact]
    public async Task Failed_deletion_keeps_the_session_but_reusing_the_email_does_not_revive_it()
    {
        using var owner = factory.CreateClient();
        var original = await RegisterAsync(owner);
        var email = original.Account.Email;
        using var rejected = await owner.PostAsJsonAsync("/api/v1/account/delete",
            new DeleteAccountRequest(Password, "unrelated@example.com"));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("confirmation_mismatch", (await rejected.Content.ReadFromJsonAsync<ErrorResponse>())?.Error);
        Assert.Equal(original.Account, await owner.GetFromJsonAsync<AccountDto>(Me));
        using var refresh = await owner.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(original.RefreshToken));
        var renewed = await UseSessionAsync(owner, refresh);

        using var deleted = await owner.PostAsJsonAsync("/api/v1/account/delete",
            new DeleteAccountRequest(Password, $"  {email.ToUpperInvariant()}  "));
        deleted.EnsureSuccessStatusCode();
        using var replacement = factory.CreateClient();
        var recreated = await RegisterAsync(replacement, email);
        Assert.NotEqual(original.Account.Id, recreated.Account.Id);

        // 使用刚刚轮换的新令牌，避免把已消费的旧令牌被拒误判成注销生效。
        using var stale = await owner.GetAsync(Me);
        using var retry = await owner.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(renewed.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, retry.StatusCode);
        Assert.Equal(recreated.Account, await replacement.GetFromJsonAsync<AccountDto>(Me));
    }

    [Fact]
    public async Task A_valid_account_session_cannot_change_its_plan_through_the_admin_endpoint()
    {
        using var client = factory.CreateClient();
        var signedIn = await RegisterAsync(client);
        var email = Uri.EscapeDataString(signedIn.Account.Email);
        using var denied = await client.PostAsJsonAsync($"/api/v1/admin/accounts/{email}/plan",
            new PlanChangeRequest("standard", 30));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("admin_forbidden", (await denied.Content.ReadFromJsonAsync<ErrorResponse>())?.Error);
        Assert.Equal(signedIn.Account, await client.GetFromJsonAsync<AccountDto>(Me));
    }

    [Fact]
    public async Task Usage_rejects_another_accounts_device_even_when_the_local_fingerprint_matches()
    {
        using var owner = factory.CreateClient();
        using var other = factory.CreateClient();
        await RegisterAsync(owner);
        await RegisterAsync(other);
        var list = Assert.IsType<DeviceListResponse>(await other.GetFromJsonAsync<DeviceListResponse>("/api/v1/account/devices"));
        var foreignId = Assert.Single(list.Devices).Id;

        const string path = "/api/v1/account/usage?fingerprint=" + Fingerprint;
        using var denied = await owner.GetAsync($"{path}&deviceId={foreignId:D}");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal("device_missing", (await denied.Content.ReadFromJsonAsync<ErrorResponse>())?.Error);
        using var own = await owner.GetAsync(path);
        own.EnsureSuccessStatusCode();
    }

    private static async Task<AuthResponse> RegisterAsync(HttpClient client, string? email = null)
    {
        email ??= $"session-{Guid.NewGuid():N}@example.com";
        using var response = await client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest(email, Password, null, Fingerprint, "desktop"));
        return await UseSessionAsync(client, response);
    }

    private static async Task<AuthResponse> UseSessionAsync(HttpClient client, HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        var auth = Assert.IsType<AuthResponse>(await response.Content.ReadFromJsonAsync<AuthResponse>());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth;
    }
}
