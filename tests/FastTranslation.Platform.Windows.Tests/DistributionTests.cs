using System.Net;
using System.Net.Http;
using System.Text.Json;
using Xunit;

namespace FastTranslation.Platform.Windows.Tests;

public sealed class DistributionTests
{
    private const string Version = "1.5.15";
    private readonly Clock _clock = new();
    private readonly MemoryStore _store = new();
    private readonly Guid _attempt = Guid.NewGuid();

    [Fact]
    public async Task Opt_out_clears_the_marker_and_retries_without_starting_a_request()
    {
        var capture = new Capture();
        using var client = new DistributionClient(_store, capture, _clock);
        _store.Set("FirstOpen", $"{Version}|new|{_attempt:D}");
        client.WindowShown(Version, "manual");
        client.UpdateVerified(Version);
        await client.FlushAsync(CancellationToken.None);
        Assert.Empty(_store.Pending());
        Assert.True(client.TrySetEnabled(true));
        client.WindowShown(Version, "manual");
        Assert.Equal(2, _store.Pending().Count);
        Assert.True(client.TrySetEnabled(false));
        Assert.Empty(_store.Pending());
        Assert.Null(_store.Get("FirstOpen"));
        await client.FlushAsync(CancellationToken.None);
        Assert.Empty(capture.Sent);
    }

    [Fact]
    public async Task Unauthenticated_start_retries_the_same_install_receipt_and_never_repeats_first_open()
    {
        var capture = new Capture { Offline = true };
        _store.Set("Enabled", "1");
        _store.Set("FirstOpen", $"{Version}|new|{_attempt:D}");
        var name = $"{_attempt:D}.installed";
        _store.Set(name, JsonSerializer.Serialize(new
        {
            attempt = _attempt, version = Version, channel = "new", kind = "installed", at = _clock.Unix,
        }));
        using (var offline = new DistributionClient(_store, capture, _clock))
        {
            offline.WindowShown(Version, "setup");
            offline.WindowShown(Version, "manual");
            await offline.FlushAsync(CancellationToken.None);
            Assert.Equal(3, _store.Pending().Count);
        }
        var retry = new Capture();
        using var client = new DistributionClient(_store, retry, _clock);
        client.WindowShown(Version, "auto");
        await client.FlushAsync(CancellationToken.None);
        Assert.Empty(_store.Pending());
        Assert.Equal(3, retry.Sent.Count);
        var first = Assert.Single(retry.Sent, x => x.GetProperty("kind").GetString() == "firstOpen");
        Assert.Equal(_attempt, first.GetProperty("attempt").GetGuid());
        Assert.Equal("setup", first.GetProperty("launch").GetString());
        Assert.Equal("new", first.GetProperty("channel").GetString());
        Assert.DoesNotContain("email", first.GetRawText());
        Assert.DoesNotContain("device", first.GetRawText());
    }

    [Fact]
    public async Task First_sample_per_version_and_beijing_day_does_not_share_an_id_with_another_day()
    {
        var capture = new Capture();
        using var client = new DistributionClient(_store, capture, _clock);
        Assert.True(client.TrySetEnabled(true));
        client.WindowShown(Version, "auto");
        client.WindowShown(Version, "manual");
        _clock.Unix++;
        client.WindowShown(Version, "manual");
        client.WindowShown("1.5.16", "update");
        client.UpdateVerified("1.5.16");
        await client.FlushAsync(CancellationToken.None);
        Assert.Equal(4, capture.Sent.Count);
        Assert.Equal(4, capture.Sent.Select(x => x.GetProperty("attempt").GetGuid()).Distinct().Count());
        var upgrade = Assert.Single(capture.Sent, e => e.GetProperty("channel").GetString() == "upgrade");
        Assert.Equal("verified", upgrade.GetProperty("kind").GetString());
        Assert.Equal("1.5.16", upgrade.GetProperty("version").GetString());
        Assert.Equal(3, capture.Sent.Count(e => e.GetProperty("kind").GetString() == "active"));
    }

