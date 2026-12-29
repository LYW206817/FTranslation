namespace FastTranslation.Server.Storage;

public sealed partial class ServerDatabase
{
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

        -- 只长期保留按日、来源、版本汇总的计数。短期收据不含账号或官网访客标识。
        CREATE TABLE IF NOT EXISTS distribution_daily (
            day TEXT NOT NULL, channel TEXT NOT NULL, version TEXT NOT NULL, metric TEXT NOT NULL,
            amount INTEGER NOT NULL, PRIMARY KEY (day,channel,version,metric)
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS distribution_receipts (
            digest BLOB NOT NULL, metric TEXT NOT NULL, channel TEXT NOT NULL, version TEXT NOT NULL,
            stamp INTEGER NOT NULL, PRIMARY KEY (digest,metric)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_distribution_expiry ON distribution_receipts(stamp);
        CREATE TABLE IF NOT EXISTS distribution_downloads (
            digest BLOB PRIMARY KEY, stamp INTEGER NOT NULL, version TEXT NOT NULL, group_key BLOB NOT NULL,
            size INTEGER NOT NULL DEFAULT 0, spans TEXT NOT NULL DEFAULT '', complete INTEGER NOT NULL DEFAULT 0
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_distribution_download_expiry ON distribution_downloads(stamp);
        CREATE INDEX IF NOT EXISTS ix_distribution_download_group ON distribution_downloads(group_key,complete);
        CREATE TABLE IF NOT EXISTS distribution_day_visitors (
            day TEXT NOT NULL, visitor BLOB NOT NULL, group_key BLOB NOT NULL, PRIMARY KEY(day,visitor)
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
