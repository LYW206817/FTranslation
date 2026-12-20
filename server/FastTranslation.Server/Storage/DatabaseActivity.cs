using System.Data;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace FastTranslation.Server.Storage;

/// <summary>仅保留短窗内成功写入的时延样本和进程级计数，不保存 SQL 或参数。</summary>
internal sealed class DatabaseActivity
{
    private const int WindowSeconds = 60;
    private const int SampleLimit = 4096;
    private readonly Lock _gate = new();
    private readonly (long Second, long Count)[] _seconds = new (long, long)[WindowSeconds];
    private readonly Queue<(long Second, double Milliseconds)> _samples = new(SampleLimit);
    private readonly ServerDatabase _database;
    private readonly long _start;
    private long _waits;
    private long _lockFailures;
    private long _failures;

    internal DatabaseActivity(ServerDatabase database)
    {
        _database = database;
        _start = database.NowUnix;
    }

    internal SqliteConnection Open(string connectionString)
    {
        var connection = new ObservedConnection(connectionString, this);
        connection.Open();
        return connection;
    }

    private void Written(long started)
    {
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var now = _database.NowUnix;
        lock (_gate)
        {
            ref var bucket = ref _seconds[now % WindowSeconds];
            bucket = (now, bucket.Second == now ? bucket.Count + 1 : 1);
            if (_samples.Count == SampleLimit) _samples.Dequeue();
            _samples.Enqueue((now, elapsed));
        }
    }

    internal WriteActivity Read(long now)
    {
        double[] samples;
        long count;
        lock (_gate)
        {
            // 高峰只截断百分位的样本，吞吐量必须用完整秒桶，不能跟着截断。
            count = _seconds.Where(s => s.Second > now - WindowSeconds && s.Second <= now).Sum(s => s.Count);
            samples = _samples.Where(s => s.Second > now - WindowSeconds && s.Second <= now)
                .Select(s => s.Milliseconds).ToArray();
        }
        Array.Sort(samples);
        var seconds = Math.Clamp(now - _start, 1, WindowSeconds);
        double? p95 = samples.Length == 0 ? null : samples[(int)Math.Ceiling(samples.Length * 0.95) - 1];
        return new WriteActivity(seconds, count, count / (double)seconds, p95, samples.Length,
            Interlocked.Read(ref _waits), Interlocked.Read(ref _lockFailures), Interlocked.Read(ref _failures));
    }

    private sealed class ObservedConnection(string connectionString, DatabaseActivity activity)
        : SqliteConnection(connectionString)
    {
        private bool _waited;
        private long _started;
        private int _changes;

        public override void Open()
        {
            base.Open();
            // 驱动在内部重试 BUSY/LOCKED，最终成功时不会抛异常。只读取重试时的错误码，
            // 不展开语句、不替换 busy handler，也不改变驱动的超时和重试间隔。
            raw.sqlite3_profile(Handle, static (object state, utf8z _, long _) =>
            {
                var owner = (ObservedConnection)state;
                if (IsLocked(raw.sqlite3_errcode(owner.Handle))) owner._waited = true;
            }, this);
        }

        public override void Close()
        {
            // 物理连接会回池；回池前移除回调，避免后续租用者引用旧监控实例。
            if (Handle is { } handle)
                raw.sqlite3_profile(handle, (delegate_profile?)null, null);
            base.Close();
        }

        public override SqliteCommand CreateCommand() => new ObservedCommand(this)
        {
            Connection = this,
            CommandTimeout = DefaultTimeout,
            Transaction = Transaction
        };

        private static bool IsLocked(int code) => (code & 0xff) is raw.SQLITE_BUSY or raw.SQLITE_LOCKED;

        private void Started(bool inTransaction)
        {
            _waited = false;
            // 显式事务从 BEGIN 之前计时（包含拿写锁），多条语句只在最终 COMMIT 成功后记一次。
            if (inTransaction) return;
            _started = Stopwatch.GetTimestamp();
            _changes = raw.sqlite3_total_changes(Handle);
        }

        private void Finished(bool wasInTransaction, string sql, SqliteException? error)
        {
            var locked = error is not null && IsLocked(error.SqliteErrorCode);
            if (_waited || locked) Interlocked.Increment(ref activity._waits);
            if (locked) Interlocked.Increment(ref activity._lockFailures);
            if (error is not null)
            {
                Interlocked.Increment(ref activity._failures);
                return;
            }
            // total_changes 包含后来被回滚的行；只比较自动提交命令或真正提交的事务。
            if (raw.sqlite3_get_autocommit(Handle) != 0 && raw.sqlite3_total_changes(Handle) != _changes &&
                (!wasInTransaction || sql.AsSpan().TrimStart().StartsWith("COMMIT", StringComparison.OrdinalIgnoreCase)))
                activity.Written(_started);
        }

        private sealed class ObservedCommand(ObservedConnection owner) : SqliteCommand
        {
            public override SqliteDataReader ExecuteReader(CommandBehavior behavior)
            {
                if (Connection != owner || owner.State != ConnectionState.Open)
                    return base.ExecuteReader(behavior);

                var inTransaction = raw.sqlite3_get_autocommit(owner.Handle) == 0;
                owner.Started(inTransaction);
                try
                {
                    var reader = base.ExecuteReader(behavior);
                    owner.Finished(inTransaction, CommandText, null);
                    return reader;
                }
                catch (SqliteException error)
                {
                    owner.Finished(inTransaction, CommandText, error);
                    throw;
                }
            }
        }
    }
}
