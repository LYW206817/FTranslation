using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FastTranslation.Server.Storage;

internal sealed record OverviewDay(string Day, int NewUsers, int ActiveUsers, long? PaidCents, string? Reason);
internal sealed record SignupCohort(DateOnly From, DateOnly To, int Registered, int? Converted, string? Reason);
internal sealed record PlanCounts(int Free, int Light, int Standard, int Max);
internal sealed record OrderSummary(long? OldestSubmittedAt, long? TodayPaidCents, int TodayPaidOrders, int PeriodPaidOrders);
internal sealed record OverviewSnapshot(long AsOfUnix, DateOnly Today, int TodayNew, int OnlineUsers, int Active5m,
    int Active30d, int PendingReview, int TotalUsers, PlanCounts Plans, DateOnly FirstReceiptDay,
    SignupCohort Cohort, IReadOnlyList<OverviewDay> Days, OrderSummary Orders);

/// <summary>运营指标只读同一快照，个人流水不出数据库。口径见 2026-12-17-admin-metrics.md。</summary>
internal static class AdminOverviewStore
{
    internal static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);
    private const int ObservationDays = 7;
    private const int CohortDays = 7;

    private static long Midnight(DateOnly day) =>
        new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), BeijingOffset).ToUnixTimeSeconds();

    internal static OverviewSnapshot Read(ServerDatabase database, SessionPresence presence, long now,
        DateOnly today, DateOnly from, DateOnly to)
    {
        using var connection = database.Open();
        // 分布、队列和趋势不能在不同的注销/确认事务两侧取数；只读无需抢占写锁。
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var live = presence.Read(command, now);
        command.Parameters.Clear();
        command.CommandText = $"""
            WITH accounts AS (SELECT {AccountStore.EffectivePlanSql} AS tier, u.created_at FROM users u)
            SELECT COUNT(*), COUNT(*) FILTER (WHERE tier=0), COUNT(*) FILTER (WHERE tier=1),
                   COUNT(*) FILTER (WHERE tier=2), COUNT(*) FILTER (WHERE tier=3),
                   COUNT(*) FILTER (WHERE created_at BETWEEN $today AND $now),
                   (SELECT COUNT(DISTINCT user_id) FROM usage_events WHERE created_at BETWEEN $month AND $now),
                   (SELECT COUNT(*) FROM orders WHERE status='pending_review'),
                   (SELECT first_day FROM order_receipt_coverage)
            FROM accounts
            """;
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$today", Midnight(today));
        command.Parameters.AddWithValue("$month", now - (long)TimeSpan.FromDays(30).TotalSeconds);
        using var reader = command.ExecuteReader();
        reader.Read();
        var total = reader.GetInt32(0);
        var plans = new PlanCounts(reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4));
        var added = reader.GetInt32(5);
        var monthly = reader.GetInt32(6);
        var pending = reader.GetInt32(7);
        var first = DateOnly.ParseExact(reader.GetString(8), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        reader.Close();
        var cohort = ReadCohort(command, today, first);
        var days = ReadDays(command, from, to, first, now);
        var orders = ReadOrderSummary(command, today, from, to, now);
        transaction.Commit();
        return new(now, today, added, live.OnlineUsers, live.Active5m, monthly, pending, total, plans, first, cohort, days, orders);
    }

    // 金额以匿名日账为准。只有留存的已确认订单可以计入明细笔数。
    private static OrderSummary ReadOrderSummary(SqliteCommand command, DateOnly today, DateOnly from, DateOnly to, long now)
    {
        command.Parameters.Clear();
        command.CommandText = """
            SELECT (SELECT MIN(submitted_at) FROM orders WHERE status='pending_review'),
                   (SELECT CASE WHEN $day >= c.first_day AND COALESCE(r.unknown_count,0)=0
                       THEN COALESCE(r.paid_cents,0) END
                    FROM order_receipt_coverage c LEFT JOIN order_receipt_daily r ON r.day=$day),
                   COUNT(*) FILTER (WHERE confirmed_at BETWEEN $today AND $now),
                   COUNT(*) FILTER (WHERE confirmed_at >= $start AND confirmed_at < $end)
            FROM orders WHERE status='fulfilled' AND receipt_kind='paid' AND amount_cents > 0
            """;
        command.Parameters.AddWithValue("$day", today.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$today", Midnight(today));
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$start", Midnight(from));
        command.Parameters.AddWithValue("$end", Math.Min(now + 1, Midnight(to.AddDays(1))));
        using var reader = command.ExecuteReader();
        reader.Read();
        return new(reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1),
            reader.GetInt32(2), reader.GetInt32(3));
    }

    private static SignupCohort ReadCohort(SqliteCommand command, DateOnly today, DateOnly first)
    {
        // 截至今天零点整批均满 168 小时；每人只需判断窗内是否曾实付，续费不能重复计入。
        var end = today.AddDays(-ObservationDays);
        var start = end.AddDays(-CohortDays);
        command.Parameters.Clear();
        // v221：未做 ANALYZE 的库会按 status 对每人重扫全部已开通订单，按用户索引只读本人的订单。
        command.CommandText = """
            WITH registrations AS (
                SELECT u.id, MAX(o.receipt_kind='paid' AND o.amount_cents>0) AS paid,
                       MAX(o.id IS NOT NULL AND o.receipt_kind IS NULL) AS unknown
                FROM users u LEFT JOIN orders o INDEXED BY ix_orders_user_time
                  ON o.user_id=u.id AND o.status='fulfilled'
                 AND o.confirmed_at>=u.created_at AND o.confirmed_at<u.created_at+$duration
                WHERE u.created_at >= $start AND u.created_at < $end
                GROUP BY u.id
            )
            SELECT COUNT(*), COUNT(*) FILTER (WHERE paid), COUNT(*) FILTER (WHERE unknown)
            FROM registrations
            """;
        command.Parameters.AddWithValue("$start", Midnight(start));
        command.Parameters.AddWithValue("$end", Midnight(end));
        command.Parameters.AddWithValue("$duration", (long)TimeSpan.FromDays(ObservationDays).TotalSeconds);
        using var reader = command.ExecuteReader();
        reader.Read();
        var registered = reader.GetInt32(0);
        var reason = start < first ? "before_coverage" : reader.GetInt32(2) > 0 ? "unclassified"
            : registered == 0 ? "empty" : null;
        return new(start, end.AddDays(-1), registered, reason is null ? reader.GetInt32(1) : null, reason);
    }

    private static List<OverviewDay> ReadDays(SqliteCommand command, DateOnly from, DateOnly to, DateOnly first, long now)
    {
        // 时间索引先裁剪 Unix 秒，再做北京日分组。日历补齐无注册/使用的日子，不能把未覆盖的收款补零。
        command.Parameters.Clear();
        command.CommandText = """
            WITH RECURSIVE calendar(day) AS (
                SELECT $from UNION ALL SELECT date(day,'+1 day') FROM calendar WHERE day < $to
            ), signups AS (
                SELECT date(created_at,'unixepoch','+8 hours') day, COUNT(*) n
                FROM users WHERE created_at >= $start AND created_at < $end GROUP BY day
            ), active AS (
                SELECT date(created_at,'unixepoch','+8 hours') day, COUNT(DISTINCT user_id) n
                FROM usage_events WHERE created_at >= $start AND created_at < $end GROUP BY day
            )
            SELECT c.day, COALESCE(s.n,0), COALESCE(a.n,0), COALESCE(r.paid_cents,0),
                   CASE WHEN c.day < $first THEN 'before_coverage'
                        WHEN r.unknown_count > 0 THEN 'unclassified' END
            FROM calendar c
            LEFT JOIN signups s ON s.day=c.day
            LEFT JOIN active a ON a.day=c.day
            LEFT JOIN order_receipt_daily r ON r.day=c.day
            ORDER BY c.day
            """;
        command.Parameters.AddWithValue("$from", from.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$to", to.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$first", first.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$start", Midnight(from));
        command.Parameters.AddWithValue("$end", Math.Min(now + 1, Midnight(to.AddDays(1))));
        using var reader = command.ExecuteReader();
        var days = new List<OverviewDay>();
        while (reader.Read())
        {
            var reason = reader.IsDBNull(4) ? null : reader.GetString(4);
            days.Add(new(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2),
                reason is null ? reader.GetInt64(3) : null, reason));
        }
        return days;
    }
}
