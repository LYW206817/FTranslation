using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FastTranslation.Server.Api;
using FastTranslation.Server.Domain;
using Xunit;

namespace FastTranslation.Server.Tests;

/// <summary>
/// 设备管理的闭环：列表标出当前设备、不能移除自己、不能移除别人的设备，
/// 以及“移除一台后新的设备能登录”。
/// </summary>
public class AccountDeviceTests : IClassFixture<ServerFactory>
{
    private const string DeviceHeader = "X-FT-Device";

    private readonly ServerFactory _factory;
    private readonly HttpClient _client;

    public AccountDeviceTests(ServerFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static string UniqueEmail() => $"devices-{Guid.NewGuid():N}@example.com";

    private async Task<AuthResponse> RegisterAsync(HttpClient client, string email, string fingerprint)
    {
        var response = await client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest(email, "password123", null, fingerprint, "test-pc"));
        response.EnsureSuccessStatusCode();
        var auth = (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth;
    }

    private Task<HttpResponseMessage> LoginAsync(string email, string fingerprint, string name, string? clientKind = null) =>
        _client.PostAsJsonAsync("/api/v1/auth/login",
            new LoginRequest(email, "password123", fingerprint, name, clientKind));

    private static async Task<DeviceListResponse> GetDevicesAsync(HttpClient client, string fingerprint)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/account/devices");
        request.Headers.Add(DeviceHeader, fingerprint);
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<DeviceListResponse>())!;
    }

    private static Task<HttpResponseMessage> DeleteAsync(HttpClient client, Guid deviceId, string fingerprint)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/account/devices/{deviceId:D}");
        request.Headers.Add(DeviceHeader, fingerprint);
        return client.SendAsync(request);
    }

    [Fact]
    public async Task Devices_ListShowsEveryDeviceAndMarksTheCaller()
    {
        var email = UniqueEmail();
        var client = _factory.CreateClient();
        await RegisterAsync(client, email, "fp-current");
        (await LoginAsync(email, "fp-laptop", "laptop")).EnsureSuccessStatusCode();

        var list = await GetDevicesAsync(client, "fp-current");

        Assert.Equal(2, list.Devices.Count);
        Assert.Equal(5, list.MaxDevices);
        var current = Assert.Single(list.Devices, device => device.IsCurrent);
        Assert.Equal("test-pc", current.Name);
    }

    [Fact]
    public async Task Devices_marks_the_authenticated_device_without_a_fingerprint_header()
    {
        var email = UniqueEmail();
        using var client = _factory.CreateClient();
        await RegisterAsync(client, email, "fixture-desktop");
        using var second = await LoginAsync(email, "fixture-laptop", "laptop");
        second.EnsureSuccessStatusCode();

        var list = await client.GetFromJsonAsync<DeviceListResponse>("/api/v1/account/devices");

        Assert.NotNull(list);
        Assert.Equal("test-pc", Assert.Single(list.Devices, device => device.IsCurrent).Name);
    }

    [Fact]
    public async Task Devices_BlankNameOnLoginKeepsTheExistingName()
    {
        // 网关转发时 RegisterDevice 拿到的名字是空串；登录也不能把客户端设置过的名字抹掉。
        var email = UniqueEmail();
        var client = _factory.CreateClient();
        await RegisterAsync(client, email, "fp-current");

        (await LoginAsync(email, "fp-current", "")).EnsureSuccessStatusCode();

        var list = await GetDevicesAsync(client, "fp-current");
        var current = Assert.Single(list.Devices, device => device.IsCurrent);
        Assert.Equal("test-pc", current.Name);
    }

    [Fact]
    public async Task Devices_CannotRemoveTheCallingDevice()
    {
        var client = _factory.CreateClient();
        await RegisterAsync(client, UniqueEmail(), "fp-current");
        var list = await GetDevicesAsync(client, "fp-current");
        var current = Assert.Single(list.Devices, device => device.IsCurrent);

        var response = await DeleteAsync(client, current.Id, "fp-current");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("device_is_current",
            (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error);
    }

    [Fact]
    public async Task Devices_CannotRemoveAnotherAccountsDevice()
    {
        var owner = _factory.CreateClient();
        await RegisterAsync(owner, UniqueEmail(), "fp-owner");
        var ownerDevices = await GetDevicesAsync(owner, "fp-owner");
        var owned = ownerDevices.Devices[0];

        var intruder = _factory.CreateClient();
        await RegisterAsync(intruder, UniqueEmail(), "fp-intruder");

        var response = await DeleteAsync(intruder, owned.Id, "fp-intruder");

        // 404 而不是 403：不要向别的账号确认这个设备 id 存在
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("device_missing",
            (await response.Content.ReadFromJsonAsync<ErrorResponse>())!.Error);
        Assert.Contains((await GetDevicesAsync(owner, "fp-owner")).Devices, device => device.Id == owned.Id);
    }

    [Fact]
    public async Task RevivingARemovedDeviceNeedsAFreeSlot()
    {
        var email = UniqueEmail();
        var client = _factory.CreateClient();
        await RegisterAsync(client, email, "fp-a");
        (await LoginAsync(email, "fp-b", "b")).EnsureSuccessStatusCode();
        for (var i = 3; i <= Plans.MaxDevicesPerAccount; i++)
        {
            (await LoginAsync(email, $"fp-extra-{i}", "extra-pc")).EnsureSuccessStatusCode();
        }

        // 移除 b 后由新设备占用腾出的名额。
        var list = await GetDevicesAsync(client, "fp-a");
        var b = Assert.Single(list.Devices, device => device.Name == "b");
        (await DeleteAsync(client, b.Id, "fp-a")).EnsureSuccessStatusCode();
        (await LoginAsync(email, "fp-replacement", "replacement")).EnsureSuccessStatusCode();

        // 重新登录已移除的设备也需要一个空余名额。
        var revive = await LoginAsync(email, "fp-b", "b");

        Assert.Equal(HttpStatusCode.BadRequest, revive.StatusCode);
        Assert.Equal("device_limit_reached",
            (await revive.Content.ReadFromJsonAsync<ErrorResponse>())!.Error);
    }

    [Fact]
    public async Task Login_AllowsFiveSharedDevicesAndBlocksTheSixthUntilRemoval()
    {
        var email = UniqueEmail();
        var client = _factory.CreateClient();
        await RegisterAsync(client, email, "fp-first");

        var secondLogin = await LoginAsync(email, "fp-second", "laptop");
        secondLogin.EnsureSuccessStatusCode();
        var second = (await secondLogin.Content.ReadFromJsonAsync<AuthResponse>())!;
        (await LoginAsync(email, "fp-third", "desktop")).EnsureSuccessStatusCode();
        using var fourth = await LoginAsync(email, "fp-fourth", "work-pc");
        Assert.Equal(HttpStatusCode.OK, fourth.StatusCode);
        using var fifth = await LoginAsync(email, "fp-fifth", "browser", clientKind: "browser-extension");
        Assert.Equal(HttpStatusCode.OK, fifth.StatusCode);

        using var blocked = await LoginAsync(email, "fp-sixth", "new-pc");
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Equal("device_limit_reached",
            (await blocked.Content.ReadFromJsonAsync<ErrorResponse>())!.Error);

        using var returning = await LoginAsync(email, "fp-fifth", "browser", clientKind: "browser-extension");
        Assert.Equal(HttpStatusCode.OK, returning.StatusCode);
        var list = await GetDevicesAsync(client, "fp-first");
        Assert.Equal(5, list.MaxDevices);
        Assert.Equal(5, list.Devices.Count);

        // 从第一台移除第二台
        var laptop = Assert.Single(list.Devices, device => device.Name == "laptop");
        (await DeleteAsync(client, laptop.Id, "fp-first")).EnsureSuccessStatusCode();

        using var removedClient = _factory.CreateClient();
        removedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", second.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await removedClient.GetAsync("/api/v1/account/me")).StatusCode);

        // 被移除设备的 refresh token 随即失效
        var refresh = await _client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(second.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);

        using var admitted = await LoginAsync(email, "fp-sixth", "new-pc");
        Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
    }

    [Fact]
    public async Task Login_AdmitsOnlyOneDeviceWhenTwoClientsCompeteForTheLastSlot()
    {
        var email = UniqueEmail();
        using var client = _factory.CreateClient();
        await RegisterAsync(client, email, "fp-first");
        for (var i = 2; i < Plans.MaxDevicesPerAccount; i++)
        {
            using var login = await LoginAsync(email, $"fp-{i}", "pc");
            login.EnsureSuccessStatusCode();
        }

        var attempts = await Task.WhenAll(
            LoginAsync(email, "fp-desktop", "desktop"),
            LoginAsync(email, "fp-browser", "browser", clientKind: "browser-extension"));

        using var accepted = Assert.Single(attempts, response => response.StatusCode == HttpStatusCode.OK);
        using var refused = Assert.Single(attempts, response => response.StatusCode == HttpStatusCode.BadRequest);
        Assert.Equal("device_limit_reached", (await refused.Content.ReadFromJsonAsync<ErrorResponse>())!.Error);
        Assert.Equal(5, (await GetDevicesAsync(client, "fp-first")).Devices.Count);
    }
}
