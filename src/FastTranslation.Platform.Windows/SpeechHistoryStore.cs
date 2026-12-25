using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FastTranslation.Core.Speech;

namespace FastTranslation.Platform.Windows;

/// <summary>使用与文件名相同的排序键，翻页无需保留前页明文或重新解密。</summary>
public readonly record struct SpeechHistoryCursor(Guid Id, DateTimeOffset StartedAt);

/// <summary>只返回当前页的文字摘要，损坏项不能挡住其他记录。</summary>
public sealed record SpeechHistoryResult(IReadOnlyList<SpeechRecordSummary> Items, bool HasMore, int Unreadable)
{
    public SpeechHistoryCursor? Next => HasMore && Items.Count > 0 ? new(Items[^1].Id, Items[^1].StartedAt) : null;
}

/// <summary>
/// 每次会话一个本机密文文件。按登录服务与账号隔离，标题、摘要与正文一同使用当前 Windows 用户的 DPAPI。
/// 不经过账号同步、词典、翻译缓存或日志。文件名只含排序时间和记录编号。
/// </summary>
public sealed class SpeechHistoryStore
{
    private const string Extension = ".fttext";
    private readonly string _directory;
    private readonly byte[] _scope;
    private readonly object _writeGate = new();

    public SpeechHistoryStore(string server, Guid accountId, string? root = null)
    {
        if (accountId == Guid.Empty) throw new ArgumentException("A valid account ID is required.", nameof(accountId));
        var authority = new Uri(server, UriKind.Absolute).GetLeftPart(UriPartial.Path).TrimEnd('/');
        _scope = SHA256.HashData(Encoding.UTF8.GetBytes($"FT.Speech.1|{authority}|{accountId:N}"));
        _directory = Path.Combine(root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastTranslation"),
            "SpeechHistory", Convert.ToHexString(_scope));
    }

    /// <summary>按时间倒序从游标之后读取，遇到下一条匹配记录即停止。新搜索从空游标开始。</summary>
    public Task<SpeechHistoryResult> FindAsync(string query, SpeechHistoryCursor? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var boundary = after is { } cursor ? FileFor(cursor.Id, cursor.StartedAt) : null;
        return Task.Run(() => Find(query.Trim(), boundary, limit, cancellationToken), cancellationToken);
    }

    public Task<SpeechRecord> ReadAsync(SpeechRecordSummary summary, CancellationToken cancellationToken) =>
        Task.Run(() => Read(FileFor(summary.Id, summary.StartedAt)), cancellationToken);

    public Task SaveAsync(SpeechRecord record, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            if (record.Lines.Count == 0) return;
            lock (_writeGate) Write(record, false, cancellationToken);
        }, cancellationToken);

    /// <summary>等待本轮尾句和前一轮写入。关闭保存可撤销尚未落盘的本轮，空记录返回 false。</summary>
    public async Task<bool> SaveAfterAsync(SpeechHistorySession session, Task ending, CancellationToken cancellationToken)
    {
        await ending.ConfigureAwait(false);
        var record = await Task.Run(session.Complete, cancellationToken).ConfigureAwait(false);
        if (record is null) return false;
        await SaveAsync(record, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public Task RenameAsync(SpeechRecordSummary summary, string title, CancellationToken cancellationToken)
    {
        title = title.Trim();
        if (title.Length is 0 or > SpeechRecord.MaxTitleLength || title.Contains('\r') || title.Contains('\n'))
            throw new ArgumentException("Invalid speech record title.", nameof(title));
        return Task.Run(() =>
        {
            lock (_writeGate)
            {
                var record = Read(FileFor(summary.Id, summary.StartedAt));
                Write(record with { Title = title }, true, cancellationToken);
            }
        }, cancellationToken);
    }

    public Task DeleteAsync(SpeechRecordSummary summary, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            lock (_writeGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Delete(FileFor(summary.Id, summary.StartedAt));
            }
        }, cancellationToken);

    private SpeechHistoryResult Find(string query, string? boundary, int limit, CancellationToken cancellationToken)
    {
        var page = new List<SpeechRecordSummary>();
        if (!Directory.Exists(_directory)) return new(page, false, 0);
        var unreadable = 0;
        var files = Directory.EnumerateFiles(_directory, "*" + Extension);
        if (boundary is not null) files = files.Where(file => string.CompareOrdinal(file, boundary) < 0);
        foreach (var file in files.OrderDescending(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var record = Read(file);
                if (query.Length != 0 && !record.Matches(query)) continue;
                if (page.Count == limit) return new(page, true, unreadable);
                page.Add(record.Summary(query));
            }
            catch (FileNotFoundException) { /* 并发删除 */ }
            catch (Exception ex) when (ex is CryptographicException or JsonException or IOException
                                       or UnauthorizedAccessException or InvalidDataException)
            {
                unreadable++;
            }
        }
        return new(page, false, unreadable);
    }

    private SpeechRecord Read(string file)
    {
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(file), _scope, DataProtectionScope.CurrentUser);
        try
        {
            var record = JsonSerializer.Deserialize<SpeechRecord>(bytes);
            if (record is not { Lines.Count: > 0 } || string.IsNullOrWhiteSpace(record.Title)
                || string.IsNullOrWhiteSpace(record.TargetLanguage)
                || record.Lines.Any(line => line?.Source is null || line.Target is null)
                || !string.Equals(file, FileFor(record.Id, record.StartedAt), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid local speech record.");
            return record;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void Write(SpeechRecord record, bool replace, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(bytes, _scope, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(bytes); }

        Directory.CreateDirectory(_directory);
        var path = FileFor(record.Id, record.StartedAt);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, encrypted);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, replace);
        }
        finally { File.Delete(temporary); }
    }

    private string FileFor(Guid id, DateTimeOffset startedAt) => Path.Combine(_directory,
        string.Create(CultureInfo.InvariantCulture, $"{startedAt.UtcTicks:D19}-{id:N}{Extension}"));
}
