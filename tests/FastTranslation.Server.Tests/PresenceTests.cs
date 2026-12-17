using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FastTranslation.Server.Api;
using FastTranslation.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class PresenceTests : IDisposable
{
    private const string Heartbeat = "/api/v1/account/heartbeat";
    private const string Presence = "/api/v1/admin/presence";
    private const string Email = "presence@example.com";
    private readonly ManualTimeProvider _clock = new(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    private readonly ServerFactory _factory;
    private readonly HttpClient _client;
    private readonly HttpClient _admin;

    public PresenceTests()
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
    public async Task Heartbeat_requires_a_session_and_presence_requires_admin_access()
    {
        using var anonymous = await _client.PostAsync(Heartbeat, null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var adminOnly = await _admin.PostAsync(Heartbeat, null);
        Assert.Equal(HttpStatusCode.Unauthorized, adminOnly.StatusCode);
        var user = await RegisterAsync();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", user.AccessToken);
        using var denied = await _client.GetAsync(Presence);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        await AssertCountsAsync(0, 0);
    }

    [Fact]
    public async Task Several_devices_and_repeated_heartbeats_count_once_per_account_without_usage()
    {
        var desktop = await RegisterAsync();
        var laptop = await AuthAsync("login", new LoginRequest(Email, "password123", "laptop", "pc"));
        var other = await RegisterAsync("other@example.com");
        await AssertCountsAsync(0, 0);
        await BeatAsync(desktop);
        await BeatAsync(desktop);
        await BeatAsync(laptop);
        await AssertCountsAsync(1, 0);
        await BeatAsync(other);
        await AssertCountsAsync(2, 0);
        var usage = await _admin.GetFromJsonAsync<AdminUsageResponse>("/api/v1/admin/usage?days=1");
        Assert.NotNull(usage);
        Assert.Equal(0, usage.Total.Requests);
    }

    [Fact]
    public async Task Only_the_latest_heartbeat_extends_presence_and_the_five_minute_window_is_independent()
    {
        var user = await RegisterAsync();
        var store = _factory.Services.GetRequiredService<AccountStore>();
        var device = Assert.Single(store.ListDevices(user.Account.Id));
        Assert.True(store.RecordUsage(user.Account.Id, device.Id, 1, "synthetic", 1, 1, 1, _clock.Unix, "gateway"));
        await AssertCountsAsync(0, 1);
        await BeatAsync(user);
        _clock.Advance(TimeSpan.FromSeconds(60));
        await BeatAsync(user);
        _clock.Advance(TimeSpan.FromSeconds(119));
        await AssertCountsAsync(1, 1);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await AssertCountsAsync(0, 1);
        _clock.Advance(TimeSpan.FromSeconds(120));
        await AssertCountsAsync(0, 0);
    }

    [Fact]
    public async Task Token_rotation_preserves_presence_but_logout_revokes_it_immediately()
    {
        var user = await RegisterAsync();
        await BeatAsync(user);
        var renewed = await AuthAsync("refresh", new RefreshRequest(user.RefreshToken));
        await AssertCountsAsync(1, 0);
        await BeatAsync(renewed);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", renewed.AccessToken);
        using var logout = await _client.PostAsync("/api/v1/auth/logout", null);
        logout.EnsureSuccessStatusCode();
        await AssertCountsAsync(0, 0);
        await BeatAsync(renewed, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Removing_the_reporting_device_or_disabling_the_account_excludes_its_heartbeat()
    {
        var desktop = await RegisterAsync();
        var laptop = await AuthAsync("login", new LoginRequest(Email, "password123", "laptop", "pc"));
        await BeatAsync(laptop);
        await AssertCountsAsync(1, 0);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", desktop.AccessToken);
        var list = await _client.GetFromJsonAsync<DeviceListResponse>("/api/v1/account/devices");
        Assert.NotNull(list);
        var removed = Assert.Single(list.Devices, device => !device.IsCurrent);
        using var delete = await _client.DeleteAsync($"/api/v1/account/devices/{removed.Id:D}");
        delete.EnsureSuccessStatusCode();
        await AssertCountsAsync(0, 0);
        await BeatAsync(laptop, HttpStatusCode.Unauthorized);
        await BeatAsync(desktop);
        await AssertCountsAsync(1, 0);
        using var disable = await _admin.PostAsync($"/api/v1/admin/accounts/{Email}/disable", null);
        disable.EnsureSuccessStatusCode();
        await AssertCountsAsync(0, 0);
        await BeatAsync(desktop, HttpStatusCode.Unauthorized);
    }

    private Task<AuthResponse> RegisterAsync(string email = Email) =>
        AuthAsync("register", new RegisterRequest(email, "password123", null, "desktop", "pc"));

    private async Task<AuthResponse> AuthAsync(string action, object body)
    {
        using var response = await _client.PostAsJsonAsync("/api/v1/auth/" + action, body);
        response.EnsureSuccessStatusCode();
        return Assert.IsType<AuthResponse>(await response.Content.ReadFromJsonAsync<AuthResponse>());
    }

    private async Task BeatAsync(AuthResponse user, HttpStatusCode expected = HttpStatusCode.NoContent)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Heartbeat);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", user.AccessToken);
        using var response = await _client.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
    }

    private async Task AssertCountsAsync(int online, int active)
    {
        foreach (var path in new[] { Presence, "/api/v1/admin/overview" })
        {
            var snapshot = await _admin.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal(_clock.Unix, snapshot.GetProperty("asOfUnix").GetInt64());
            Assert.Equal(online, snapshot.GetProperty("onlineUsers").GetInt32());
            Assert.Equal(active, snapshot.GetProperty("active5m").GetInt32());
            if (path == Presence) Assert.Equal(3, snapshot.EnumerateObject().Count());
        }
    }
}
