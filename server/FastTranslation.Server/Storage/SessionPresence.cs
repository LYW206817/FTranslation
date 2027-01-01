using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FastTranslation.Server.Storage;

internal sealed record PresenceSnapshot(long AsOfUnix, int OnlineUsers, int Active5m);

/// <summary>单进程心跳窗口，只记通过认证的会话及其最近接收秒。见管理台指标清单 §六。</summary>
internal sealed class SessionPresence : IDisposable
{
    private const int OnlineSeconds = 120;
    private const int ActivitySeconds = 300;
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<Guid, long> _lastSeen = new();
    private readonly ServerDatabase _database;
    private readonly Timer _sweep;

    public SessionPresence(ServerDatabase database)
    {
        _database = database;
        // 没有运营员打开管理页也要回收离线会话；是否在线按查询秒判定，不依赖清理时机。
        _sweep = new Timer(_ => Sweep(), null, SweepInterval, SweepInterval);
    }

    internal void Record(Guid sessionId) => _lastSeen[sessionId] = _database.NowUnix;

    internal PresenceSnapshot Read()
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        return Read(command, _database.NowUnix);
    }

    internal PresenceSnapshot Read(SqliteCommand command, long now, string? clientKind = null)
    {
        var sessions = _lastSeen.Where(pair => pair.Value > now - OnlineSeconds && pair.Value <= now)
            .Select(pair => pair.Key);
        // v222：登录续签保留同一会话，登出、移除设备或禁用可在两次心跳之间发生。
        // 一次按活跃会话索引复核再按人去重，既不挨个查库，也不把登录或心跳算成网关使用。
        command.Parameters.Clear();
        command.CommandText = """
            SELECT COUNT(DISTINCT r.user_id),
                   (SELECT COUNT(DISTINCT user_id) FROM usage_events WHERE created_at > $recent AND created_at <= $now
                       AND ($kind IS NULL OR client_kind = $kind))
            FROM json_each($sessions) s
            CROSS JOIN refresh_tokens r ON r.session_id = s.value
            JOIN users u ON u.id = r.user_id
            JOIN devices d ON d.id = r.device_id
            WHERE r.revoked_at IS NULL AND r.expires_at > $now AND u.disabled = 0 AND d.deleted_at IS NULL
                AND ($kind IS NULL OR r.client_kind = $kind)
            """;
        command.Parameters.AddWithValue("$kind", (object?)clientKind ?? DBNull.Value);
        command.Parameters.AddWithValue("$sessions", JsonSerializer.Serialize(sessions));
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$recent", now - ActivitySeconds);
        using var reader = command.ExecuteReader();
        reader.Read();
        return new(now, reader.GetInt32(0), reader.GetInt32(1));
    }

    private void Sweep()
    {
        var cutoff = _database.NowUnix - OnlineSeconds;
        foreach (var entry in _lastSeen)
        {
            // 同时比较时间戳，避免清理线程误删刚续上的心跳。
            if (entry.Value <= cutoff) _lastSeen.TryRemove(entry);
        }
    }

    public void Dispose() => _sweep.Dispose();
}
