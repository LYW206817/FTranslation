using Microsoft.Data.Sqlite;

namespace FastTranslation.Server.Storage;

public sealed partial class ServerDatabase
{
    private void InitializeExtensionStats(SqliteConnection connection)
    {
        // 老会话和老流水的来源未知。预算仍由 source 决定，客户端来源只用于运营统计。
        EnsureColumn(connection, "refresh_tokens", "client_kind", "TEXT");
        EnsureColumn(connection, "usage_events", "client_kind", "TEXT");
        ExecuteLedgerTransaction(connection, command =>
        {
            command.CommandText = """
                CREATE INDEX IF NOT EXISTS ix_usage_client_kind_time
                    ON usage_events(client_kind, created_at) WHERE client_kind IS NOT NULL;
                CREATE TABLE IF NOT EXISTS extension_account_daily (
                    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
                    day TEXT NOT NULL, registrations INTEGER NOT NULL DEFAULT 0,
                    logins INTEGER NOT NULL DEFAULT 0, quota_refusals INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (user_id, day)
                ) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS ix_extension_account_day ON extension_account_daily(day);
                CREATE TABLE IF NOT EXISTS extension_events (
                    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
                    event_id BLOB NOT NULL, day TEXT NOT NULL, feature TEXT NOT NULL, provider TEXT NOT NULL,
                    version TEXT NOT NULL, succeeded INTEGER NOT NULL, duration_ms INTEGER NOT NULL,
                    PRIMARY KEY (user_id, event_id)
                ) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS ix_extension_events_day ON extension_events(day);
                CREATE INDEX IF NOT EXISTS ix_extension_success ON extension_events(user_id, day) WHERE succeeded = 1;
                CREATE TABLE IF NOT EXISTS extension_coverage (
                    id INTEGER PRIMARY KEY CHECK(id = 1), started_at INTEGER NOT NULL
                );
                INSERT OR IGNORE INTO extension_coverage(id, started_at) VALUES (1, $now);
                """;
            command.Parameters.AddWithValue("$now", NowUnix);
            command.ExecuteNonQuery();
        });
    }

    private static void InitializeAccountQuota(SqliteConnection connection)
    {
        // v129: 额度闸门「先读后写」在多请求并发时会各自读到同一个旧用量，全部放行。
        // reserved 是已放行但尚未记账的在途请求占用；检查与占用在一条条件 UPDATE 里
        // 原子完成，请求结束再把 reserved 换成实际用量。
        EnsureColumn(connection, "usage_monthly", "reserved", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "usage_daily", "reserved", "INTEGER NOT NULL DEFAULT 0");

        // v129: 删设备改为软删除。硬删会把 usage_daily 一起级联掉，用户用同一指纹
        // 重新登录就拿到一台「今天没用过」的新设备，免费档日限可无限重置。
        EnsureColumn(connection, "devices", "deleted_at", "INTEGER");

        // 显示名是用户唯一可编辑的资料字段（账号页）。为空表示“使用邮箱
        // 本地部分”，这样旧行与新行行为一致，无需回填。
        EnsureColumn(connection, "users", "display_name", "TEXT NOT NULL DEFAULT ''");

        // v131: 月度额度从账号自己的开通日起算，不再按 UTC 自然月。锚点按 UTC 日取整；
        // 免费账号用注册日，首次兑换激活码时改成兑换日（见 AccountStore.ExtendPlan）。
        EnsureColumn(connection, "users", "quota_anchor_at", "INTEGER NOT NULL DEFAULT 0");

        // 存量账号按最早兑换码的日期回填；没有兑换记录的按注册日。多张码只取最早一张：
        // 迁移无法还原「中途失效再激活」的历史，取首次开通日是最接近的近似。
        // 旧 usage_monthly 行仍是 yyyy-MM 键，新周期键是 yyyy-MM-dd，两者不会命中，
        // 等于上线时按用户选择做了一次清零。
        ExecuteMigration(connection, """
            UPDATE users
            SET quota_anchor_at = COALESCE(
                (SELECT MIN(r.redeemed_at) - (MIN(r.redeemed_at) % 86400)
                 FROM redeem_codes r WHERE r.redeemed_by = users.id),
                created_at - (created_at % 86400))
            WHERE quota_anchor_at = 0
            """);
    }

