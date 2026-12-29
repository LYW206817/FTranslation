using System.Globalization;
using System.Security.Cryptography;
using FastTranslation.Server.Api;
using Microsoft.Data.Sqlite;

namespace FastTranslation.Server.Storage;

/// <summary>一张收据只属于一次操作。七天补报，额外留七天匹配乱序到达的安装与首次打开。</summary>
internal static class DistributionStore
{
    internal const long RetryWindow = 7 * 86_400;

    internal static DateOnly Day(long stamp) => DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(stamp)
        .ToOffset(AdminOverviewStore.BeijingOffset).DateTime);

    internal static void Record(ServerDatabase database, DistributionEvent e, long stamp)
    {
        using var connection = database.Open();
        using var tx = connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        Prune(cmd, database.NowUnix);
        Bind(cmd, e.Attempt, e.Channel, e.Version, stamp);
        cmd.Parameters.AddWithValue("$metric", e.Kind);
        if (Accept(cmd))
        {
            Count(cmd, stamp, e.Kind);
            if (e.Launch is not null) Count(cmd, stamp, e.Kind + "." + e.Launch);
            if (e.Kind is "installed" or "firstOpen") MatchOpening(cmd);
            if (e.Kind is "installed" or "setup") MatchSetup(cmd);
        }
        tx.Commit();
    }

    private static bool Accept(SqliteCommand cmd)
    {
        // 允许离线队列逆序抵达。不同渠道、版本和互斥的终态都不能复用同一张收据。
        cmd.CommandText = """
            INSERT OR IGNORE INTO distribution_receipts(digest, metric, channel, version, stamp)
            SELECT $key,$metric,$channel,$version,$stamp WHERE NOT EXISTS (
                SELECT 1 FROM distribution_receipts WHERE digest=$key AND (
                    channel<>$channel OR version<>$version OR
                    ($metric IN ('installed','firstOpen') AND metric IN ('failed','cancelled')) OR
                    ($metric IN ('failed','cancelled') AND metric IN ('installed','firstOpen','failed','cancelled')) OR
                    ($metric<>metric AND (metric='verified' OR $metric='verified'))))
            """;
        return cmd.ExecuteNonQuery() == 1;
    }

    // 这两个计数按入口日归属；只有一对事件中后到达的那个能走到这里并命中。
    private static void MatchOpening(SqliteCommand cmd)
    {
        cmd.CommandText = """
            SELECT i.stamp FROM distribution_receipts i JOIN distribution_receipts o ON i.digest=o.digest
            WHERE i.digest=$key AND i.metric='installed' AND o.metric='firstOpen'
              AND o.stamp>=i.stamp AND o.stamp<i.stamp+604800
            """;
        if (cmd.ExecuteScalar() is long at) Count(cmd, at, "opened7d");
    }

    private static void MatchSetup(SqliteCommand cmd)
    {
        cmd.CommandText = """
            SELECT s.stamp FROM distribution_receipts s JOIN distribution_receipts i ON i.digest=s.digest
            WHERE s.digest=$key AND s.metric='setup' AND i.metric='installed'
              AND i.stamp>=s.stamp AND i.stamp<s.stamp+86400
            """;
        if (cmd.ExecuteScalar() is long at) Count(cmd, at, "succeeded24h");
    }

    internal static bool Click(SqliteCommand cmd, Guid ticket, string version, long now, byte[] visitor)
    {
        Prune(cmd, now);
        Bind(cmd, ticket, "web", version, now);
        cmd.Parameters.AddWithValue("$day", Day(now).ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$visitor", visitor);
        // 随机组号只关联当天的下载收据。访客摘要隔日清除，迟到的 CDN 日志仍可按组去重。
        cmd.CommandText = """
            INSERT OR IGNORE INTO distribution_day_visitors(day,visitor,group_key) VALUES($day,$visitor,randomblob(16))
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = """
            INSERT OR IGNORE INTO distribution_downloads(digest,stamp,version,group_key)
            SELECT $key,$stamp,$version,group_key FROM distribution_day_visitors WHERE day=$day AND visitor=$visitor
            """;
        if (cmd.ExecuteNonQuery() != 1) return false;
        Count(cmd, now, "click");
        return true;
    }

    internal static object Import(ServerDatabase database, TransferBatch batch)
    {
        using var connection = database.Open();
        using var tx = connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        Prune(cmd, database.NowUnix);
        var matched = 0;
        var completed = 0;
        foreach (var group in batch.Parts.GroupBy(p => p.Ticket))
        {
            Bind(cmd, group.Key, "web", batch.Version, database.NowUnix);
            cmd.CommandText = """
                SELECT stamp, spans, size, complete FROM distribution_downloads
                WHERE digest=$key AND version=$version
                """;
            using var r = cmd.ExecuteReader();
            if (!r.Read() || (r.GetInt64(2) != 0 && r.GetInt64(2) != batch.Size)) continue;
            matched++;
            if (r.GetBoolean(3)) continue;
            var stamp = r.GetInt64(0);
            var old = r.GetString(1);
            r.Close();
            if (ApplyParts(cmd, stamp, old, group, batch.Size)) completed++;
        }
        tx.Commit();
        return new { matched, completed };
    }

    private static bool ApplyParts(SqliteCommand cmd, long stamp, string old, IEnumerable<TransferPart> parts, long size)
    {
        var spans = Merge(old, parts);
        // 限制异常碎片数，宁可留在未确定状态也不把有空洞的文件判为完整。
        if (spans.Count > 512) return false;
        var complete = spans.Count == 1 && spans[0] == (0L, size);
        var encoded = complete ? "" : string.Join(',', spans.Select(s => FormattableString.Invariant($"{s.Start}:{s.End}")));
        if (old == encoded && !complete) return false;
        cmd.Parameters.AddWithValue("$spans", encoded);
        cmd.Parameters.AddWithValue("$complete", complete);
        cmd.Parameters.AddWithValue("$size", size);
        cmd.CommandText = """
            UPDATE distribution_downloads SET size=$size,spans=$spans,complete=$complete WHERE digest=$key
            """;
        cmd.ExecuteNonQuery();
        if (old.Length == 0) Count(cmd, stamp, "started");
        if (complete)
        {
            Count(cmd, stamp, "complete");
            cmd.CommandText = """
                SELECT COUNT(*) FROM distribution_downloads
                WHERE group_key=(SELECT group_key FROM distribution_downloads WHERE digest=$key) AND complete=1
                """;
            if ((long)cmd.ExecuteScalar()! == 1L) Count(cmd, stamp, "completedVisitors");
        }
        return complete;
    }

    private static List<(long Start, long End)> Merge(string encoded, IEnumerable<TransferPart> parts)
    {
        var ranges = parts.Select(p => (Start: p.Start, End: p.Start + p.Bytes)).ToList();
        foreach (var span in encoded.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var numbers = span.Split(':');
            ranges.Add((long.Parse(numbers[0], CultureInfo.InvariantCulture),
                long.Parse(numbers[1], CultureInfo.InvariantCulture)));
        }
        var merged = new List<(long Start, long End)>();
        foreach (var span in ranges.OrderBy(r => r.Start))
        {
            if (merged.Count == 0 || span.Start > merged[^1].End) merged.Add(span);
            else merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, span.End));
        }
        return merged;
    }

    private static void Prune(SqliteCommand cmd, long now)
    {
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$events", now - 2 * RetryWindow - 300);
        // 同一天的收据整批过期，避免部分过期后第二次完整传输又增加一个人。
        var day = Day(now);
        cmd.Parameters.AddWithValue("$day", day.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$downloads", new DateTimeOffset(day.AddDays(-7).ToDateTime(TimeOnly.MinValue),
            AdminOverviewStore.BeijingOffset).ToUnixTimeSeconds());
        cmd.CommandText = """
            DELETE FROM distribution_day_visitors WHERE day<$day;
            DELETE FROM distribution_receipts WHERE stamp<$events;
            DELETE FROM distribution_downloads WHERE stamp<$downloads;
            """;
        cmd.ExecuteNonQuery();
    }

    private static void Bind(SqliteCommand cmd, Guid key, string channel, string version, long stamp)
    {
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$key", SHA256.HashData(key.ToByteArray()));
        cmd.Parameters.AddWithValue("$version", version);
        cmd.Parameters.AddWithValue("$channel", channel);
        cmd.Parameters.AddWithValue("$stamp", stamp);
    }

    private static void Count(SqliteCommand cmd, long stamp, string label)
    {
        if (cmd.Parameters.Contains("$day")) cmd.Parameters.RemoveAt("$day");
        if (cmd.Parameters.Contains("$metric")) cmd.Parameters.RemoveAt("$metric");
        cmd.Parameters.AddWithValue("$day", Day(stamp).ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$metric", label);
        cmd.CommandText = """
            INSERT INTO distribution_daily(day,channel,version,metric,amount) VALUES ($day,$channel,$version,$metric,1)
            ON CONFLICT(day,channel,version,metric) DO UPDATE SET amount=amount+1
            """;
        cmd.ExecuteNonQuery();
    }
}
