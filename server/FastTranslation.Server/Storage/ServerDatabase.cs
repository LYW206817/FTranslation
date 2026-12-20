using Microsoft.Data.Sqlite;

using System.Security.Cryptography;
using System.Text;

namespace FastTranslation.Server.Storage;

/// <summary>
/// 掌管 SQLite 文件及其 schema。每次操作使用短生命周期的连接：SQLite 本身会串行化
/// 写入者，而连接池可以避免并发下反复出现“database is locked”。
/// </summary>
public sealed class ServerDatabase
{
    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly TimeProvider _time;
    private DatabaseActivity? _activity;

    public ServerDatabase(string databasePath, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _time = time ?? TimeProvider.System;

        _databasePath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
            // v127: 显式打开外键。SQLite 的 foreign_keys 是连接级开关，而账号注销依赖
            // ON DELETE CASCADE 清理设备、笔记与月度用量。当前 Microsoft.Data.Sqlite
            // 默认会发 PRAGMA foreign_keys=1，但数据完整性不该押在库的默认值上。
            ForeignKeys = true,
        }.ToString();
    }

    public long NowUnix => _time.GetUtcNow().ToUnixTimeSeconds();

    public string TodayKey => _time.GetUtcNow().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    public SqliteConnection Open()
    {
        if (_activity is not null) return _activity.Open(_connectionString);
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    internal void StartMonitoring() => _activity ??= new DatabaseActivity(this);

    internal DatabaseHealth ReadHealth()
    {
        var now = NowUnix;
        return DatabaseHealth.Read(_databasePath, now, _activity?.Read(now));
    }

    /// <summary>数据库与 WAL 文件的当前字节数；文件不存在时按 0 计。</summary>
    public (long SizeBytes, long WalBytes) ReadFileSizes()
    {
        static long Length(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
        return (Length(_databasePath), Length(_databasePath + "-wal"));
    }

    public void Initialize()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = Schema;
        command.ExecuteNonQuery();

        // CREATE TABLE IF NOT EXISTS 永远不会给已有表加列，所以 v43 之后新增的每一列
        // 都需要在这里显式、幂等地 ALTER 一次。漏掉这一步会悄悄
        // 让生产库停留在旧结构上，随后下面的读取就会开始抛异常。
        EnsureColumn(connection, "users", "plan_expires_at", "INTEGER");
        EnsureColumn(connection, "usage_events", "cost_micros", "INTEGER NOT NULL DEFAULT 0");
        InitializeDailyCosts(connection);
        InitializeOrderPaymentReferences(connection);
        InitializeOrderReceipts(connection);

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
        using (var quotaAnchor = connection.CreateCommand())
        {
            quotaAnchor.CommandText = """
                UPDATE users
                SET quota_anchor_at = COALESCE(
                    (SELECT MIN(r.redeemed_at) - (MIN(r.redeemed_at) % 86400)
                     FROM redeem_codes r WHERE r.redeemed_by = users.id),
                    created_at - (created_at % 86400))
                WHERE quota_anchor_at = 0
                """;
            quotaAnchor.ExecuteNonQuery();
        }

        // 从未售出前就录错或泄露的码必须能被作废，否则唯一出路就是
        // 删除该行，同时丢失审计记录。
        EnsureColumn(connection, "redeem_codes", "revoked_at", "INTEGER");

        // v102: 设备移除要能吊销那台设备的登录链。refresh token 原本只记账号，
        // 没有设备维度，移除后旧设备仍能续期；加一列把每轮登录绑到设备上。
        // 旧行为 NULL，升级前发出的令牌不受影响（只能等它自然过期）。
        EnsureColumn(connection, "refresh_tokens", "device_id", "TEXT");
        EnsureColumn(connection, "refresh_tokens", "session_id", "TEXT");
        using (var sessionIndex = connection.CreateCommand())
        {
            sessionIndex.CommandText = """
                CREATE UNIQUE INDEX IF NOT EXISTS ix_refresh_tokens_active_session
                ON refresh_tokens(session_id) WHERE revoked_at IS NULL AND session_id IS NOT NULL
                """;
            sessionIndex.ExecuteNonQuery();
        }

        // v107: 验证码现在有两个用途（注册 / 重置密码）。主键仍是 email：同一邮箱
        // 同时只保留一个有效码，后请求的覆盖先请求的，避免两套码并存后被交叉使用。
        EnsureColumn(connection, "email_verifications", "purpose", "TEXT NOT NULL DEFAULT 'register'");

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
        using (var backfill = connection.CreateCommand())
        {
            backfill.CommandText = """
                UPDATE notes SET first_reviewed_at = reviewed_at
                WHERE stage >= 1 AND first_reviewed_at = 0
                """;
            backfill.ExecuteNonQuery();
        }

        // 复习队列是按到期时间扫描的唯一查询；这个部分索引让它保持
        // 很小。之所以在这里建而不是放进 Schema，是因为在已有数据库上，
        // notes 表要到上面的 EnsureColumn 调用之后才拥有 due_at。
        using var index = connection.CreateCommand();
        index.CommandText =
            "CREATE INDEX IF NOT EXISTS ix_notes_user_due ON notes(user_id, due_at) WHERE deleted_at IS NULL";
        index.ExecuteNonQuery();

        // 日配额只查「今天首次评分的卡」，索引把扫描限制在这个窗口内。
        using var firstReviewedIndex = connection.CreateCommand();
        firstReviewedIndex.CommandText = """
            CREATE INDEX IF NOT EXISTS ix_notes_user_first_reviewed
            ON notes(user_id, first_reviewed_at) WHERE deleted_at IS NULL AND stage >= 1
            """;
        firstReviewedIndex.ExecuteNonQuery();

        // v120: 管理端的全局时间窗聚合（usage / 每日摘要）用不上
        // (user_id, created_at) 索引；单独建 created_at，避免 30 天扫描退化。
        using var usageTimeIndex = connection.CreateCommand();
        usageTimeIndex.CommandText = "CREATE INDEX IF NOT EXISTS ix_usage_events_time ON usage_events(created_at)";
        usageTimeIndex.ExecuteNonQuery();
    }

    /// <summary>单实例重新启动后回收上一进程遗留的额度预留。</summary>
    public void RecoverQuotaReservations()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // v198: 单实例启动前没有活跃请求，所有存量凭据都已失去所有者。旧列也清理，便于回退。
        command.CommandText = """
            DELETE FROM quota_reservations;
            UPDATE usage_monthly SET reserved = 0 WHERE reserved > 0;
            UPDATE usage_daily SET reserved = 0 WHERE reserved > 0;
            UPDATE gateway_dispatches SET state = 'pending' WHERE state = 'sending';
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void InitializeDailyCosts(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT 1 FROM sqlite_schema WHERE type = 'trigger' AND name = 'record_gateway_daily_cost'
            """;
        if (command.ExecuteScalar() is not null)
        {
            transaction.Commit();
            return;
        }

        // v197: 回填与触发器同事务提交，重启不会重复计费；回退到旧服务时流水仍会更新成本。
        command.CommandText = """
            CREATE TABLE gateway_daily_costs (
                day INTEGER NOT NULL,
                source TEXT NOT NULL,
                requests INTEGER NOT NULL,
                chars INTEGER NOT NULL,
                tokens_in INTEGER NOT NULL,
                tokens_out INTEGER NOT NULL,
                cost_micros INTEGER NOT NULL,
                PRIMARY KEY (day, source)
            );
            INSERT INTO gateway_daily_costs (day, source, requests, chars, tokens_in, tokens_out, cost_micros)
            SELECT created_at - (created_at % 86400) AS day, source, COUNT(*), SUM(chars),
                   SUM(tokens_in), SUM(tokens_out), SUM(cost_micros)
            FROM usage_events GROUP BY day, source;
            CREATE TRIGGER record_gateway_daily_cost AFTER INSERT ON usage_events
            BEGIN
                INSERT INTO gateway_daily_costs (day, source, requests, chars, tokens_in, tokens_out, cost_micros)
                VALUES (NEW.created_at - (NEW.created_at % 86400), NEW.source, 1, NEW.chars,
                        NEW.tokens_in, NEW.tokens_out, NEW.cost_micros)
                ON CONFLICT(day, source) DO UPDATE SET
                    requests = requests + 1,
                    chars = chars + excluded.chars,
                    tokens_in = tokens_in + excluded.tokens_in,
                    tokens_out = tokens_out + excluded.tokens_out,
                    cost_micros = cost_micros + excluded.cost_micros;
            END;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    internal static byte[] OrderPaymentDigest(SqliteConnection connection, SqliteTransaction transaction, string reference)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT secret FROM order_payment_identity WHERE id = 1";
        var secret = (byte[]?)command.ExecuteScalar()
            ?? throw new InvalidOperationException("Payment deduplication is not initialized.");
        return HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(reference));
    }

    private static void InitializeOrderPaymentReferences(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // 专用随机密钥跟随数据库备份，重启或轮换登录签名密钥时仍能比对历史摘要。
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS order_payment_identity (
                id INTEGER PRIMARY KEY CHECK (id = 1), secret BLOB NOT NULL
            );
            INSERT OR IGNORE INTO order_payment_identity (id, secret) VALUES (1, randomblob(32));
            CREATE TABLE IF NOT EXISTS order_payment_references (digest BLOB PRIMARY KEY NOT NULL);
            SELECT secret FROM order_payment_identity WHERE id = 1;
            """;
        var secret = (byte[]?)command.ExecuteScalar()
            ?? throw new InvalidOperationException("Payment deduplication is not initialized.");
        connection.CreateFunction<string, byte[]>("order_payment_digest",
            reference => HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(reference)), isDeterministic: true);
        command.CommandText = """
            INSERT OR IGNORE INTO order_payment_references (digest)
            SELECT order_payment_digest(payment_ref) FROM orders WHERE payment_ref <> '';
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private void InitializeOrderReceipts(SqliteConnection connection)
    {
        // v221：历史确认没有区分实收和测试，不能从订单标价推断。只承诺启用后首个完整北京日起的日账。
        EnsureColumn(connection, "orders", "receipt_kind", "TEXT CHECK (receipt_kind IN ('paid', 'test'))");
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // 只在首次确认的状态迁移上累加，和开通同成同败。旧服务回退后仍会触发，未分类日不能显示为零。
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS order_receipt_coverage (
                id INTEGER PRIMARY KEY CHECK (id = 1), first_day TEXT NOT NULL
            );
            INSERT OR IGNORE INTO order_receipt_coverage (id, first_day)
            VALUES (1, date($now, 'unixepoch', '+8 hours', '+1 day'));
            CREATE TABLE IF NOT EXISTS order_receipt_daily (
                day TEXT PRIMARY KEY NOT NULL, paid_cents INTEGER NOT NULL, unknown_count INTEGER NOT NULL
            );
            CREATE TRIGGER IF NOT EXISTS record_order_receipt AFTER UPDATE OF status ON orders
            WHEN OLD.status = 'pending_review' AND NEW.status = 'fulfilled'
            BEGIN
                INSERT INTO order_receipt_daily (day, paid_cents, unknown_count)
                VALUES (date(NEW.confirmed_at, 'unixepoch', '+8 hours'),
                        CASE WHEN NEW.receipt_kind = 'paid' AND NEW.amount_cents > 0 THEN NEW.amount_cents ELSE 0 END,
                        NEW.receipt_kind IS NULL)
                ON CONFLICT(day) DO UPDATE SET
                    paid_cents = paid_cents + excluded.paid_cents,
                    unknown_count = unknown_count + excluded.unknown_count;
            END;
            """;
        command.Parameters.AddWithValue("$now", NowUnix);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>仅当表存在且尚未包含该列时才添加。</summary>
    private static void EnsureColumn(SqliteConnection connection, string table, string column, string definition)
    {
        using var probe = connection.CreateCommand();
        probe.CommandText = $"PRAGMA table_info({table})";
        using var reader = probe.ExecuteReader();
        var present = false;
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                present = true;
                break;
            }
        }

        reader.Close();
        if (present)
        {
            return;
        }

        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
        alter.ExecuteNonQuery();
    }

    /// <summary>
    /// 所有时间戳都是 Unix 秒（UTC）。<c>users.plan</c> 对应 <see cref="Domain.PlanTier"/>。
    /// <c>users.plan_expires_at</c> 为 NULL 表示“授权没有到期时间”（见 Domain/Entitlement）。
    /// <c>usage_monthly</c> 按账号计，<c>usage_daily</c> 按设备计——免费档的
    /// 每日上限按设计是按设备计的，这样共享账号也无法把它汇总使用（设计 §7.4）。
    /// <c>usage_monthly.month</c> 存个人周期起点的 UTC 日期（yyyy-MM-dd，v131 起），
    /// 不是自然月；v131 之前写入的 yyyy-MM 行不再被读取。
    /// <c>usage_events.cost_micros</c> 以微元为单位，这样整个支出账本保持整数。
    /// </summary>
    private const string Schema = """
        PRAGMA journal_mode = WAL;
        PRAGMA busy_timeout = 5000;
        PRAGMA foreign_keys = ON;

        CREATE TABLE IF NOT EXISTS site_visitors (
            day TEXT NOT NULL, digest BLOB NOT NULL,
            source TEXT NOT NULL, device TEXT NOT NULL, downloaded INTEGER NOT NULL,
            PRIMARY KEY (day, digest)
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS site_daily (
            day TEXT NOT NULL, source TEXT NOT NULL, device TEXT NOT NULL, first_unix INTEGER NOT NULL,
            visitors INTEGER NOT NULL, views INTEGER NOT NULL,
            downloaders INTEGER NOT NULL, downloads INTEGER NOT NULL, intents INTEGER NOT NULL,
            speech INTEGER NOT NULL, full INTEGER NOT NULL, copy INTEGER NOT NULL,
            PRIMARY KEY (day, source, device)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS users (
            id            TEXT PRIMARY KEY,
            email         TEXT NOT NULL UNIQUE,
            password_hash TEXT NOT NULL,
            plan          INTEGER NOT NULL DEFAULT 0,
            plan_expires_at INTEGER,
            created_at    INTEGER NOT NULL,
            disabled      INTEGER NOT NULL DEFAULT 0,
            display_name  TEXT NOT NULL DEFAULT '',
            quota_anchor_at INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS ix_users_created_at ON users(created_at);

        CREATE TABLE IF NOT EXISTS devices (
            id            TEXT PRIMARY KEY,
            user_id       TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            fingerprint   TEXT NOT NULL,
            name          TEXT NOT NULL DEFAULT '',
            created_at    INTEGER NOT NULL,
            last_seen_at  INTEGER NOT NULL,
            UNIQUE (user_id, fingerprint)
        );

        CREATE INDEX IF NOT EXISTS ix_devices_user ON devices(user_id);

        CREATE TABLE IF NOT EXISTS usage_monthly (
            user_id  TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            month    TEXT NOT NULL,
            chars    INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (user_id, month)
        );

        CREATE TABLE IF NOT EXISTS usage_daily (
            device_id TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            day       TEXT NOT NULL,
            chars     INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (device_id, day)
        );

        CREATE TABLE IF NOT EXISTS quota_reservations (
            id TEXT PRIMARY KEY,
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            device_id TEXT NOT NULL REFERENCES devices(id) ON DELETE CASCADE,
            month TEXT NOT NULL,
            day TEXT NOT NULL,
            chars INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_quota_reservations_month ON quota_reservations(user_id, month);
        CREATE INDEX IF NOT EXISTS ix_quota_reservations_day ON quota_reservations(device_id, day);

        CREATE TABLE IF NOT EXISTS gateway_dispatches (
            id TEXT PRIMARY KEY,
            operation_key TEXT UNIQUE,
            source TEXT NOT NULL,
            estimated_cost_micros INTEGER NOT NULL,
            started_at INTEGER NOT NULL,
            recover_after INTEGER NOT NULL,
            state TEXT NOT NULL,
            upstream_request_id TEXT,
            resolved_cost_micros INTEGER,
            completed_at INTEGER
        );
        CREATE INDEX IF NOT EXISTS ix_gateway_dispatches_pending
            ON gateway_dispatches(started_at, id) WHERE state = 'pending';
        CREATE INDEX IF NOT EXISTS ix_gateway_dispatches_pending_source
            ON gateway_dispatches(source, started_at) WHERE state = 'pending';
        CREATE INDEX IF NOT EXISTS ix_gateway_dispatches_sending
            ON gateway_dispatches(source, recover_after, started_at) WHERE state = 'sending';
        CREATE INDEX IF NOT EXISTS ix_gateway_dispatches_completed
            ON gateway_dispatches(completed_at) WHERE completed_at IS NOT NULL;

        CREATE TABLE IF NOT EXISTS usage_events (
            id         INTEGER PRIMARY KEY AUTOINCREMENT,
            user_id    TEXT NOT NULL,
            device_id  TEXT NOT NULL,
            model      TEXT NOT NULL DEFAULT '',
            chars      INTEGER NOT NULL,
            tokens_in  INTEGER NOT NULL DEFAULT 0,
            tokens_out INTEGER NOT NULL DEFAULT 0,
            cost_micros INTEGER NOT NULL DEFAULT 0,
            source     TEXT NOT NULL DEFAULT 'gateway',
            created_at INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_usage_events_user_time ON usage_events(user_id, created_at);

        CREATE TABLE IF NOT EXISTS refresh_tokens (
            id         TEXT PRIMARY KEY,
            user_id    TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            device_id  TEXT,
            token_hash TEXT NOT NULL UNIQUE,
            created_at INTEGER NOT NULL,
            expires_at INTEGER NOT NULL,
            revoked_at INTEGER
        );

        CREATE INDEX IF NOT EXISTS ix_refresh_tokens_user ON refresh_tokens(user_id);

        CREATE TABLE IF NOT EXISTS email_verifications (
            email        TEXT PRIMARY KEY,
            code_hash    TEXT NOT NULL,
            expires_at   INTEGER NOT NULL,
            attempts     INTEGER NOT NULL DEFAULT 0,
            last_sent_at INTEGER NOT NULL,
            purpose      TEXT NOT NULL DEFAULT 'register'
        );

        CREATE TABLE IF NOT EXISTS notes (
            id          TEXT PRIMARY KEY,
            user_id     TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            kind        TEXT NOT NULL,
            source_text TEXT NOT NULL,
            target_text TEXT NOT NULL,
            source_lang TEXT NOT NULL DEFAULT 'auto',
            target_lang TEXT NOT NULL DEFAULT 'auto',
            model       TEXT NOT NULL DEFAULT '',
            origin_app  TEXT NOT NULL DEFAULT '',
            note        TEXT NOT NULL DEFAULT '',
            created_at  INTEGER NOT NULL,
            updated_at  INTEGER NOT NULL,
            deleted_at  INTEGER,
            stage       INTEGER NOT NULL DEFAULT 0,
            due_at      INTEGER NOT NULL DEFAULT 0,
            last_grade  TEXT NOT NULL DEFAULT '',
            review_count INTEGER NOT NULL DEFAULT 0,
            lapses      INTEGER NOT NULL DEFAULT 0,
            reviewed_at INTEGER NOT NULL DEFAULT 0,
            dictionary_json TEXT NOT NULL DEFAULT '',
            first_reviewed_at INTEGER NOT NULL DEFAULT 0
        );

        CREATE INDEX IF NOT EXISTS ix_notes_user_kind ON notes(user_id, kind, created_at DESC);
        CREATE INDEX IF NOT EXISTS ix_notes_user_live ON notes(user_id, deleted_at);

        CREATE TABLE IF NOT EXISTS redeem_codes (
            code        TEXT PRIMARY KEY,
            plan        INTEGER NOT NULL,
            days        INTEGER NOT NULL,
            note        TEXT NOT NULL DEFAULT '',
            created_at  INTEGER NOT NULL,
            redeemed_by TEXT REFERENCES users(id) ON DELETE SET NULL,
            redeemed_at INTEGER,
            revoked_at  INTEGER
        );

        CREATE INDEX IF NOT EXISTS ix_redeem_codes_redeemed ON redeem_codes(redeemed_at);

        CREATE TABLE IF NOT EXISTS orders (
            id              TEXT PRIMARY KEY,
            user_id         TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            plan            INTEGER NOT NULL,
            cycle           TEXT NOT NULL,
            days            INTEGER NOT NULL,
            amount_cents    INTEGER NOT NULL,
            status          TEXT NOT NULL DEFAULT 'pending_payment',
            payment_method  TEXT NOT NULL DEFAULT '',
            payment_ref     TEXT NOT NULL DEFAULT '',
            created_at      INTEGER NOT NULL,
            submitted_at    INTEGER,
            confirmed_at    INTEGER,
            cancelled_at    INTEGER,
            cancel_reason   TEXT NOT NULL DEFAULT ''
        );

        CREATE INDEX IF NOT EXISTS ix_orders_user_time ON orders(user_id, created_at DESC);
        CREATE INDEX IF NOT EXISTS ix_orders_status_time ON orders(status, created_at);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_orders_payment_ref
            ON orders(payment_ref) WHERE payment_ref <> '';
        CREATE UNIQUE INDEX IF NOT EXISTS ux_orders_active_user
            ON orders(user_id) WHERE status IN ('pending_payment', 'pending_review');
        """;
}
