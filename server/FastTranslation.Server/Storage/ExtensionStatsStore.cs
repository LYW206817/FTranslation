using System.Globalization;
using FastTranslation.Server.Api;
using Microsoft.Data.Sqlite;

namespace FastTranslation.Server.Storage;

/// <summary>按扩展登录链归因。只有功能使用情况依赖主动上报，登录、拒绝、扣量来自服务端。</summary>
internal static class ExtensionStatsStore
{
    internal const string ClientKind = "browser-extension";

    private sealed record DayMetrics(DateOnly Day, long? Registrations = null, long? Logins = null,
        long? ActiveUsers = null, long? FirstUsers = null, long? Events = null, long? Successes = null,
        long? BilledRequests = null, long? BilledChars = null, long? QuotaRefusals = null);

    private sealed record Breakdown(string Name, long Events, long Successes, double AvgDurationMs, long Users);

    // 登录与用户会话同事务，拒绝与额度判定同事务。按天累计，避免额外保存每次操作的精确时间。
    internal static void RecordLogin(SqliteCommand command, Guid userId, long now, bool registered)
    {
        BindAccountDay(command, userId, now);
        command.CommandText = """
            INSERT INTO extension_account_daily(user_id, day, registrations, logins)
            VALUES ($user, $day, $registered, 1)
            ON CONFLICT(user_id, day) DO UPDATE SET logins = logins + 1,
                registrations = registrations + excluded.registrations
            """;
        command.Parameters.AddWithValue("$registered", registered);
        command.ExecuteNonQuery();
    }

    internal static void RecordRefusal(SqliteCommand command, Guid userId, long now)
    {
        BindAccountDay(command, userId, now);
        command.CommandText = """
            INSERT INTO extension_account_daily(user_id, day, quota_refusals) VALUES ($user, $day, 1)
            ON CONFLICT(user_id, day) DO UPDATE SET quota_refusals = quota_refusals + 1
            """;
        command.ExecuteNonQuery();
    }

    private static void BindAccountDay(SqliteCommand command, Guid userId, long now)
    {
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$user", userId.ToString("D"));
        command.Parameters.AddWithValue("$day", DistributionStore.Day(now).ToString("O", CultureInfo.InvariantCulture));
    }

