namespace FastTranslation.Core.Documents;

/// <summary>
/// 一份作业只有一个断点写入者。翻译期间限频，所有单元退出后再补写尚未保存的成功段。
/// 写盘使用独立令牌，用户取消翻译时仍能保留已经付费的结果。
/// </summary>
internal sealed class DocumentCheckpoints(DocumentJob job, Action<string> log)
{
    private const int SaveIntervalMs = 10_000;
    private readonly Lock _gate = new();
    private readonly Dictionary<int, DocumentSegment> _completed = [];
    private bool _writing;
    private long? _lastAttemptAt;
    private int _savedCount;

    /// <summary>所有翻译回调结束后，用来从下一次补译允许的范围排除已成功的段。</summary>
    internal IEnumerable<int> CompletedIndices => _completed.Keys;

    internal async Task RecordAsync(IReadOnlyList<DocumentSegment> batch)
    {
        DocumentSegment[] snapshot;
        lock (_gate)
        {
            foreach (var segment in batch)
                if (segment.Status == SegmentStatus.Done) _completed[segment.Index] = segment;
            if (_writing || _completed.Count == _savedCount) return;
            if (_lastAttemptAt is { } saved && Environment.TickCount64 - saved < SaveIntervalMs) return;
            // 磁盘不可写时也限频，避免每个批次都重新复制整份快照并记日志。最终补写不受限。
            _lastAttemptAt = Environment.TickCount64;
            _writing = true;
            snapshot = [.. _completed.Values];
        }

        try
        {
            if (!await SaveAsync(snapshot).ConfigureAwait(false)) return;
            lock (_gate) _savedCount = snapshot.Length;
        }
        finally
        {
            lock (_gate) _writing = false;
        }
    }

    /// <summary>只能在所有翻译单元及其回调均退出后调用，避免旧快照最后落盘。</summary>
    internal Task<bool> FlushAsync() =>
        _completed.Count == _savedCount ? Task.FromResult(true) : SaveAsync(_completed.Values);

    private async Task<bool> SaveAsync(IEnumerable<DocumentSegment> completed)
    {
        try
        {
            var restored = job.Segments.Where(s => s.Status == SegmentStatus.Done);
            await job.SaveCheckpointAsync(restored.Concat(completed), CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            log($"document checkpoint: {error.GetType().Name}");
            return false;
        }
    }
}
