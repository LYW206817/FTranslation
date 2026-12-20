using FastTranslation.Server.Domain;
using Microsoft.Data.Sqlite;

namespace FastTranslation.Server.Storage;

/// <summary>
/// <paramref name="PlanExpiresAt"/> 为 null 表示授权没有到期时间。至于为什么这表示
/// “永久有效”而不是“已过期”，见 Domain/Entitlement。
/// </summary>
public sealed record UserRecord(Guid Id, string Email, string PasswordHash, PlanTier Plan, long? PlanExpiresAt,
    long CreatedAt, bool Disabled, string DisplayName = "", int SpeechTermsVersion = 0);

/// <summary>账号、设备与会话的持久化入口；额度判定交给 <see cref="QuotaPolicy"/>。</summary>
public sealed partial class AccountStore(ServerDatabase database)
{
    private const string UserQuery = """
        SELECT id, email, password_hash, plan, plan_expires_at, created_at, disabled, display_name, speech_terms
        FROM users
        """;

    // v131: 直接授予和按天续费都按更新前的权益判断是否重置锚点，避免提前续费重复发放额度。
    private const string QuotaAnchorSql = """
        CASE WHEN plan != 0 AND (plan_expires_at IS NULL OR plan_expires_at > $now)
            THEN quota_anchor_at
            ELSE $todayStart
        END
        """;

    /// <summary>按规范化邮箱查找账号，包括已禁用账号。</summary>
    public UserRecord? FindUserByEmail(string email)
        => FindUser(UserQuery + " WHERE email = $key", NormalizeEmail(email));

    /// <summary>按账号标识查找账号，包括已禁用账号。</summary>
    public UserRecord? FindUserById(Guid id)
        => FindUser(UserQuery + " WHERE id = $key", id.ToString("D"));

