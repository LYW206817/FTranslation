using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FastTranslation.Server.Storage;

/// <summary>按北京自然日聚合。官网点击、匿名安装和账号各自统计，不能跨表关联身份。</summary>
internal static class GrowthReport
{
    private const int SecondsPerDay = 86_400;
    // deploy/ft-probe.sh 每 15 分钟使用专用账号访问网关。只在增长报表中过滤，计费流水不变。
    private const string ProbeAccounts =
        "SELECT user_id FROM devices WHERE fingerprint='ft-synthetic-probe' AND name='synthetic-probe'";
    private sealed record Activity(int Daily, int Weekly, int Monthly, int Period);
    private sealed record Usage(int Active, int First, int D1, int D7, int D30);
    private sealed record Signup(int Total, int Used, int Paid, int Unknown);
    private sealed record Web(int Visitors, int Downloaders, int Clicks);
    private sealed record Metric(string Day, string Channel, string Version, string Key, long Count);

    internal static object Read(ServerDatabase database, long now, DateOnly from, DateOnly to)
    {
        var today = DistributionStore.Day(now);
        using var connection = database.Open();
        using var tx = connection.BeginTransaction(deferred: true);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$start", Midnight(from));
        cmd.Parameters.AddWithValue("$end", Math.Min(Midnight(to.AddDays(1)), now + 1));
        cmd.Parameters.AddWithValue("$from", Key(from));
        cmd.Parameters.AddWithValue("$to", Key(to));
        cmd.Parameters.AddWithValue("$now", now);
        var activity = Active(cmd, to);
        var users = UsageByDay(cmd);
        var signup = SignupByDay(cmd);
        var website = WebsiteByDay(cmd);
        var entries = Metrics(cmd);
        var firstWeb = First(cmd, "SELECT MIN(day) FROM site_daily");
        var firstPaid = First(cmd, "SELECT first_day FROM order_receipt_coverage");
        var firstDistribution = First(cmd, "SELECT MIN(day) FROM distribution_daily WHERE channel<>'web'");
        var firstTicket = First(cmd, "SELECT MIN(day) FROM distribution_daily WHERE channel='web'");
        tx.Commit();

        var rows = Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(i =>
        {
            var day = from.AddDays(i);
            var name = Key(day);
            return Daily(day, today, firstPaid, users.GetValueOrDefault(name), signup.GetValueOrDefault(name),
                firstWeb.HasValue && day >= firstWeb.Value ? website.GetValueOrDefault(name) ?? new Web(0, 0, 0) : null);
        }).ToArray();
        return new { asOfUnix = now, today, from, to, firstWeb, firstDistribution, firstTicket, firstPaid,
            activity, days = rows, distribution = entries };
    }

    private static object Daily(DateOnly day, DateOnly today, DateOnly? firstPaid, Usage? u, Signup? s, Web? web)
    {
        var age = today.DayNumber - day.DayNumber;
        int? Mature(int? value, int offset) => age > offset ? value ?? 0 : null;
        var paidCovered = firstPaid.HasValue && day >= firstPaid.Value && (s?.Unknown ?? 0) == 0;
        return new
        {
            day, web, active = u?.Active ?? 0, firstUse = u?.First ?? 0,
            d1 = Mature(u?.D1, 1), d7 = Mature(u?.D7, 7), d30 = Mature(u?.D30, 30),
            registered = s?.Total ?? 0, used24h = Mature(s?.Used, 1),
            paid7d = paidCovered ? Mature(s?.Paid, 7) : null, paidCovered,
        };
    }

