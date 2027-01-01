using System.Globalization;
using FastTranslation.Server.Domain;
using Microsoft.Data.Sqlite;

namespace FastTranslation.Server.Storage;

/// <summary><paramref name="PeriodStart"/> 是当前个人额度周期的起点日期（yyyy-MM-dd，UTC）。</summary>
public sealed record UsageSnapshot(int MonthlyChars, int DailyChars, string PeriodStart, string Day);

public sealed partial class AccountStore
{
    private const string MonthlyCharsSql = "SELECT chars FROM usage_monthly WHERE user_id = $userId AND month = $month";
    private const string DailyCharsSql = "SELECT chars FROM usage_daily WHERE device_id = $deviceId AND day = $day";

    // 同一笔实耗的月账、日账和事件必须在原事务里共用账号、设备和字符数，最后的事件触发匿名日账汇总。
    private const string RecordUsageSql = """
        INSERT INTO usage_monthly (user_id, month, chars) VALUES ($userId, $month, $chars)
        ON CONFLICT(user_id, month) DO UPDATE SET chars = chars + excluded.chars;
        INSERT INTO usage_daily (device_id, day, chars) VALUES ($deviceId, $day, $chars)
        ON CONFLICT(device_id, day) DO UPDATE SET chars = chars + excluded.chars;
        INSERT INTO usage_events (user_id, device_id, model, chars, tokens_in, tokens_out, cost_micros, source, created_at, client_kind)
        VALUES ($userId, $deviceId, $model, $chars, $tokensIn, $tokensOut, $cost, $source, $now, $clientKind);
        """;

    /// <summary>今天某个来源已花掉的成本(微元)。日预算按桶分账,必须按 source 单独求和。</summary>
    public long ReadTodayCostMicros(string source) => ReadTodayCosts(source).Settled;

    /// <summary>以同一 SQLite 快照读取预算桶今日成本和仍在发送的预留。</summary>
    public (long Settled, long Pending, long Sending) ReadTodayCosts(string source)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        // 转待核对、确认成本和预算检查可能并发，单次读取才能避免漏看状态转换中的支出。
        command.CommandText = """
            SELECT
                COALESCE((SELECT cost_micros FROM gateway_daily_costs WHERE day = $day AND source = $source), 0),
                COALESCE((SELECT SUM(estimated_cost_micros) FROM gateway_dispatches
                    WHERE state = 'pending' AND source = $source AND started_at >= $day AND started_at < $next), 0)
                    + COALESCE((SELECT SUM(estimated_cost_micros) FROM gateway_dispatches
                        WHERE state = 'sending' AND recover_after <= $now AND source = $source
                        AND started_at >= $day AND started_at < $next), 0),
                COALESCE((SELECT SUM(estimated_cost_micros) FROM gateway_dispatches
                    WHERE state = 'sending' AND recover_after > $now AND source = $source), 0)
            """;
        var now = database.NowUnix;
        var day = QuotaCycle.StartOfUtcDay(now);
        command.Parameters.AddWithValue("$day", day);
        command.Parameters.AddWithValue("$next", day + 86_400);
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$now", now);
        using var reader = command.ExecuteReader();
        reader.Read();
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    /// <summary>读取当前个人周期和设备日用量；未指定设备时日用量为零。</summary>
    public UsageSnapshot ReadUsage(Guid userId, Guid? deviceId)
    {
        using var connection = database.Open();
        // 未知账号的锚点按零处理，周期回退到当月一日，不会凭空产生用量。
        var periodStart = QuotaCycle.Key(ReadQuotaAnchor(connection, null, userId) ?? 0L, database.NowUnix);
        using var command = connection.CreateCommand();
        command.CommandText = MonthlyCharsSql;
        command.Parameters.AddWithValue("$userId", userId.ToString("D"));
        command.Parameters.AddWithValue("$month", periodStart);
        var monthly = ReadChars(command);

        var daily = 0;
        if (deviceId is { } id)
        {
            command.Parameters.Clear();
            command.CommandText = DailyCharsSql;
            command.Parameters.AddWithValue("$deviceId", id.ToString("D"));
            command.Parameters.AddWithValue("$day", database.TodayKey);
            daily = ReadChars(command);
        }

        return new UsageSnapshot(monthly, daily, periodStart, database.TodayKey);
    }

