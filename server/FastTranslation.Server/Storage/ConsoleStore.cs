using System.Globalization;
using FastTranslation.Server.Domain;
using Microsoft.Data.Sqlite;

namespace FastTranslation.Server.Storage;

internal sealed record ConsoleFilter(string Status, string? Method, PlanTier? Plan, string? Query,
    string? Email, int Limit, int Offset);

/// <summary>总计、筛选计数和当前页使用同一 SQLite 只读快照。只读取当前视图需要的明细。</summary>
internal sealed class ConsoleStore(SqliteCommand command, ConsoleFilter filter, long now)
{
    internal static object Read(ServerDatabase database, string view, ConsoleFilter filter)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var store = new ConsoleStore(command, filter, database.NowUnix);
        store.Bind();
        var result = view switch
        {
            "accounts" => store.Accounts(),
            "orders" => store.Orders(),
            "codes" => store.Codes(),
            _ => throw new ArgumentOutOfRangeException(nameof(view)),
        };
        transaction.Commit();
        return result;
    }

    private void Bind()
    {
        var current = DateTimeOffset.FromUnixTimeSeconds(now).ToOffset(AdminOverviewStore.BeijingOffset);
        var day = new DateTimeOffset(current.Date, current.Offset);
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$today", day.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$day", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$soon", now + 7 * 86_400L);
        command.Parameters.AddWithValue("$take", filter.Limit);
        command.Parameters.AddWithValue("$skip", filter.Offset);
        command.Parameters.AddWithValue("$query", filter.Query ?? "");
        command.Parameters.AddWithValue("$email", filter.Email ?? "");
        command.Parameters.AddWithValue("$status", filter.Status);
        command.Parameters.AddWithValue("$method", filter.Method ?? "");
        command.Parameters.AddWithValue("$plan", filter.Plan is { } plan ? (int)plan : -1);
    }

    private object Page(string source, string columns, string sort, object summary,
        Func<IReadOnlyList<object>> read)
    {
        // source、columns 和 sort 仅拼接本文件中的固定片段，搜索中的 % 和 _ 按普通文本匹配。
        if (filter.Email is not null) source += " AND u.email = $email COLLATE NOCASE";
        command.CommandText = $"SELECT COUNT(*) {source}";
        var total = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        command.CommandText = $"SELECT {columns} {source} ORDER BY {sort} LIMIT $take OFFSET $skip";
        return new { asOfUnix = now, filter.Limit, filter.Offset, total, summary, items = read() };
    }

    private object Accounts()
    {
        const string tier = AccountStore.EffectivePlanSql;
        const string expiring = $"({tier}) > 0 AND u.plan_expires_at <= $soon";
        command.CommandText = $"""
            SELECT COUNT(*), COUNT(*) FILTER (WHERE ({tier}) > 0), COUNT(*) FILTER (WHERE {expiring}),
                   COUNT(*) FILTER (WHERE u.disabled = 1)
            FROM users u
            """;
        using var reader = command.ExecuteReader();
        reader.Read();
        var counts = new
        {
            all = reader.GetInt32(0), member = reader.GetInt32(1), expire = reader.GetInt32(2), off = reader.GetInt32(3),
            quotas = Enum.GetValues<PlanTier>().ToDictionary(Plans.ToWire, Plans.MonthlyQuota),
        };
        reader.Close();

        var source = "FROM users u WHERE " + (filter.Status switch
        {
            "member" => $"({tier}) > 0",
            "expire" => expiring,
            "off" => "u.disabled = 1",
            _ => "1",
        });
        if (!string.IsNullOrEmpty(filter.Query)) source += " AND instr(lower(u.email), lower($query)) > 0";
        if (filter.Plan is not null) source += $" AND ({tier}) = $plan";
        return Page(source, """
            u.email, u.plan, u.plan_expires_at, u.disabled, u.created_at,
            COALESCE((SELECT MAX(d.last_seen_at) FROM devices d WHERE d.user_id=u.id), 0),
            u.quota_anchor_at, u.id
            """, "u.created_at DESC, u.email", counts, ReadAccounts);
    }

    private IReadOnlyList<object> ReadAccounts()
    {
        using var monthly = command.Connection!.CreateCommand();
        monthly.Transaction = command.Transaction;
        return AccountStore.ReadAccountRows(command, monthly, now).Select(row => new
        {
            row.Email, plan = Plans.ToWire(row.Plan),
            effectivePlan = Plans.ToWire(Entitlement.EffectiveTier(row.Plan, row.PlanExpiresAt, now)),
            row.PlanExpiresAt, row.Disabled, row.CreatedAt, row.LastSeenAt, row.MonthlyChars,
        }).ToArray();
    }

    private object Orders()
    {
        var source = "FROM orders o JOIN users u ON u.id=o.user_id WHERE 1";
        if (filter.Status != "all") source += " AND o.status=$status";
        if (filter.Method is not null) source += " AND o.payment_method=$method";
        if (!string.IsNullOrEmpty(filter.Query))
            source += """
                 AND (instr(lower(o.id), lower($query)) > 0 OR instr(lower(o.payment_ref), lower($query)) > 0
                   OR instr(lower(u.email), lower($query)) > 0
                   OR (length(replace($query,'-','')) > 0
                       AND instr(replace(lower(o.id),'-',''),replace(lower($query),'-','')) > 0))
                """;

        var sort = filter.Status switch
        {
            OrderStatus.PendingReview => "o.submitted_at ASC",
            OrderStatus.Fulfilled => "o.confirmed_at DESC",
            OrderStatus.Cancelled => "o.cancelled_at DESC",
            _ => "o.created_at DESC",
        };
        return Page(source, $"""
            o.id, u.email, o.plan, o.cycle, o.days, o.amount_cents, o.status, o.payment_method, o.payment_ref,
            o.created_at, o.submitted_at, o.confirmed_at, o.cancelled_at, o.cancel_reason, o.receipt_kind,
            {AccountStore.EffectivePlanSql}, u.plan_expires_at, u.disabled
            """, sort + ", o.id", OrderCounts(), ReadOrders);
    }

    private object OrderCounts()
    {
        // 当日金额查匿名日账，注销不会抹掉实收。订单笔数来自仍保留的订单。
        command.CommandText = """
            SELECT COUNT(*), COUNT(*) FILTER (WHERE status='pending_payment'),
                   COUNT(*) FILTER (WHERE status='pending_review'), COUNT(*) FILTER (WHERE status='fulfilled'),
                   COUNT(*) FILTER (WHERE status='cancelled'), MIN(submitted_at) FILTER (WHERE status='pending_review'),
                   COUNT(*) FILTER (WHERE status='fulfilled' AND confirmed_at BETWEEN $today AND $now),
                   COUNT(*) FILTER (WHERE status='fulfilled' AND confirmed_at BETWEEN $today AND $now AND receipt_kind='test'),
                   (SELECT CASE WHEN $day >= c.first_day AND COALESCE(r.unknown_count,0) = 0
                       THEN COALESCE(r.paid_cents,0) END
                    FROM order_receipt_coverage c LEFT JOIN order_receipt_daily r ON r.day=$day)
            FROM orders
            """;
        using var r = command.ExecuteReader();
        r.Read();
        return new
        {
            all = r.GetInt32(0), pendingPayment = r.GetInt32(1), pendingReview = r.GetInt32(2),
            fulfilled = r.GetInt32(3), cancelled = r.GetInt32(4), oldestSubmittedAt = Number(r, 5),
            todayFulfilled = r.GetInt32(6), todayTest = r.GetInt32(7), todayPaidCents = Number(r, 8),
        };
    }

    private IReadOnlyList<object> ReadOrders()
    {
        using var r = command.ExecuteReader();
        var rows = new List<object>();
        while (r.Read())
        {
            rows.Add(new
            {
                id = r.GetString(0), email = r.GetString(1), plan = Plans.ToWire((PlanTier)r.GetInt32(2)),
                cycle = r.GetString(3), days = r.GetInt32(4), amountCents = r.GetInt32(5), status = r.GetString(6),
                paymentMethod = r.GetString(7), paymentRef = r.GetString(8), createdAt = r.GetInt64(9),
                submittedAt = Number(r, 10), confirmedAt = Number(r, 11), cancelledAt = Number(r, 12),
                cancelReason = r.GetString(13), receipt = r.IsDBNull(14) ? null : r.GetString(14),
                effectivePlan = Plans.ToWire((PlanTier)r.GetInt32(15)), planExpiresAt = Number(r, 16),
                disabled = r.GetBoolean(17),
            });
        }
        return rows;
    }

    private object Codes()
    {
        command.CommandText = """
            SELECT COUNT(*), COUNT(*) FILTER (WHERE redeemed_at IS NULL AND revoked_at IS NULL),
                   COUNT(redeemed_at), COUNT(revoked_at),
                   COUNT(*) FILTER (WHERE redeemed_at BETWEEN $today AND $now)
            FROM redeem_codes
            """;
        using var r = command.ExecuteReader();
        r.Read();
        var counts = new
        {
            all = r.GetInt32(0), open = r.GetInt32(1), used = r.GetInt32(2), revoked = r.GetInt32(3),
            todayUsed = r.GetInt32(4),
        };
        r.Close();

        var source = "FROM redeem_codes r LEFT JOIN users u ON u.id=r.redeemed_by WHERE " + (filter.Status switch
        {
            "open" => "r.redeemed_at IS NULL AND r.revoked_at IS NULL",
            "used" => "r.redeemed_at IS NOT NULL",
            "revoked" => "r.revoked_at IS NOT NULL",
            _ => "1",
        });
        if (filter.Plan is not null) source += " AND r.plan=$plan";
        if (!string.IsNullOrEmpty(filter.Query))
            source += """
                 AND (instr(lower(r.note),lower($query)) > 0 OR instr(lower(u.email),lower($query)) > 0
                   OR instr(lower(r.code),lower($query)) > 0 OR (length(replace($query,'-','')) > 0
                       AND instr(replace(lower(r.code),'-',''),replace(lower($query),'-','')) > 0))
                """;
        return Page(source, "r.code,r.plan,r.days,r.note,r.created_at,u.email,r.redeemed_at,r.revoked_at",
            "r.created_at DESC, r.code", counts, ReadCodes);
    }

    private IReadOnlyList<object> ReadCodes()
    {
        using var r = command.ExecuteReader();
        var rows = new List<object>();
        while (r.Read())
        {
            rows.Add(new
            {
                code = r.GetString(0), plan = Plans.ToWire((PlanTier)r.GetInt32(1)), days = r.GetInt32(2),
                note = r.GetString(3), createdAt = r.GetInt64(4), redeemedEmail = r.IsDBNull(5) ? null : r.GetString(5),
                redeemedAt = Number(r, 6), revokedAt = Number(r, 7),
            });
        }
        return rows;
    }

    private static long? Number(SqliteDataReader r, int column) => r.IsDBNull(column) ? null : r.GetInt64(column);
}