    private static Activity Active(SqliteCommand cmd, DateOnly end)
    {
        var midnight = Midnight(end);
        cmd.Parameters.AddWithValue("$last", midnight);
        cmd.Parameters.AddWithValue("$week", midnight - 6 * SecondsPerDay);
        cmd.Parameters.AddWithValue("$month", midnight - 29 * SecondsPerDay);
        cmd.CommandText = $"""
            SELECT COUNT(DISTINCT user_id) FILTER (WHERE created_at>=$last),
                   COUNT(DISTINCT user_id) FILTER (WHERE created_at>=$week),
                   COUNT(DISTINCT user_id) FILTER (WHERE created_at>=$month),
                   COUNT(DISTINCT user_id) FILTER (WHERE created_at>=$start)
            FROM usage_events WHERE created_at>=MIN($start,$month) AND created_at<$end
              AND user_id NOT IN ({ProbeAccounts})
            """;
        using var r = cmd.ExecuteReader();
        r.Read();
        return new(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3));
    }

    private static Dictionary<string, Usage> UsageByDay(SqliteCommand cmd)
    {
        // 按时间索引裁剪，再查单个账号的历史。回访可以落在所选首用范围之外。
        cmd.CommandText = $"""
            WITH cohort AS MATERIALIZED (
              SELECT user_id, ((created_at + 28800) / 86400) * 86400 - 28800 AS base
              FROM usage_events WHERE created_at>=$start AND created_at<$end
                AND user_id NOT IN ({ProbeAccounts})
              GROUP BY user_id,base
            ), classified AS MATERIALIZED (
              SELECT *, NOT EXISTS (SELECT 1 FROM usage_events u
                WHERE u.user_id=c.user_id AND u.created_at<c.base) AS first
              FROM cohort c
            )
            SELECT date(base+28800,'unixepoch'), COUNT(*), SUM(first),
              SUM(CASE WHEN first THEN EXISTS (SELECT 1 FROM usage_events u WHERE u.user_id=c.user_id
                AND u.created_at>=base+86400 AND u.created_at<base+172800 AND u.created_at<=$now) ELSE 0 END),
              SUM(CASE WHEN first THEN EXISTS (SELECT 1 FROM usage_events u WHERE u.user_id=c.user_id
                AND u.created_at>=base+604800 AND u.created_at<base+691200 AND u.created_at<=$now) ELSE 0 END),
              SUM(CASE WHEN first THEN EXISTS (SELECT 1 FROM usage_events u WHERE u.user_id=c.user_id
                AND u.created_at>=base+2592000 AND u.created_at<base+2678400 AND u.created_at<=$now) ELSE 0 END)
            FROM classified c GROUP BY base
            """;
        var rows = new Dictionary<string, Usage>(StringComparer.Ordinal);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add(r.GetString(0), new(r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5)));
        return rows;
    }

    private static Dictionary<string, Signup> SignupByDay(SqliteCommand cmd)
    {
        cmd.CommandText = $"""
            WITH cohort AS (
              SELECT u.id, date(u.created_at+28800,'unixepoch') AS day,
                EXISTS (SELECT 1 FROM usage_events x WHERE x.user_id=u.id
                  AND x.created_at>=u.created_at AND x.created_at<u.created_at+86400 AND x.created_at<=$now) AS used,
                MAX(o.receipt_kind='paid' AND o.amount_cents>0) AS paid,
                MAX(o.id IS NOT NULL AND o.receipt_kind IS NULL) AS unknown
              FROM users u LEFT JOIN orders o INDEXED BY ix_orders_user_time ON o.user_id=u.id
                AND o.status='fulfilled' AND o.confirmed_at>=u.created_at AND o.confirmed_at<u.created_at+604800
                AND o.confirmed_at<=$now
              WHERE u.created_at>=$start AND u.created_at<$end AND u.id NOT IN ({ProbeAccounts}) GROUP BY u.id
            )
            SELECT day, COUNT(*), COUNT(*) FILTER(WHERE used), COUNT(*) FILTER(WHERE paid),
                COUNT(*) FILTER(WHERE unknown) FROM cohort GROUP BY day
            """;
        var rows = new Dictionary<string, Signup>(StringComparer.Ordinal);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add(r.GetString(0), new(r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4)));
        return rows;
    }

    private static Dictionary<string, Web> WebsiteByDay(SqliteCommand cmd)
    {
        cmd.CommandText = """
            SELECT day, SUM(visitors), SUM(downloaders), SUM(downloads)
            FROM site_daily WHERE day BETWEEN $from AND $to GROUP BY day
            """;
        var rows = new Dictionary<string, Web>(StringComparer.Ordinal);
        using var r = cmd.ExecuteReader();
        while (r.Read()) rows.Add(r.GetString(0), new(r.GetInt32(1), r.GetInt32(2), r.GetInt32(3)));
        return rows;
    }

    private static List<Metric> Metrics(SqliteCommand cmd)
    {
        cmd.CommandText = """
            SELECT day,channel,version,metric,amount FROM distribution_daily
            WHERE day BETWEEN $from AND $to ORDER BY day,channel,version,metric
            """;
        var rows = new List<Metric>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4)));
        return rows;
    }

    private static DateOnly? First(SqliteCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() is string text ? DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
    }

    private static long Midnight(DateOnly day) =>
        new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), AdminOverviewStore.BeijingOffset).ToUnixTimeSeconds();
    private static string Key(DateOnly day) => day.ToString("O", CultureInfo.InvariantCulture);
}