    /// <summary>在 SQLite 写事务内检查余额并为本次请求占位。</summary>
    public QuotaPolicy.Decision TryReserveQuota(Guid userId, Guid deviceId, int chars, PlanTier tier, out Guid reservationId,
        string? clientKind = null)
    {
        reservationId = default;
        using var connection = database.Open();
        // v198: 读余额到写入凭据期间持有写锁，拒绝结果也取自同一快照。
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = database.NowUnix;
        var anchor = ReadQuotaAnchor(connection, transaction, userId);
        if (anchor is null || deviceId == Guid.Empty)
        {
            return QuotaPolicy.Evaluate(tier, 0, 0, chars) with { Allowed = false, Reason = "account_disabled" };
        }

        var month = QuotaCycle.Key(anchor.Value, now);
        var day = UtcDayKey(now);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$userId", userId.ToString("D"));
        command.Parameters.AddWithValue("$deviceId", deviceId.ToString("D"));
        command.Parameters.AddWithValue("$month", month);
        command.Parameters.AddWithValue("$day", day);
        var decision = EvaluateQuota(command, tier, chars);

        if (!decision.Allowed)
        {
            // 这里只包含个人额度拒绝。预算和网关限流在预留前已返回，不能混入这个指标。
            if (clientKind == ExtensionStatsStore.ClientKind)
            {
                ExtensionStatsStore.RecordRefusal(command, userId, now);
                transaction.Commit();
            }
            return decision;
        }

        var id = Guid.NewGuid();
        command.CommandText = """
            INSERT INTO quota_reservations (id, user_id, device_id, month, day, chars)
            VALUES ($id, $userId, $deviceId, $month, $day, $chars)
            """;
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        command.Parameters.AddWithValue("$chars", chars);
        command.ExecuteNonQuery();
        transaction.Commit();
        reservationId = id;
        return decision;
    }

    /// <summary>释放该请求的剩余额度，重复释放没有副作用。</summary>
    public void ReleaseQuota(Guid reservationId)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM quota_reservations WHERE id = $id";
        command.Parameters.AddWithValue("$id", reservationId.ToString("D"));
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// 记一笔用量。<paramref name="source"/> 是预算桶名（<see cref="Gateway.GatewayBuckets"/>），
    /// 没有默认值：漏传就会把会员或语音的账记进免费桶，熔断与展示都会错。
    /// </summary>
    public bool RecordUsage(Guid userId, Guid deviceId, int chars, string model, int tokensIn, int tokensOut,
        long costMicros, long now, string source, Guid? reservationId = null, bool completeReservation = true,
        GatewayUsageCompletion? gatewayCompletion = null, string? clientKind = null)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        if (gatewayCompletion is { } completion
            && !GatewaySettlementStore.Complete(connection, transaction, completion.Id, completion.UpstreamRequestId, now))
        {
            return false;
        }

        var anchor = ReadQuotaAnchor(connection, transaction, userId);
        if (anchor is null)
        {
            // v197: 请求在用户注销前已发给上游时，仍需入成本账，但不能重建个人记录。
            RecordAnonymousUsage(connection, transaction, source, costMicros, now, 1, chars, tokensIn, tokensOut);
            transaction.Commit();
            return true;
        }

        var window = reservationId is { } id
            ? ConsumeQuota(connection, transaction, id, chars, completeReservation)
            : (QuotaCycle.Key(anchor.Value, now), UtcDayKey(now));
        if (window is not (var month, var day))
        {
            return false;
        }

