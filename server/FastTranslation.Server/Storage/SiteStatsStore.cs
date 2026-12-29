using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace FastTranslation.Server.Storage;

internal sealed record SiteTotals(long Visitors, long Views, long Downloaders, long Downloads, long Intents,
    long Speech, long Full, long Copy);
internal sealed record SiteBreakdown(string Key, long Visitors, long Downloaders);
internal sealed record SiteTransfers(long Tracked, long? Started, long? Complete, long? CompletedVisitors);
internal sealed record SiteDay(DateOnly Day, SiteTotals? Totals, IReadOnlyList<SiteBreakdown> Sources,
    IReadOnlyList<SiteBreakdown> Devices, SiteTransfers? Transfer = null);
internal sealed record SiteReport(long AsOfUnix, long? FirstEventUnix, IReadOnlyList<SiteDay> Days);

/// <summary>官网日统计不关联账号。去重键只用于当天首次归因和首次下载，见管理台指标规格第七节。</summary>
internal static class SiteStatsStore
{
    private sealed record Bucket(string Source, string Device, SiteTotals Totals);

    private static DateOnly DayOf(long unix) => DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(unix)
        .ToOffset(AdminOverviewStore.BeijingOffset).DateTime);

    private static string Key(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static void Record(ServerDatabase database, Guid visitor, string source, string device, string kind,
        Guid? transfer = null, string? version = null)
    {
        using var connection = database.Open();
        // 先拿写锁再划日，防止午夜前排队的请求在清理后重新创建旧日去重键。
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var now = database.NowUnix;
        var day = Key(DayOf(now));
        var digest = SHA256.HashData(Encoding.ASCII.GetBytes($"{day}:{visitor:N}"));
        if (transfer is { } ticket && !DistributionStore.Click(command, ticket, version!, now, digest))
            return;

        command.Parameters.Clear();
        command.Parameters.AddWithValue("$day", day);
        command.Parameters.AddWithValue("$digest", digest);
        command.CommandText = """
            DELETE FROM site_visitors WHERE day < $day;
            DELETE FROM distribution_day_visitors WHERE day < $day;
            SELECT source, device, downloaded FROM site_visitors WHERE day=$day AND digest=$digest;
            """;
        var download = kind == "download";
        bool first;
        var downloaded = false;
        using (var reader = command.ExecuteReader())
        {
            first = !reader.Read();
            if (!first)
            {
                source = reader.GetString(0);
                device = reader.GetString(1);
                downloaded = reader.GetBoolean(2);
            }
        }

        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$device", device);
        command.Parameters.AddWithValue("$download", download);
        if (first || (download && !downloaded))
        {
            command.CommandText = """
                INSERT INTO site_visitors(day,digest,source,device,downloaded)
                VALUES($day,$digest,$source,$device,$download)
                ON CONFLICT(day,digest) DO UPDATE SET downloaded=1;
                """;
            command.ExecuteNonQuery();
        }

        Increment(command, now, first, download && !downloaded, kind);
        transaction.Commit();
    }

    private static void Increment(SqliteCommand command, long now, bool first, bool firstDownload, string kind)
    {
        command.Parameters.AddWithValue("$first", first);
        command.Parameters.AddWithValue("$firstDownload", firstDownload);
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$kind", kind);
        command.CommandText = """
            INSERT INTO site_daily(day,source,device,first_unix,visitors,views,downloaders,downloads,intents,speech,full,copy)
            VALUES($day,$source,$device,$now,$first,$kind='view',$firstDownload,$download,
                   $kind='intent',$kind='speech',$kind='full',$kind='copy')
            ON CONFLICT(day,source,device) DO UPDATE SET
                visitors=visitors+excluded.visitors, views=views+excluded.views,
                downloaders=downloaders+excluded.downloaders, downloads=downloads+excluded.downloads,
                intents=intents+excluded.intents, speech=speech+excluded.speech,
                full=full+excluded.full, copy=copy+excluded.copy;
            """;
        command.ExecuteNonQuery();
    }

    internal static SiteReport Read(ServerDatabase database, int? requestedDays)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT first_unix FROM site_daily ORDER BY day, first_unix LIMIT 1";
        var first = command.ExecuteScalar() as long?;
        var now = database.NowUnix;
        var today = DayOf(now);
        // “全部”由库内第一条上报决定起点，不允许调用方指定任意大的天数。
        var count = requestedDays ?? (first is null ? 1 : Math.Max(1, today.DayNumber - DayOf(first.Value).DayNumber + 1));
        var start = today.AddDays(1 - count);
        command.Parameters.AddWithValue("$start", Key(start));
        command.Parameters.AddWithValue("$today", Key(today));
        // 只读已汇总的固定分类，不把当日访客明细带进管理接口。
        command.CommandText = """
            SELECT day,source,device,visitors,views,downloaders,downloads,intents,speech,full,copy
            FROM site_daily WHERE day BETWEEN $start AND $today
            """;
        var rows = new Dictionary<string, List<Bucket>>(StringComparer.Ordinal);
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var key = reader.GetString(0);
                if (!rows.TryGetValue(key, out var list))
                    rows[key] = list = [];
                list.Add(new Bucket(reader.GetString(1), reader.GetString(2),
                    new SiteTotals(reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6),
                        reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9), reader.GetInt64(10))));
            }
        }
        var transfers = ReadTransfers(command);
        transaction.Commit();

        var days = new List<SiteDay>(count);
        for (var day = start; day <= today; day = day.AddDays(1))
        {
            days.Add(first is null || day < DayOf(first.Value)
                ? new SiteDay(day, null, [], [])
                : Summarize(day, rows.GetValueOrDefault(Key(day)) ?? []) with
                {
                    Transfer = transfers.GetValueOrDefault(Key(day)),
                });
        }
        return new SiteReport(now, first, days);
    }

    // 在同一读事务里取汇总。只收到点击、没有匹配过任何传输时，完成量未知。
    private static Dictionary<string, SiteTransfers> ReadTransfers(SqliteCommand command)
    {
        command.CommandText = """
            SELECT day,
              SUM(CASE WHEN metric='click' THEN amount ELSE 0 END),
              SUM(CASE WHEN metric='started' THEN amount ELSE 0 END),
              SUM(CASE WHEN metric='complete' THEN amount ELSE 0 END),
              SUM(CASE WHEN metric='completedVisitors' THEN amount ELSE 0 END)
            FROM distribution_daily
            WHERE channel='web' AND day BETWEEN $start AND $today GROUP BY day
            """;
        var result = new Dictionary<string, SiteTransfers>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var started = reader.GetInt64(2);
            result.Add(reader.GetString(0), started > 0
                ? new SiteTransfers(reader.GetInt64(1), started, reader.GetInt64(3), reader.GetInt64(4))
                : new SiteTransfers(reader.GetInt64(1), null, null, null));
        }
        return result;
    }

    private static SiteDay Summarize(DateOnly day, List<Bucket> rows)
    {
        var totals = new SiteTotals(rows.Sum(r => r.Totals.Visitors), rows.Sum(r => r.Totals.Views),
            rows.Sum(r => r.Totals.Downloaders), rows.Sum(r => r.Totals.Downloads), rows.Sum(r => r.Totals.Intents),
            rows.Sum(r => r.Totals.Speech), rows.Sum(r => r.Totals.Full), rows.Sum(r => r.Totals.Copy));
        return new SiteDay(day, totals, Group(r => r.Source), Group(r => r.Device));

        SiteBreakdown[] Group(Func<Bucket, string> key) => rows.GroupBy(key, StringComparer.Ordinal)
            .Select(g => new SiteBreakdown(g.Key, g.Sum(r => r.Totals.Visitors), g.Sum(r => r.Totals.Downloaders))).ToArray();
    }
}
