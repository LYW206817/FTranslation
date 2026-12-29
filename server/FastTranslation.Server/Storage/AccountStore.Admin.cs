using System.Globalization;
using FastTranslation.Server.Domain;
using Microsoft.Data.Sqlite;

namespace FastTranslation.Server.Storage;

/// <summary>管理端账号列表的一行。Plan 是存储值；过期折算在端点层做。</summary>
public sealed record AdminAccountRow(
    string Email,
    PlanTier Plan,
    long? PlanExpiresAt,
    bool Disabled,
    long CreatedAt,
    long LastSeenAt,
    int MonthlyChars);

public sealed partial class AccountStore
{
    // v221: 概览和分页须在聚合前按 Entitlement.EffectiveTier 折算；NULL 表示无到期时间，到期当秒即归免费。
    internal const string EffectivePlanSql = "CASE WHEN u.plan_expires_at <= $now THEN 0 ELSE u.plan END";

    /// <summary>管理指标：总量加按套餐的分布（设计 §5 运营视图）。</summary>
    public (int Total, int Free, int Light, int Standard, int Max, int ActiveLast30Days) ReadAccountMetrics()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                COUNT(*),
                COALESCE(SUM(plan = 0), 0),
                COALESCE(SUM(plan = 1), 0),
                COALESCE(SUM(plan = 2), 0),
                COALESCE(SUM(plan = 3), 0)
            FROM users WHERE disabled = 0
            """;
        using var reader = command.ExecuteReader();
        reader.Read();
        var total = reader.GetInt32(0);
        var free = reader.GetInt32(1);
        var light = reader.GetInt32(2);
        var standard = reader.GetInt32(3);
        var max = reader.GetInt32(4);
        reader.Close();

        using var activeCommand = connection.CreateCommand();
        activeCommand.CommandText = "SELECT COUNT(DISTINCT user_id) FROM usage_events WHERE created_at >= $since";
        activeCommand.Parameters.AddWithValue("$since", database.NowUnix - (30 * 86_400));
        var active = Convert.ToInt32(activeCommand.ExecuteScalar(), CultureInfo.InvariantCulture);

        return (total, free, light, standard, max, active);
    }

    /// <summary>管理端从 UTC 日起点聚合匿名用量，成本以微元为单位。</summary>
    public (long Requests, long Chars, long TokensIn, long TokensOut, long CostMicros) ReadUsageTotals(long fromUnix)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(SUM(requests), 0), COALESCE(SUM(chars), 0), COALESCE(SUM(tokens_in), 0),
                   COALESCE(SUM(tokens_out), 0), COALESCE(SUM(cost_micros), 0)
            FROM gateway_daily_costs WHERE day >= $from
            """;
        command.Parameters.AddWithValue("$from", fromUnix);
        using var reader = command.ExecuteReader();
        reader.Read();
        return (
            Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
            Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
            Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture),
            Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture),
            Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture));
    }

    /// <summary>分来源汇总指定 UTC 日起的匿名日账。</summary>
    public IReadOnlyList<(string Source, long Requests, long Chars, long CostMicros)> ReadUsageBySource(long fromUnix)
        => ReadGroupedUsage(fromUnix, """
            SELECT source, SUM(requests), SUM(chars), SUM(cost_micros)
            FROM gateway_daily_costs WHERE day >= $from
            GROUP BY source ORDER BY source
            """);

    /// <summary>按 UTC 日汇总所有来源的匿名日账。</summary>
    public IReadOnlyList<(string Day, long Requests, long Chars, long CostMicros)> ReadUsageByDay(long fromUnix)
        => ReadGroupedUsage(fromUnix, """
            SELECT strftime('%Y-%m-%d', day, 'unixepoch'), SUM(requests), SUM(chars), SUM(cost_micros)
            FROM gateway_daily_costs WHERE day >= $from
            GROUP BY day ORDER BY day
            """);

    /// <summary>
    /// 管理端账号分页。query 只做邮箱前缀匹配，<c>%</c>/<c>_</c> 会被转义，
    /// 避免一个 <c>%</c> 变成全表扫描的「查所有」。
    /// </summary>
    public (IReadOnlyList<AdminAccountRow> Items, int Total) ReadAccountPage(
        string? query,
        PlanTier? plan,
        PlanTier? effectivePlan,
        int limit,
        int offset,
        long now)
    {
        // 分页期间可能有人改套餐或注册；延迟事务让总数、明细与周期用量读同一快照，不抢写锁。
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var where = BuildAccountFilter(command, query, plan, effectivePlan, now);
        command.CommandText = $"SELECT COUNT(*) FROM users u {where}";
        var total = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);

        command.CommandText = $"""
            SELECT u.email, u.plan, u.plan_expires_at, u.disabled, u.created_at,
                   COALESCE((SELECT MAX(d.last_seen_at) FROM devices d WHERE d.user_id = u.id), 0),
                   u.quota_anchor_at, u.id
            FROM users u
            {where}
            ORDER BY u.created_at DESC, u.email ASC
            LIMIT $limit OFFSET $offset
            """;
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);

        using var monthly = connection.CreateCommand();
        monthly.Transaction = transaction;
        var rows = ReadAccountRows(command, monthly, now);
        transaction.Commit();
        return (rows, total);
    }

    private IReadOnlyList<(string Key, long Requests, long Chars, long CostMicros)> ReadGroupedUsage(long fromUnix, string query)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = query;
        command.Parameters.AddWithValue("$from", fromUnix);
        using var reader = command.ExecuteReader();
        var rows = new List<(string Key, long Requests, long Chars, long CostMicros)>();
        while (reader.Read())
        {
            rows.Add((
                reader.GetString(0),
                Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture),
                Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture)));
        }

        return rows;
    }

    private static string BuildAccountFilter(
        SqliteCommand command, string? query, PlanTier? plan, PlanTier? effectivePlan, long now)
    {
        var filters = new List<string>();
        if (!string.IsNullOrWhiteSpace(query))
        {
            filters.Add("u.email LIKE $prefix ESCAPE '\\'");
            command.Parameters.AddWithValue("$prefix", EscapeLike(query.Trim()) + "%");
        }
        if (plan is { } stored)
        {
            filters.Add("u.plan = $plan");
            command.Parameters.AddWithValue("$plan", (int)stored);
        }
        if (effectivePlan is { } effective)
        {
            filters.Add($"{EffectivePlanSql} = $effective");
            command.Parameters.AddWithValue("$effective", (int)effective);
            command.Parameters.AddWithValue("$now", now);
        }
        return filters.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", filters);
    }

    internal static List<AdminAccountRow> ReadAccountRows(SqliteCommand accounts, SqliteCommand monthly, long now)
    {
        // 每个账号的月末夹取规则由 QuotaCycle 统一处理。两条只读命令共用分页快照，
        // 每行按自己的锚点取用量，直接生成完整记录，不暂存整页再复制。
        monthly.CommandText = MonthlyCharsSql;
        var userId = monthly.Parameters.Add("$userId", SqliteType.Text);
        var month = monthly.Parameters.Add("$month", SqliteType.Text);
        var rows = new List<AdminAccountRow>();
        using var reader = accounts.ExecuteReader();
        while (reader.Read())
        {
            userId.Value = reader.GetString(7);
            month.Value = QuotaCycle.Key(reader.GetInt64(6), now);
            rows.Add(new AdminAccountRow(
                reader.GetString(0),
                (PlanTier)reader.GetInt32(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2),
                reader.GetInt32(3) != 0,
                reader.GetInt64(4),
                reader.GetInt64(5),
                ReadChars(monthly)));
        }

        return rows;
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