        using var entry = connection.CreateCommand();
        entry.Transaction = transaction;
        entry.CommandText = RecordUsageSql;
        entry.Parameters.AddWithValue("$month", month);
        entry.Parameters.AddWithValue("$day", day);
        entry.Parameters.AddWithValue("$userId", userId.ToString("D"));
        entry.Parameters.AddWithValue("$deviceId", deviceId.ToString("D"));
        entry.Parameters.AddWithValue("$model", model);
        entry.Parameters.AddWithValue("$chars", chars);
        entry.Parameters.AddWithValue("$tokensIn", tokensIn);
        entry.Parameters.AddWithValue("$tokensOut", tokensOut);
        entry.Parameters.AddWithValue("$cost", costMicros);
        entry.Parameters.AddWithValue("$source", source);
        entry.Parameters.AddWithValue("$clientKind", (object?)clientKind ?? DBNull.Value);
        entry.Parameters.AddWithValue("$now", now);
        entry.ExecuteNonQuery();

        transaction.Commit();
        return true;
    }

    internal static void RecordAnonymousUsage(SqliteConnection connection, SqliteTransaction transaction,
        string source, long costMicros, long now, int requests, int chars = 0, int tokensIn = 0, int tokensOut = 0)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO gateway_daily_costs (day, source, requests, chars, tokens_in, tokens_out, cost_micros)
            VALUES ($day, $source, $requests, $chars, $tokensIn, $tokensOut, $cost)
            ON CONFLICT(day, source) DO UPDATE SET
                requests = requests + excluded.requests,
                chars = chars + excluded.chars,
                tokens_in = tokens_in + excluded.tokens_in,
                tokens_out = tokens_out + excluded.tokens_out,
                cost_micros = cost_micros + excluded.cost_micros
            """;
        command.Parameters.AddWithValue("$day", QuotaCycle.StartOfUtcDay(now));
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$requests", requests);
        command.Parameters.AddWithValue("$chars", chars);
        command.Parameters.AddWithValue("$tokensIn", tokensIn);
        command.Parameters.AddWithValue("$tokensOut", tokensOut);
        command.Parameters.AddWithValue("$cost", costMicros);
        command.ExecuteNonQuery();
    }

    private static int ReadChars(SqliteCommand command)
        => command.ExecuteScalar() is { } value ? Convert.ToInt32(value, CultureInfo.InvariantCulture) : 0;

    private static long? ReadQuotaAnchor(SqliteConnection connection, SqliteTransaction? transaction, Guid userId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT quota_anchor_at FROM users WHERE id = $id";
        command.Parameters.AddWithValue("$id", userId.ToString("D"));
        return command.ExecuteScalar() as long?;
    }

    private static QuotaPolicy.Decision EvaluateQuota(SqliteCommand command, PlanTier tier, int chars)
    {
        command.CommandText = $"""
            SELECT
                COALESCE(({MonthlyCharsSql}), 0)
                + COALESCE((SELECT SUM(chars) FROM quota_reservations WHERE user_id = $userId AND month = $month), 0),
                COALESCE(({DailyCharsSql}), 0)
                + COALESCE((SELECT SUM(chars) FROM quota_reservations WHERE device_id = $deviceId AND day = $day), 0)
            """;
        using var reader = command.ExecuteReader();
        reader.Read();
        return QuotaPolicy.Evaluate(tier, reader.GetInt32(0), reader.GetInt32(1), chars);
    }

    private static string UtcDayKey(long now) =>
        DateTimeOffset.FromUnixTimeSeconds(now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static (string Month, string Day)? ConsumeQuota(
        SqliteConnection connection, SqliteTransaction transaction, Guid reservationId, int chars, bool complete)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", reservationId.ToString("D"));
        command.Parameters.AddWithValue("$chars", chars);
        // v198: 语音增量用实耗替换预留，翻译一次结算后直接作废凭据，重入时不会重复扣费。
        command.CommandText = complete
            ? "DELETE FROM quota_reservations WHERE id = $id RETURNING month, day"
            : "UPDATE quota_reservations SET chars = MAX(0, chars - $chars) WHERE id = $id RETURNING month, day";
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetString(1)) : null;
    }
}
