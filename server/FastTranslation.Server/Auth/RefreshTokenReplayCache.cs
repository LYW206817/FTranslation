using FastTranslation.Server.Api;
using FastTranslation.Server.Storage;

namespace FastTranslation.Server.Auth;

/// <summary>
/// 刷新令牌短时幂等缓存：轮换刚完成后在宽限窗口内重放同一旧令牌时返回同一组结果，
/// 避免「服务端已作废旧令牌但响应在更新退出/网络切换中丢失」导致客户端下次刷新收到 401 而清掉登录态。
/// 命中时实时查会话是否仍活跃，因此退出当前设备、改密、禁用账号等都会立刻使缓存失效。
/// </summary>
public sealed class RefreshTokenReplayCache
{
    private const int MaxEntries = 10_000;

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ServerDatabase _database;
    private readonly ServerOptions _options;

    private sealed record Entry(AuthResponse Response, long ExpiresAtUnix, Guid UserId, Guid SessionId);

    public RefreshTokenReplayCache(ServerDatabase database, ServerOptions options)
    {
        _database = database;
        _options = options;
    }

    public AuthResponse? Run(
        string tokenHash,
        AccountStore store,
        Func<(AuthResponse Response, Guid UserId, Guid SessionId)?> rotate)
    {
        var window = _options.RefreshTokenReuseIntervalSeconds;
        if (window <= 0) return rotate()?.Response;

        lock (_gate)
        {
            if (_entries.TryGetValue(tokenHash, out var cached))
            {
                if (cached.ExpiresAtUnix > _database.NowUnix
                    && store.FindSessionDevice(cached.UserId, cached.SessionId) is not null)
                {
                    return cached.Response;
                }
                _entries.Remove(tokenHash);
            }

            var fresh = rotate();
            if (fresh is not { } grant) return null;

            if (_entries.Count >= MaxEntries) PruneExpired();
            _entries[tokenHash] = new Entry(grant.Response, _database.NowUnix + window, grant.UserId, grant.SessionId);
            return grant.Response;
        }
    }

    private void PruneExpired()
    {
        var now = _database.NowUnix;
        foreach (var pair in _entries)
        {
            if (pair.Value.ExpiresAtUnix <= now) _entries.Remove(pair.Key);
        }
    }
}
