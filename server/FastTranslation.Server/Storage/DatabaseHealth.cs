using System.Text.Json;

namespace FastTranslation.Server.Storage;

/// <summary>成功写入按秒滚动；锁等待与语句失败是本次进程累计次数。</summary>
public sealed record WriteActivity(long WindowSeconds, long WriteCount, double WritesPerSecond,
    double? P95Milliseconds, int Samples, long LockWaits, long LockFailures, long Failures);

/// <summary>业务表与所属索引占用的页字节数。</summary>
public sealed record TableSpace(string Name, long Bytes);

/// <summary>同一北京日只保留最近的成功快照；缺少相邻日期时不推算日增长。</summary>
public sealed record BackupSample(DateOnly Day, long Unix, long Bytes, long? GrowthBytes);

/// <summary>容量与写入来自当前实例，历史与表分布只读备份脚本生成的汇总。</summary>
public sealed record DatabaseHealth(long AsOfUnix, long? FreeBytes, long? CapacityBytes, WriteActivity? Writes,
    IReadOnlyList<BackupSample> Backups, bool? BackupOverdue, IReadOnlyList<TableSpace>? Tables)
{
    private const int HistorySlots = 14;
    private const int MaxSummaryBytes = 64 * 1024;
    private const int BackupAlertSeconds = 36 * 3600;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private sealed record Snapshot(long Unix, long Bytes, TableSpace[]? Tables);

    internal static DatabaseHealth Read(string path, long now, WriteActivity? writes)
    {
        var (free, capacity) = Disk(path);
        // 生产摘要目录由备份任务维护，应用无须也不应获得备份原件的读取权限。
        var directory = path == "/var/lib/fasttranslation/fasttranslation.db"
            ? "/var/lib/fasttranslation-health" : path + ".health";
        var samples = new SortedDictionary<DateOnly, Snapshot>();
        for (var slot = 0; slot < HistorySlots; slot++)
        {
            var sample = Load(Path.Combine(directory, $"ft-db-{slot}.json"));
            if (sample is null || sample.Unix <= 0 || sample.Unix > now || sample.Bytes <= 0) continue;
            var day = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(sample.Unix)
                .ToOffset(AdminOverviewStore.BeijingOffset).DateTime);
            if (!samples.TryGetValue(day, out var other) || other.Unix < sample.Unix)
                samples[day] = sample;
        }

        var history = samples.Select(pair => new BackupSample(pair.Key, pair.Value.Unix, pair.Value.Bytes,
            samples.TryGetValue(pair.Key.AddDays(-1), out var prev) ? pair.Value.Bytes - prev.Bytes : null)).ToArray();
        var last = samples.Values.LastOrDefault();
        var tables = last?.Tables;
        if (tables is not { Length: > 0 } ||
            tables.Any(t => t is null || string.IsNullOrWhiteSpace(t.Name) || t.Name.Length > 80 ||
                t.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') || t.Bytes < 0))
            tables = null;
        return new DatabaseHealth(now, free, capacity, writes, history,
            last is null ? null : now - last.Unix > BackupAlertSeconds, tables);
    }

    private static Snapshot? Load(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > MaxSummaryBytes) return null;
            return JsonSerializer.Deserialize<Snapshot>(File.ReadAllBytes(path), JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 摘要缺失或损坏只影响这个采样点；不取备份文件兜底，也不能使网关诊断一起失效。
            return null;
        }
    }

    private static (long? Free, long? Capacity) Disk(string path)
    {
        try
        {
            // 取实际数据库目录；Linux 的 /var/lib 可能与根目录分开挂载。
            var disk = new DriveInfo(Path.GetDirectoryName(path) ?? path);
            return (disk.AvailableFreeSpace, disk.TotalSize);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 容量不可读不同于磁盘已满。
            return (null, null);
        }
    }
}