    /// <summary>使用规范化邮箱注册账号，首个额度周期从注册日的 UTC 零点开始。</summary>
    public UserRecord CreateUser(string email, string passwordHash, PlanTier plan, long? planExpiresAt = null)
    {
        var record = new UserRecord(Guid.NewGuid(), NormalizeEmail(email), passwordHash, plan, planExpiresAt,
            database.NowUnix, false, SpeechTermsVersion: plan == PlanTier.Free ? SpeechTerms.NeverSubscribed : SpeechTerms.Legacy);

        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO users (id, email, password_hash, plan, plan_expires_at, created_at, disabled, quota_anchor_at, speech_terms)
            VALUES ($id, $email, $hash, $plan, $planExpiresAt, $createdAt, 0, $anchorAt, $terms)
            """;
        command.Parameters.AddWithValue("$id", record.Id.ToString("D"));
        command.Parameters.AddWithValue("$email", record.Email);
        command.Parameters.AddWithValue("$hash", record.PasswordHash);
        command.Parameters.AddWithValue("$plan", (int)record.Plan);
        command.Parameters.AddWithValue("$planExpiresAt", (object?)record.PlanExpiresAt ?? DBNull.Value);
        command.Parameters.AddWithValue("$createdAt", record.CreatedAt);
        command.Parameters.AddWithValue("$terms", record.SpeechTermsVersion);
        command.Parameters.AddWithValue("$anchorAt", QuotaCycle.StartOfUtcDay(record.CreatedAt));
        command.ExecuteNonQuery();
        return record;
    }

    /// <summary>
    /// 授予套餐。<paramref name="expiresAtUnix"/> 为 null 会清除到期时间，这正是
    /// 人工激活码想要的效果：账号一直可用，直到运维另行处置。
    /// </summary>
    public bool SetPlan(Guid userId, PlanTier plan, long? expiresAtUnix = null)
    {
        var now = database.NowUnix;
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE users
            SET plan = $plan,
                plan_expires_at = $expiresAt,
                speech_terms = CASE WHEN speech_terms = 0 AND (plan != 0 OR $plan != 0)
                    THEN $legacy ELSE speech_terms END,
                quota_anchor_at = {QuotaAnchorSql}
            WHERE id = $id
            """;
        command.Parameters.AddWithValue("$plan", (int)plan);
        command.Parameters.AddWithValue("$expiresAt", (object?)expiresAtUnix ?? DBNull.Value);
        command.Parameters.AddWithValue("$legacy", SpeechTerms.Legacy);
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$todayStart", QuotaCycle.StartOfUtcDay(now));
        command.Parameters.AddWithValue("$id", userId.ToString("D"));
        return command.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// 把一段时长接到当前订阅之后。读改写放在同一条 UPDATE 里完成：并发兑换两张码时，
    /// 各自基于「请求开始时读到的到期时间」计算绝对时间会让后写覆盖先写，凭空丢一张码的天数。
    /// <para>
    /// v131: 从免费/已失效状态重新开通时重置月度额度锚点；订阅仍有效时续费或升级不动锚点，
    /// 否则提前续费会额外送一段月额度（与 v121「升级不重置用量」是同一口径）。
    /// </para>
    /// </summary>
    public bool ExtendPlan(Guid userId, PlanTier plan, int days, long nowUnix)
    {
        using var connection = database.Open();
        return ExtendPlan(connection, null, userId, plan, days, nowUnix);
    }

    /// <summary>
    /// 在调用方已有事务里延展套餐。订单确认必须和「订单置为 fulfilled」在同一个
    /// SQLite 事务里完成，否则先置订单再改套餐时进程崩在中间，用户付了钱却没有套餐。
    /// </summary>
    internal static bool ExtendPlan(
        SqliteConnection connection, SqliteTransaction? transaction,
        Guid userId, PlanTier plan, int days, long nowUnix, bool paidNewSpeechTerms = false)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            UPDATE users
            SET plan = $plan,
                speech_terms = CASE WHEN speech_terms = 0 AND $plan != 0
                    THEN CASE WHEN plan = 0 THEN $terms ELSE $legacy END ELSE speech_terms END,
                plan_expires_at = CASE
                    WHEN plan_expires_at IS NOT NULL AND plan_expires_at > $now
                        THEN plan_expires_at + $seconds
                    ELSE $now + $seconds
                END,
                quota_anchor_at = {QuotaAnchorSql}
            WHERE id = $id
            """;
        command.Parameters.AddWithValue("$plan", (int)plan);
        // 与到账同一事务。下单后若已兑换或获赠，订单不能追改其间取得的既有权益。
        command.Parameters.AddWithValue("$terms", paidNewSpeechTerms ? SpeechTerms.Revised : SpeechTerms.Legacy);
        command.Parameters.AddWithValue("$legacy", SpeechTerms.Legacy);
        command.Parameters.AddWithValue("$seconds", days * 86_400L);
        command.Parameters.AddWithValue("$now", nowUnix);
        command.Parameters.AddWithValue("$todayStart", QuotaCycle.StartOfUtcDay(nowUnix));
        command.Parameters.AddWithValue("$id", userId.ToString("D"));
        return command.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// 在调用方事务里读取账号档位与到期时间，供兑换时在写锁下重做降档判定。
    /// 返回 null 表示账号不存在。
    /// </summary>
    internal static (PlanTier Plan, long? ExpiresAt)? ReadPlan(
        SqliteConnection connection, SqliteTransaction? transaction, Guid userId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT plan, plan_expires_at FROM users WHERE id = $id";
        command.Parameters.AddWithValue("$id", userId.ToString("D"));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return ((PlanTier)reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetInt64(1));
    }

    /// <summary>禁用与会话吊销同事务提交，解禁只恢复登录能力。</summary>
    public bool SetDisabled(Guid userId, bool disabled)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE users SET disabled = $disabled WHERE id = $id";
        command.Parameters.AddWithValue("$disabled", disabled ? 1 : 0);
        command.Parameters.AddWithValue("$id", userId.ToString("D"));
        var changed = command.ExecuteNonQuery() > 0;
        if (changed && disabled)
        {
            RevokeAllRefreshTokens(connection, transaction, userId);
        }
        transaction.Commit();
        return changed;
    }

    /// <summary>
    /// 显示名是可选的装饰：空字符串表示“改为显示邮箱”，所以
    /// 清空它是合法更新，而不是校验失败。
    /// </summary>
    public bool SetDisplayName(Guid userId, string displayName)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE users SET display_name = $name WHERE id = $id";
        command.Parameters.AddWithValue("$name", displayName);
        command.Parameters.AddWithValue("$id", userId.ToString("D"));
        return command.ExecuteNonQuery() > 0;
    }

    /// <summary>仅在凭证仍有效时更换密码，并在同一事务内结束旧会话。</summary>
    public bool SetPasswordHash(Guid userId, string expectedHash, string passwordHash)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE users SET password_hash = $hash WHERE id = $id AND password_hash = $expected AND disabled = 0";
        command.Parameters.AddWithValue("$hash", passwordHash);
        command.Parameters.AddWithValue("$expected", expectedHash);
        command.Parameters.AddWithValue("$id", userId.ToString("D"));
        if (command.ExecuteNonQuery() == 0)
        {
            return false;
        }
        RevokeAllRefreshTokens(connection, transaction, userId);
        transaction.Commit();
        return true;
    }

    /// <summary>
    /// 彻底删除账号及其个人数据。设备、单词本、月度用量与 refresh token 靠外键
    /// 级联；<c>usage_events</c> 没有外键，必须显式删除。匿名日成本独立保留，
    /// 否则注销会让已付给上游的支出退出熔断统计。兑换码清除账号关联，保留码本身供审计。
    /// </summary>
    public bool DeleteUser(Guid userId, string email)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$userId", userId.ToString("D"));
        command.Parameters.AddWithValue("$email", NormalizeEmail(email));
        command.CommandText = """
            DELETE FROM usage_events WHERE user_id = $userId;
            DELETE FROM email_verifications WHERE email = $email;
            """;
        command.ExecuteNonQuery();

        // 删除个人数据的行数不代表账号存在，只看最后一条语句。
        command.CommandText = "DELETE FROM users WHERE id = $userId";
        var deleted = command.ExecuteNonQuery() > 0;

        transaction.Commit();
        return deleted;
    }

    /// <summary>按存储与查询共用的规则去除邮箱首尾空白并统一大小写。</summary>
    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

    private UserRecord? FindUser(string query, string key)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = query;
        command.Parameters.AddWithValue("$key", key);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadUser(reader) : null;
    }

    private static UserRecord ReadUser(SqliteDataReader reader) => new(
        Guid.Parse(reader.GetString(0)),
        reader.GetString(1),
        reader.GetString(2),
        (PlanTier)reader.GetInt32(3),
        reader.IsDBNull(4) ? null : reader.GetInt64(4),
        reader.GetInt64(5),
        reader.GetInt32(6) != 0,
        reader.GetString(7),
        reader.GetInt32(8));
}