    private static void InitializeAccess(SqliteConnection connection)
    {
        // 从未售出前就录错或泄露的码必须能被作废，否则唯一出路就是
        // 删除该行，同时丢失审计记录。
        EnsureColumn(connection, "redeem_codes", "revoked_at", "INTEGER");

        // v102: 设备移除要能吊销那台设备的登录链。refresh token 原本只记账号，
        // 没有设备维度，移除后旧设备仍能续期；加一列把每轮登录绑到设备上。
        // 旧行为 NULL，升级前发出的令牌不受影响（只能等它自然过期）。
        EnsureColumn(connection, "refresh_tokens", "device_id", "TEXT");
        EnsureColumn(connection, "refresh_tokens", "session_id", "TEXT");
        ExecuteMigration(connection, """
            CREATE UNIQUE INDEX IF NOT EXISTS ix_refresh_tokens_active_session
            ON refresh_tokens(session_id) WHERE revoked_at IS NULL AND session_id IS NOT NULL
            """);

        // v107: 验证码现在有两个用途（注册 / 重置密码）。主键仍是 email：同一邮箱
        // 同时只保留一个有效码，后请求的覆盖先请求的，避免两套码并存后被交叉使用。
        EnsureColumn(connection, "email_verifications", "purpose", "TEXT NOT NULL DEFAULT 'register'");
    }

    private static void InitializeReview(SqliteConnection connection)
    {
        // 复习状态（设计 §4.1）。六列全是 NOT NULL DEFAULT，这样旧数据库可以
        // 原地迁移：每条已有记录都成为第 0 档的未评分卡片。
        EnsureColumn(connection, "notes", "stage", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "notes", "due_at", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "notes", "last_grade", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "notes", "review_count", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "notes", "lapses", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "notes", "reviewed_at", "INTEGER NOT NULL DEFAULT 0");
        // v105: 单词卡保存时的词典快照（JSON）。老行留空，客户端按「没有词典」展示。
        EnsureColumn(connection, "notes", "dictionary_json", "TEXT NOT NULL DEFAULT ''");

        // v101: 新卡日配额要按「今天第一次评分」计数，而不是「今天创建」。
        // 只用 stage/reviewed_at 区分不了「今天首学」与「老卡今天复习」，所以单独记第一次评分时间。
        EnsureColumn(connection, "notes", "first_reviewed_at", "INTEGER NOT NULL DEFAULT 0");

        // 迁移前就已经评过分的卡：用最后一次评分时间回填，避免它们在下一次复习时
        // 被误算成「今天首次学习」，白吃掉当天的 20 张新卡配额。
        ExecuteMigration(connection, """
            UPDATE notes SET first_reviewed_at = reviewed_at
            WHERE stage >= 1 AND first_reviewed_at = 0
            """);

        // 复习队列是按到期时间扫描的唯一查询；这个部分索引让它保持
        // 很小。之所以在这里建而不是放进 Schema，是因为在已有数据库上，
        // notes 表要到上面的 EnsureColumn 调用之后才拥有 due_at。
        ExecuteMigration(connection,
            "CREATE INDEX IF NOT EXISTS ix_notes_user_due ON notes(user_id, due_at) WHERE deleted_at IS NULL");

        // 日配额只查「今天首次评分的卡」，索引把扫描限制在这个窗口内。
        ExecuteMigration(connection, """
            CREATE INDEX IF NOT EXISTS ix_notes_user_first_reviewed
            ON notes(user_id, first_reviewed_at) WHERE deleted_at IS NULL AND stage >= 1
            """);
    }

    // 列定义和索引均来自固定 SQL；补列保持独立，不将多步迁移合成一笔大事务。
    private static void ExecuteMigration(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void EnsureColumn(SqliteConnection connection, string table, string column, string definition)
    {
        using var probe = connection.CreateCommand();
        probe.CommandText = $"PRAGMA table_info({table})";
        // 必须先释放正在读表结构的游标，再在同一连接上 ALTER。
        using (var reader = probe.ExecuteReader())
        {
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return;
            }
        }

        ExecuteMigration(connection, $"ALTER TABLE {table} ADD COLUMN {column} {definition}");
    }
}
