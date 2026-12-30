using FastTranslation.Server.Domain;
using FastTranslation.Server.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class ServerDatabaseLifecycleTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "ft-server-tests", Guid.NewGuid().ToString("N") + ".db");
    private readonly ManualTimeProvider _clock = new(1_800_000_000);

    public void Dispose() => TestDatabase.Cleanup(_path);

    [Fact]
    public void Cleanup_retries_only_the_busy_database_sidecar()
    {
        var attempts = new List<string>();
        TestDatabase.DeleteDatabaseFiles(_path, file =>
        {
            attempts.Add(file);
            if (file == _path + "-shm" && attempts.Count == 3) throw new UnauthorizedAccessException();
        });
        Assert.Equal(new[] { _path, _path + "-wal", _path + "-shm", _path + "-shm" }, attempts);
    }

    [Fact]
    public void Cleanup_releases_a_connection_returned_after_the_first_pool_clear()
    {
        var database = new ServerDatabase(_path, _clock);
        database.Initialize();
        var first = true;
        TestDatabase.DeleteDatabaseFiles(_path, file =>
        {
            if (first)
            {
                first = false;
                using var late = database.Open();
                throw new IOException("busy");
            }
            File.Delete(file);
        });
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void Cleanup_surfaces_persistent_access_errors_before_removing_sidecars()
    {
        var attempts = 0;
        Assert.Throws<UnauthorizedAccessException>(() => TestDatabase.DeleteDatabaseFiles(_path, file =>
        {
            Assert.Equal(_path, file);
            attempts++;
            throw new UnauthorizedAccessException();
        }));
        Assert.InRange(attempts, 2, 6);
    }

    [Fact]
    public void A_failed_daily_backfill_can_be_retried_without_losing_or_double_counting_usage()
    {
        var database = new ServerDatabase(_path, _clock);
        // 模拟不完整的流水表：可以建索引，但缺少回填日账需要的输出列。
        Execute(database, """
            CREATE TABLE usage_events (
                id INTEGER PRIMARY KEY, user_id TEXT NOT NULL, device_id TEXT NOT NULL,
                model TEXT NOT NULL, chars INTEGER NOT NULL, tokens_in INTEGER NOT NULL,
                source TEXT NOT NULL, created_at INTEGER NOT NULL);
            INSERT INTO usage_events VALUES (1, 'sample', 'device', 'fixture', 11, 2, 'gateway', 1800000000);
            """);
        var failure = Assert.Throws<SqliteException>(database.Initialize);
        Assert.Contains("tokens_out", failure.Message, StringComparison.Ordinal);

        // 只修复缺列，不删除汇总表；失败事务若遗留半张表，下一次启动就会失败。
        Execute(database, "ALTER TABLE usage_events ADD COLUMN tokens_out INTEGER NOT NULL DEFAULT 0");
        var repaired = Reopen(database);
        var accounts = new AccountStore(repaired);
        Assert.Equal((1L, 11L, 2L, 0L, 0L), accounts.ReadUsageTotals(0));
        var (user, device) = Register(accounts);
        Assert.True(accounts.RecordUsage(user, device, 7, "fixture", 3, 4, 5, _clock.Unix, "gateway"));

        var restarted = new AccountStore(Reopen(repaired));
        Assert.Equal((2L, 18L, 5L, 4L, 5L), restarted.ReadUsageTotals(0));
    }

    [Fact]
    public void Failed_restart_recovery_rolls_back_quota_release_and_can_be_retried()
    {
        var database = new ServerDatabase(_path, _clock);
        database.Initialize();
        var accounts = new AccountStore(database);
        var (user, device) = Register(accounts);
        Assert.True(accounts.TryReserveQuota(user, device, 1, PlanTier.Free, out var first).Allowed);
        Assert.True(accounts.TryReserveQuota(user, device, 1, PlanTier.Free, out var second).Allowed);
        var ledger = new GatewaySettlementStore(database, new GatewayOptions());
        Assert.True(ledger.TryBegin(Guid.NewGuid(), null, "gateway", 12));

        // 故障注入在最后一步，确保前面已经释放的预留随整笔事务回滚。
        Execute(database, """
            CREATE TRIGGER interrupt_recovery BEFORE UPDATE OF state ON gateway_dispatches
            WHEN NEW.state = 'pending' BEGIN SELECT RAISE(ABORT, 'interrupted'); END;
            """);
        Assert.Throws<SqliteException>(database.RecoverQuotaReservations);
        Assert.Equal((0L, 0L, 12L), accounts.ReadTodayCosts("gateway"));
        Assert.True(accounts.RecordUsage(user, device, 1, "fixture", 1, 1, 3, _clock.Unix, "gateway", first));

        Execute(database, "DROP TRIGGER interrupt_recovery");
        var restarted = Reopen(database);
        restarted.RecoverQuotaReservations();
        restarted.RecoverQuotaReservations();
        var recovered = new AccountStore(restarted);
        Assert.False(recovered.RecordUsage(user, device, 1, "fixture", 1, 1, 3, _clock.Unix, "gateway", second));
        Assert.Equal((3L, 12L, 0L), recovered.ReadTodayCosts("gateway"));
        Assert.Equal(1, recovered.ReadUsage(user, device).MonthlyChars);
    }

    private ServerDatabase Reopen(ServerDatabase database)
    {
        TestDatabase.ClearPool(database);
        var reopened = new ServerDatabase(_path, _clock);
        reopened.Initialize();
        return reopened;
    }

    private static (Guid User, Guid Device) Register(AccountStore accounts)
    {
        var user = accounts.CreateUser("lifecycle@example.com", "fixture", PlanTier.Free);
        var device = Assert.IsType<DeviceRecord>(accounts.RegisterDevice(user.Id, "sample-device", "pc").Device);
        return (user.Id, device.Id);
    }

    private static void Execute(ServerDatabase database, string sql)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
