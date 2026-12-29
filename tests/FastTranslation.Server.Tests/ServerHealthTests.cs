using System.Net;
using System.Text.Json;
using FastTranslation.Server.Api;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class ServerHealthTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ft-host-test-").FullName;
    private const long Now = 1_800_000_001;

    private sealed class Factory(string path) : ServerFactory
    {
        protected override int AdminRequestsPerMinute => 2;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Server:HostHealthDirectory"] = path }));
        }
    }

    private void Save(string name, object data) =>
        File.WriteAllText(Path.Combine(_folder, name + ".json"), JsonSerializer.Serialize(data));

    private void Host(long unix)
    {
        Save("current", new { unix, cpu = 0, cores = 2, memoryTotal = 100, memoryAvailable = 45,
            swapTotal = 0, swapFree = 0, diskTotal = 500, diskFree = 100, rx = 0, tx = 26,
            raw = "private-address" });
    }

    private void Security(long unix)
    {
        Save("security", new { unix, alert = false, total = 10, rejected = 2, limited = 0, adminDenied = 0,
            authDenied = 1, errors = 1, malformed = 0, maxRejected = 1, ip = "private-address" });
    }

    [Fact]
    public async Task AdminOnly_NoStore_SeparateRateLimit()
    {
        Host(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Security(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        using var factory = new Factory(_folder);
        using var client = factory.CreateClient();
        const string Url = "/api/v1/admin/server-health";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Url)).StatusCode);
        client.DefaultRequestHeaders.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
        using var response = await client.GetAsync(Url + "?range=day");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("private-address", body);
        Assert.Contains("\"memoryAvailable\":45", body);
        Assert.Contains("\"maxRejected\":1", body);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync(Url)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/admin/metrics")).StatusCode);
    }

    [Fact]
    public async Task UnsupportedRangeRejected_MissingSnapshotsRemainNull()
    {
        using var factory = new Factory(_folder);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
        const string Url = "/api/v1/admin/server-health";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Url + "?range=minute")).StatusCode);
        var data = JsonDocument.Parse(await client.GetStringAsync(Url));
        using (data)
        {
            Assert.Equal(JsonValueKind.Null, data.RootElement.GetProperty("current").ValueKind);
            Assert.Equal(JsonValueKind.Null, data.RootElement.GetProperty("security").ValueKind);
            Assert.Equal(0, data.RootElement.GetProperty("history").GetArrayLength());
        }
    }

    [Fact]
    public async Task CorruptOrStaleDataIsIsolated_ZeroAndMissingAreDifferent()
    {
        Host(Now);
        Security(Now - 181);
        File.WriteAllText(Path.Combine(_folder, "history.json"), "{");
        var data = await ServerHealth.ReadAsync(_folder, Now, "hour", default);
        Assert.Equal(0, data.Current!.Cpu);
        Assert.Equal(0, data.Current.Rx);
        Assert.Null(data.Current.Proxy);
        Assert.Empty(data.History);
        Assert.Null(data.Security);

        Host(Now - 36);
        Security(Now);
        data = await ServerHealth.ReadAsync(_folder, Now, "hour", default);
        Assert.Null(data.Current);
        Assert.Equal(0, data.Security!.Limited);
        File.WriteAllText(Path.Combine(_folder, "history.json"),
            $$"""{"hour":[{"unix":{{Now - 1}},"rx":1e309}]}""");
        Host(Now + 1);
        Save("security", new { unix = Now, total = 10 });
        data = await ServerHealth.ReadAsync(_folder, Now, "hour", default);
        Assert.Null(data.Current);
        Assert.Null(data.Security);
        Assert.Empty(data.History);
    }

    [Fact]
    public async Task DistinctBucketsKeepGaps_AlertsRequireConsecutiveMinutes()
    {
        var points = new[] { -180, -120, -60, -60, 0, 60, -3600 }
            .Select(offset => new { unix = Now - 1 + offset, memory = 92, cpu = 0 }).ToArray();
        Save("history", new { hour = points, day = points, week = points });
        var data = await ServerHealth.ReadAsync(_folder, Now, "hour", default);
        Assert.Equal(4, data.History.Count);
        Assert.False(data.MemoryHigh);
        Save("history", new { hour = points.Where(p => p.unix <= Now).Distinct().OrderBy(p => p.unix), day = points, week = points });
        data = await ServerHealth.ReadAsync(_folder, Now, "day", default);
        Assert.Equal(2, data.History.Count);
        Assert.Equal(600, data.IntervalSeconds);
        Assert.True(data.MemoryHigh);
        data = await ServerHealth.ReadAsync(_folder, Now + 300, "week", default);
        Assert.False(data.MemoryHigh);
        Assert.Equal(3600, data.IntervalSeconds);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
