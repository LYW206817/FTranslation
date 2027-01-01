using Microsoft.Data.Sqlite;

namespace FastTranslation.Server.Storage;

/// <summary>
/// 掌管 SQLite 文件及其 schema。每次操作使用短生命周期的连接：SQLite 本身会串行化
/// 写入者，而连接池可以避免并发下反复出现“database is locked”。
/// </summary>
public sealed partial class ServerDatabase
{
    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly TimeProvider _time;
    private DatabaseActivity? _activity;

    /// <summary>解析数据库文件路径并准备父目录，建表由 Initialize 显式执行。</summary>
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

    /// <summary>当前 UTC 时间，单位为 Unix 秒。</summary>
    public long NowUnix => _time.GetUtcNow().ToUnixTimeSeconds();

    /// <summary>设备日账按 UTC 日期分桶，键格式为 yyyy-MM-dd。</summary>
    public string TodayKey => _time.GetUtcNow().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>返回已打开的短生命周期连接，由调用方释放。</summary>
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

    /// <summary>创建基础架构，并按依赖顺序为已有库补列、回填和建索引。可重复执行。</summary>
    public void Initialize()
    {
        using var connection = Open();
        ExecuteMigration(connection, Schema);

        // CREATE TABLE IF NOT EXISTS 永远不会给已有表加列，所以 v43 之后新增的每一列
        // 都需要在这里显式、幂等地 ALTER 一次。漏掉这一步会悄悄
        // 让生产库停留在旧结构上，随后下面的读取就会开始抛异常。
        EnsureColumn(connection, "users", "plan_expires_at", "INTEGER");
        EnsureColumn(connection, "usage_events", "cost_micros", "INTEGER NOT NULL DEFAULT 0");
        InitializeLedgers(connection);
        InitializeAccountQuota(connection);
        InitializeAccess(connection);
        InitializeReview(connection);
        InitializeExtensionStats(connection);

        // v120: 管理端的全局时间窗聚合（usage / 每日摘要）用不上
        // (user_id, created_at) 索引；单独建 created_at，避免 30 天扫描退化。
        ExecuteMigration(connection, "CREATE INDEX IF NOT EXISTS ix_usage_events_time ON usage_events(created_at)");
    }

    /// <summary>单实例重新启动后回收上一进程遗留的额度预留。</summary>
    public void RecoverQuotaReservations()
    {
        using var connection = Open();
        ExecuteLedgerTransaction(connection, RecoverAbandonedRequests);
    }
}