    internal static void RecordEvent(ServerDatabase database, Guid userId, Guid sessionId, ExtensionEvent data)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        var now = database.NowUnix;
        BindAccountDay(command, userId, now);
        // 读请求体期间可以发生登出、禁用、注销，写入时复核。相同账号重报只接受第一次结果。
        command.CommandText = """
            INSERT INTO extension_events(user_id, event_id, day, feature, provider, version, succeeded, duration_ms)
            SELECT $user, $id, $day, $feature, $provider, $version, $success, $duration
            FROM refresh_tokens r JOIN users u ON u.id = r.user_id JOIN devices d ON d.id = r.device_id
            WHERE r.session_id = $session AND r.user_id = $user AND r.client_kind = $kind
              AND r.revoked_at IS NULL AND r.expires_at > $now AND u.disabled = 0 AND d.deleted_at IS NULL
            ON CONFLICT(user_id, event_id) DO NOTHING
            """;
        command.Parameters.AddWithValue("$id", data.EventId.ToByteArray());
        command.Parameters.AddWithValue("$feature", data.Feature);
        command.Parameters.AddWithValue("$provider", data.Provider);
        command.Parameters.AddWithValue("$version", data.Version);
        command.Parameters.AddWithValue("$success", data.Result == "success");
        command.Parameters.AddWithValue("$duration", data.DurationMs);
        command.Parameters.AddWithValue("$session", sessionId.ToString("D"));
        command.Parameters.AddWithValue("$kind", ClientKind);
        command.Parameters.AddWithValue("$now", now);
        command.ExecuteNonQuery();
    }

    internal static object Read(ServerDatabase database, SessionPresence presence, int days)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var now = database.NowUnix;
        var today = DistributionStore.Day(now);
        var start = today.AddDays(1 - days);
        var live = presence.Read(command, now, ClientKind);
        command.Parameters.Clear();
        command.CommandText = "SELECT started_at FROM extension_coverage WHERE id = 1";
        var coverageStart = (long)command.ExecuteScalar()!;
        var midnight = new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), AdminOverviewStore.BeijingOffset);
        command.Parameters.AddWithValue("$start", midnight.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$kind", ClientKind);
        command.Parameters.AddWithValue("$from", start.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$to", today.ToString("O", CultureInfo.InvariantCulture));
        var daily = ReadDaily(command, DistributionStore.Day(coverageStart));
        var totals = ReadTotals(command, daily);
        var features = ReadGroups(command, "feature");
        var providers = ReadGroups(command, "provider");
        var versions = ReadGroups(command, "version");
        transaction.Commit();
        return new
        {
            asOfUnix = now, coverageStartUnix = coverageStart, days, live.OnlineUsers, totals, daily,
            features = features.Select(row => new { feature = row.Name, row.Events, row.Successes, row.AvgDurationMs, row.Users }),
            providers = providers.Select(row => new { provider = row.Name, row.Events, row.Successes, row.AvgDurationMs, row.Users }),
            versions = versions.Select(row => new { version = row.Name, row.Events, row.Successes, row.AvgDurationMs, row.Users }),
        };
    }

    private static object ReadTotals(SqliteCommand command, List<DayMetrics> daily)
    {
        // 跨日回访只算一个区间活跃账号。每个账号的首次成功只能落在一个北京日。
        command.CommandText = """
            SELECT COUNT(DISTINCT user_id) FROM extension_events WHERE day BETWEEN $from AND $to AND succeeded = 1
            """;
        return new
        {
            registrations = daily.Sum(row => row.Registrations),
            logins = daily.Sum(row => row.Logins),
            activeUsers = (long)command.ExecuteScalar()!,
            firstUsers = daily.Sum(row => row.FirstUsers),
            events = daily.Sum(row => row.Events),
            successes = daily.Sum(row => row.Successes),
            billedRequests = daily.Sum(row => row.BilledRequests),
            billedChars = daily.Sum(row => row.BilledChars),
            quotaRefusals = daily.Sum(row => row.QuotaRefusals),
        };
    }

    private static List<DayMetrics> ReadDaily(SqliteCommand command, DateOnly coverage)
    {
        command.CommandText = DailySql;
        using var reader = command.ExecuteReader();
        var rows = new List<DayMetrics>();
        while (reader.Read())
        {
            var day = DateOnly.ParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture);
            rows.Add(day < coverage ? new DayMetrics(day) : new DayMetrics(day,
                reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4),
                reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9)));
        }
        return rows;
    }

    // 先按人和日期合并，再查整个历史是否有更早的成功。先失败后成功仍属于当日首次成功。
    private const string DailySql = """
        WITH RECURSIVE calendar(day) AS (
            SELECT $from UNION ALL SELECT date(day, '+1 day') FROM calendar WHERE day < $to
        ), accounts AS (
            SELECT day, SUM(registrations) registrations, SUM(logins) logins, SUM(quota_refusals) refusals
            FROM extension_account_daily WHERE day BETWEEN $from AND $to GROUP BY day
        ), per_user AS (
            SELECT day, user_id, COUNT(*) events, SUM(succeeded) successes
            FROM extension_events WHERE day BETWEEN $from AND $to GROUP BY day, user_id
        ), activity AS (
            SELECT day, COUNT(*) FILTER(WHERE successes > 0) active,
                COUNT(*) FILTER(WHERE successes > 0 AND NOT EXISTS (
                    SELECT 1 FROM extension_events prior WHERE prior.user_id = p.user_id
                    AND prior.day < p.day AND prior.succeeded = 1)) first_users,
                SUM(events) events, SUM(successes) successes
            FROM per_user p GROUP BY day
        ), billed AS (
            SELECT date(created_at, 'unixepoch', '+8 hours') day, COUNT(*) requests, SUM(chars) chars
            FROM usage_events WHERE client_kind = $kind AND created_at BETWEEN $start AND $now GROUP BY day
        )
        SELECT day, COALESCE(registrations, 0), COALESCE(logins, 0), COALESCE(active, 0),
            COALESCE(first_users, 0), COALESCE(events, 0), COALESCE(successes, 0),
            COALESCE(requests, 0), COALESCE(chars, 0), COALESCE(refusals, 0)
        FROM calendar LEFT JOIN accounts USING(day) LEFT JOIN activity USING(day) LEFT JOIN billed USING(day)
        ORDER BY day
        """;

    private static List<Breakdown> ReadGroups(SqliteCommand command, string dimension)
    {
        command.CommandText = """
            SELECT CASE $dimension WHEN 'feature' THEN feature WHEN 'provider' THEN provider ELSE version END AS name,
                COUNT(*), SUM(succeeded), AVG(duration_ms), COUNT(DISTINCT user_id)
            FROM extension_events WHERE day BETWEEN $from AND $to GROUP BY name ORDER BY COUNT(*) DESC, name
            """;
        command.Parameters.AddWithValue("$dimension", dimension);
        using var reader = command.ExecuteReader();
        var rows = new List<Breakdown>();
        while (reader.Read())
            rows.Add(new(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetDouble(3), reader.GetInt64(4)));
        command.Parameters.RemoveAt("$dimension");
        return rows;
    }
}