    [Theory]
    [InlineData(true, 3)]
    [InlineData(false, 0)]
    public async Task Silent_upgrade_from_versions_without_statistics_only_reports_after_opt_in(bool allow, int count)
    {
        var capture = new Capture();
        using var client = new DistributionClient(_store, capture, _clock);
        _store.Set("UpgradeOffer", $"{Version}|{_clock.Unix}");
        Assert.False(client.HasUpgradeOffer("1.5.16"));
        Assert.True(client.HasUpgradeOffer(Version));
        client.ResolveUpgradeOffer(Version, allow);
        client.ResolveUpgradeOffer(Version, true);
        Assert.False(client.HasUpgradeOffer(Version));
        client.WindowShown(Version, "update");
        await client.FlushAsync(CancellationToken.None);
        Assert.Equal(count, capture.Sent.Count);
        Assert.DoesNotContain(capture.Sent, x => x.GetProperty("channel").GetString() == "new");
        if (!allow) return;
        var pair = capture.Sent.Where(e => e.GetProperty("channel").GetString() == "upgrade").ToList();
        Assert.Equal(2, pair.Count);
        Assert.Single(pair.Select(x => x.GetProperty("attempt").GetGuid()).Distinct());
    }

    [Fact]
    public async Task Invalid_payloads_are_dropped_and_transient_failures_are_retried_up_to_seven_days()
    {
        var capture = new Capture { Code = HttpStatusCode.TooManyRequests };
        using var client = new DistributionClient(_store, capture, _clock);
        Assert.True(client.TrySetEnabled(true));
        _store.Set("x.invalid", "{");
        _store.Set("bad.extra", "{\"private\":\"not-for-network\"}");
        _store.Set("FirstOpen", $"1.5.14|new|{_attempt:D}");
        client.WindowShown(Version, "manual");
        await client.FlushAsync(CancellationToken.None);
        Assert.Single(_store.Pending());
        var first = Assert.Single(capture.Sent);
        Assert.Equal("active", first.GetProperty("kind").GetString());
        _clock.Unix += 604800;
        await client.FlushAsync(CancellationToken.None);
        Assert.Equal(2, capture.Sent.Count);
        Assert.Equal(first.GetRawText(), capture.Sent[1].GetRawText());
        _clock.Unix++;
        await client.FlushAsync(CancellationToken.None);
        Assert.Equal(2, capture.Sent.Count);
        Assert.Empty(_store.Pending());
    }

    [Fact]
    public async Task Concurrent_flush_and_consent_revocation_cancel_an_in_flight_retry()
    {
        var capture = new Capture { Hold = true };
        using var client = new DistributionClient(_store, capture, _clock);
        client.TrySetEnabled(true);
        client.UpdateVerified(Version);
        var flush = client.FlushAsync(CancellationToken.None);
        await capture.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await client.FlushAsync(CancellationToken.None);
        Assert.True(client.TrySetEnabled(false));
        await flush.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(_store.Pending());
        Assert.Single(capture.Sent);
    }

    private sealed class Clock : TimeProvider
    {
        public long Unix { get; set; } = new DateTimeOffset(2026, 10, 1, 15, 59, 59, TimeSpan.Zero).ToUnixTimeSeconds();
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Unix);
    }

    private sealed class MemoryStore : IDistributionStorage
    {
        private readonly Dictionary<string, string> _state = new(StringComparer.Ordinal);
        public string? Get(string key) => _state.GetValueOrDefault(key);
        public void Set(string key, string? value)
        {
            if (value is null) _state.Remove(key);
            else _state[key] = value;
        }
        public IReadOnlyList<string> Pending() => _state.Keys.Where(k => k.Contains('.')).ToArray();
        public void ClearPending()
        {
            foreach (var key in Pending()) _state.Remove(key);
        }
    }

    private sealed class Capture : HttpMessageHandler
    {
        public List<JsonElement> Sent { get; } = [];
        public bool Offline { get; init; }
        public bool Hold { get; init; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HttpStatusCode Code { get; init; } = HttpStatusCode.NoContent;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://ftranslation.cn/api/v1/distribution/events", request.RequestUri?.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.Equal(HttpMethod.Post, request.Method);
            Sent.Add(JsonSerializer.Deserialize<JsonElement>(
                await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)));
            Started.TrySetResult();
            if (Offline) throw new HttpRequestException("offline");
            if (Hold) await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return new HttpResponseMessage(Code);
        }
    }
}
