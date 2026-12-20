using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace FastTranslation.Server.Storage;

public sealed partial class ServerDatabase
{
    private void InitializeLedgers(SqliteConnection connection)
    {
        ExecuteLedgerTransaction(connection, InitializeDailyCosts);
        ExecuteLedgerTransaction(connection, command => InitializeOrderPaymentReferences(connection, command));

        // v221：历史确认没有区分实收和测试，不能从标价推断；只承诺启用后首个完整北京日起的日账。
        // 先独立补列，再原子建立覆盖起点和统计触发器。
        EnsureColumn(connection, "orders", "receipt_kind", "TEXT CHECK (receipt_kind IN ('paid', 'test'))");
        ExecuteLedgerTransaction(connection, InitializeOrderReceipts);
    }

    // 每项独立提交，失败时由事务释放回滚当前项；重启可跳过已成功的回填。
    private static void ExecuteLedgerTransaction(SqliteConnection connection, Action<SqliteCommand> apply)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        apply(command);
        transaction.Commit();
    }

    private static void RecoverAbandonedRequests(SqliteCommand command)
    {
        // v198: 单实例启动前没有活跃请求，所有存量凭据都已失去所有者。旧列也清理，便于回退。
        command.CommandText = """
            DELETE FROM quota_reservations;
            UPDATE usage_monthly SET reserved = 0 WHERE reserved > 0;
            UPDATE usage_daily SET reserved = 0 WHERE reserved > 0;
            UPDATE gateway_dispatches SET state = 'pending' WHERE state = 'sending';
            """;
        command.ExecuteNonQuery();
    }

    private static void InitializeDailyCosts(SqliteCommand command)
    {
        command.CommandText = """
            SELECT 1 FROM sqlite_schema WHERE type = 'trigger' AND name = 'record_gateway_daily_cost'
            """;
        if (command.ExecuteScalar() is not null) return;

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
    }

    internal static byte[] OrderPaymentDigest(SqliteConnection connection, SqliteTransaction transaction, string reference)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT secret FROM order_payment_identity WHERE id = 1";
        return HashPaymentReference(ReadPaymentSecret(command), reference);
    }

    // 旧单回填与新单去重必须使用同一份库内密钥和相同的字节编码。
    private static byte[] ReadPaymentSecret(SqliteCommand command) =>
        (byte[]?)command.ExecuteScalar()
        ?? throw new InvalidOperationException("Payment deduplication is not initialized.");

    private static byte[] HashPaymentReference(byte[] secret, string reference) =>
        HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(reference));

    private static void InitializeOrderPaymentReferences(SqliteConnection connection, SqliteCommand command)
    {
        // 专用随机密钥跟随数据库备份，重启或轮换登录签名密钥时仍能比对历史摘要。
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS order_payment_identity (
                id INTEGER PRIMARY KEY CHECK (id = 1), secret BLOB NOT NULL
            );
            INSERT OR IGNORE INTO order_payment_identity (id, secret) VALUES (1, randomblob(32));
            CREATE TABLE IF NOT EXISTS order_payment_references (digest BLOB PRIMARY KEY NOT NULL);
            SELECT secret FROM order_payment_identity WHERE id = 1;
            """;
        var secret = ReadPaymentSecret(command);
        connection.CreateFunction<string, byte[]>("order_payment_digest",
            reference => HashPaymentReference(secret, reference), isDeterministic: true);
        command.CommandText = """
            INSERT OR IGNORE INTO order_payment_references (digest)
            SELECT order_payment_digest(payment_ref) FROM orders WHERE payment_ref <> '';
            """;
        command.ExecuteNonQuery();
    }

    private void InitializeOrderReceipts(SqliteCommand command)
    {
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
    }
}
