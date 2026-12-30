using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastTranslation.Platform.Windows;

/// <summary>安装版匿名统计。首屏实际可交互后才消费安装器留下的首次打开凭证；没有凭证不能推测为新装。</summary>
public sealed class DistributionClient : IDisposable
{
    private const string Endpoint = "https://ftranslation.cn/api/v1/distribution/events";
    private const int MaxEntries = 64;
    private const int MaxAgeSeconds = 7 * 86_400;
    private const string FirstOpen = "FirstOpen";
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private readonly IDistributionStorage _store;
    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly Lock _sync = new();
    private CancellationTokenSource _consent = new();
    private int _sending;
    private bool _disposed;
    private bool _revoked;

    private sealed record Entry(Guid Attempt, string Version, string Channel, string Kind, long At, string? Launch);

    public DistributionClient() : this(new DistributionStorage(), new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false,
    }, TimeProvider.System) { }

    internal DistributionClient(IDistributionStorage store, HttpMessageHandler handler, TimeProvider clock)
    {
        _store = store;
        _clock = clock;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
    }

    private long Now => _clock.GetUtcNow().ToUnixTimeSeconds();

    public bool Enabled
    {
        get
        {
            lock (_sync)
            {
                // 与安装器一致，只有从未设置过时才使用开启的默认值。
                try { return !_disposed && !_revoked && _store.Get("Enabled") is null or "1"; }
                catch (Exception ex) when (StorageError(ex)) { return false; }
            }
        }
    }

    /// <summary>
    /// 先停止发送，再持久化关闭。关闭状态也是清理未完成时的屏障，清理成功前不允许重新启用。
    /// LastSample 仅为本机版本与北京日期，不含事件编号，保留它避免同日重复计数。
    /// </summary>
    public bool TrySetEnabled(bool enabled)
    {
        lock (_sync)
        {
            if (_disposed) return false;
            try
            {
                if (!enabled)
                {
                    _revoked = true;
                    _consent.Cancel();
                    _store.Set("Enabled", "0");
                    ClearHistory();
                    return true;
                }

                // 上次关闭可能在任意一次注册表写入后中断。即便重启，旧队列也不能随开启一起恢复。
                if (_revoked || _store.Get("Enabled") is not (null or "1")) ClearHistory();
                _store.Set("Enabled", "1");
                if (_consent.IsCancellationRequested)
                {
                    _consent.Dispose();
                    _consent = new CancellationTokenSource();
                }
                _revoked = false;
                return true;
            }
            catch (Exception ex) when (StorageError(ex)) { return false; }
        }
    }

    private void ClearHistory()
    {
        _store.ClearPending();
        _store.Set(FirstOpen, null);
        _store.Set("UpgradeOffer", null);
    }

    /// <summary>只由登录窗口或主窗口首次渲染调用。每天每版本只记一次启动样本，样本之间不复用编号。</summary>
    public void WindowShown(string version, string launch)
    {
        lock (_sync)
        {
            if (!Enabled || !ValidVersion(version) || !ValidLaunch(launch)) return;
            try
            {
                var now = Now;
                var marker = _store.Get(FirstOpen)?.Split('|');
                if (marker is [var installed, var channel, var raw] && installed == version && InstallMode(channel)
                    && Guid.TryParseExact(raw, "D", out var attempt) && attempt != Guid.Empty)
                {
                    Queue(new Entry(attempt, version, channel, "firstOpen", now, launch));
                    _store.Set(FirstOpen, null);
                }
                RecordDailySample(version, launch, now);
            }
            catch (Exception ex) when (StorageError(ex)) { }
        }
    }

    // 一天内升级又回退不能重复计同一版本。原来的“版本|北京日”也是有效的单元素集合。
    private void RecordDailySample(string version, string launch, long now)
    {
        var day = ((now + 28_800) / 86_400).ToString(CultureInfo.InvariantCulture);
        var versions = new HashSet<string>(StringComparer.Ordinal);
        if (_store.Get("LastSample")?.Split('|') is [var previous, var date] && date == day)
            foreach (var item in previous.Split(','))
                if (ValidVersion(item)) versions.Add(item);

        if (!versions.Add(version)) return;
        Queue(new Entry(Guid.NewGuid(), version, "client", "active", now, launch));
        _store.Set("LastSample", string.Join(',', versions) + "|" + day);
    }

    /// <summary>只记录客户端完成大小与摘要校验的安装包，版本号为目标版本。失败或取消不记。</summary>
    public void UpdateVerified(string targetVersion)
    {
        lock (_sync)
        {
            if (!Enabled || !ValidVersion(targetVersion)) return;
            try { Queue(new Entry(Guid.NewGuid(), targetVersion, "upgrade", "verified", Now, null)); }
            catch (Exception ex) when (StorageError(ex)) { }
        }
    }

    private void Queue(Entry entry)
    {
        var pending = _store.Pending();
        if (pending.Count >= MaxEntries)
        {
            foreach (var key in pending.OrderBy(x => Read(x)?.At ?? 0).Take(pending.Count - MaxEntries + 1))
                _store.Set(key, null);
        }
        _store.Set(Key(entry), JsonSerializer.Serialize(entry, Wire));
    }

    /// <summary>有限批次，无并行重发。网络错误和限流留给下次机会，不等待网络才允许退出。</summary>
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _sending, 1) != 0) return;
        try
        {
            CancellationToken consent;
            lock (_sync)
            {
                if (!Enabled) return;
                consent = _consent.Token;
            }
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, consent);
            foreach (var key in _store.Pending().Take(MaxEntries))
            {
                lifetime.Token.ThrowIfCancellationRequested();
                if (!Enabled) break;
                var entry = Read(key);
                if (entry is not null && !await SendAsync(entry, lifetime.Token).ConfigureAwait(false)) break;
                lock (_sync)
                {
                    if (lifetime.IsCancellationRequested) return;
                    _store.Set(key, null);
                }
            }
        }
        catch (Exception ex) when (StorageError(ex) || ex is HttpRequestException or OperationCanceledException
            or ObjectDisposedException) { }
        finally { Volatile.Write(ref _sending, 0); }
    }

    private async Task<bool> SendAsync(Entry entry, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Content = JsonContent.Create(entry, options: Wire);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        return response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.BadRequest;
    }

    private Entry? Read(string name)
    {
        var json = _store.Get(name);
        if (json is not { Length: > 0 and <= 512 }) return null;
        try
        {
            var value = JsonSerializer.Deserialize<Entry>(json, Wire);
            if (value is null || value.Attempt == Guid.Empty || !ValidVersion(value.Version)
                || !string.Equals(name, Key(value), StringComparison.OrdinalIgnoreCase)
                || value.At < Now - MaxAgeSeconds || value.At > Now + 300) return null;
            return IsKnown(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static bool IsKnown(Entry e) => e.Kind switch
    {
        "verified" => e.Channel == "upgrade" && e.Launch is null,
        "active" => e.Channel == "client" && ValidLaunch(e.Launch),
        "firstOpen" => InstallMode(e.Channel) && ValidLaunch(e.Launch),
        "setup" or "start" or "installed" or "failed" or "cancelled" => InstallMode(e.Channel) && e.Launch is null,
        _ => false,
    };

    private static bool ValidVersion(string? value) => value is { Length: >= 5 and <= 17 }
        && Version.TryParse(value, out var v) && v.Build >= 0 && v.Revision == -1 && v.ToString(3) == value
        && v.Major <= 999 && v.Minor <= 9999 && v.Build <= 99999;
    private static string Key(Entry entry) => $"{entry.Attempt:D}.{entry.Kind}";
    private static bool InstallMode(string mode) => mode is "new" or "upgrade" or "repair" or "reinstall" or "unknown";
    private static bool ValidLaunch(string? source) => source is "manual" or "setup" or "update" or "auto";
    private static bool StorageError(Exception e) =>
        e is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException or ArgumentException;

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _consent.Cancel();
            _consent.Dispose();
            _http.Dispose();
        }
    }
}
