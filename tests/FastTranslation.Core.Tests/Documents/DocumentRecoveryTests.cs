using System.Collections.Concurrent;
using FastTranslation.Core.Documents;
using Xunit;

namespace FastTranslation.Core.Tests.Documents;

public sealed class DocumentRecoveryTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("ft-recovery-").FullName;
    private readonly ConcurrentQueue<DocumentJobResult> _results = new();
    private readonly ConcurrentQueue<string> _errors = new();

    private DocumentTranslationCoordinator Build(Func<string, Task<string>> translate,
        Action<int>? completed = null, string? checkpoints = null) =>
        new(format => format == DocumentFormat.Docx ? new DocxDocumentTranslator() : new TextDocumentTranslator(format),
            (text, _, _) => translate(text), () => _directory, _results.Enqueue, _errors.Enqueue,
            (_, done, _) => completed?.Invoke(done), checkpoints ?? _directory);

    private string Source(string name, string text = "原文")
    {
        var path = Path.Combine(_directory, name);
        if (name.EndsWith(".docx", StringComparison.Ordinal))
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Documents", "Fixtures", "sample.docx"), path);
        else File.WriteAllText(path, text);
        return path;
    }

    [Theory]
    [InlineData("txt")]
    [InlineData("md")]
    [InlineData("docx")]
    public async Task Exports_keep_existing_and_concurrent_outputs(string extension)
    {
        var source = Source("report." + extension);
        var previous = Path.Combine(_directory, "report.en." + extension);
        await File.WriteAllTextAsync(previous, "手工精修");
        var one = Build(Task.FromResult);
        var two = Build(Task.FromResult);
        await Task.WhenAll(one.RunAsync(source, "en", null, default), two.RunAsync(source, "en", null, default));

        Assert.Equal("手工精修", await File.ReadAllTextAsync(previous));
        Assert.Empty(_errors);
        Assert.Equal(new[] { $"report.en (2).{extension}", $"report.en (3).{extension}" },
            _results.Select(item => Path.GetFileName(item.OutputPath)).Order());
        Assert.All(_results, result => Assert.True(File.Exists(result.OutputPath)));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Theory]
    [InlineData("txt")]
    [InlineData("docx")]
    public async Task A_changed_source_cannot_receive_old_paragraphs(string extension)
    {
        var path = Source("edited." + extension);
        var edits = 0;
        await Build(text =>
        {
            if (Interlocked.Increment(ref edits) == 1)
            {
                if (extension == "docx")
                {
                    using var archive = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Update);
                    archive.CreateEntry("new-version.txt");
                }
                else File.WriteAllText(path, "编辑后增加了一段\n\n下一段");
            }
            return Task.FromResult(text);
        }).RunAsync(path, "en", null, default);

        Assert.Empty(_results);
        Assert.Contains("原文件", Assert.Single(_errors), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_directory, "edited.en." + extension)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_late_checkpoint_never_belongs_to_the_replacement_file(bool keepMetadata)
    {
        var source = Source("draft.txt", "甲稿");
        var stamp = File.GetLastWriteTimeUtc(source);
        using var stop = new CancellationTokenSource();
        await Build(_ =>
        {
            File.WriteAllText(source, "乙稿");
            File.SetLastWriteTimeUtc(source, keepMetadata ? stamp : stamp.AddMinutes(2));
            return Task.FromResult("A");
        }, done => { if (done == 1) stop.Cancel(); }).RunAsync(source, "en", null, stop.Token);

        var requests = new List<string>();
        await Build(text => { requests.Add(text); return Task.FromResult("B"); }).RunAsync(source, "en", null, default);
        Assert.Equal("乙稿", Assert.Single(requests));
        Assert.Equal("B\n", await File.ReadAllTextAsync(Assert.Single(_results).OutputPath));
        Assert.Empty(_errors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interruption_flushes_all_completed_units_before_returning(bool exhausted)
    {
        var source = Source("retry.txt", "甲段\n\n101\n\n乙段\n\n202\n\n剩余");
        using var stop = new CancellationTokenSource();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Build(async text =>
        {
            if (text != "剩余") return text + "完成";
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (exhausted) throw new QuotaExhaustedException("月度额度不足");
            throw new OperationCanceledException(stop.Token);
        }, count =>
        {
            if (count != 2) return;
            if (!exhausted) stop.Cancel();
            completed.TrySetResult();
        }).RunAsync(source, "en", null, stop.Token);

        Assert.Empty(_results);
        if (exhausted) Assert.Contains("月度额度不足", Assert.Single(_errors), StringComparison.Ordinal);
        else Assert.Empty(_errors);
        var retry = new ConcurrentQueue<string>();
        await Build(text => { retry.Enqueue(text); return Task.FromResult("补译"); })
            .RunAsync(source, "en", null, default);
        Assert.Equal("剩余", Assert.Single(retry));
        Assert.Equal("甲段完成\n\n101\n\n乙段完成\n\n202\n\n补译\n",
            await File.ReadAllTextAsync(Assert.Single(_results).OutputPath));
    }

    [Fact]
    public async Task Failed_checkpoint_does_not_claim_that_paid_segments_were_saved()
    {
        var source = Source("bad-save.txt", "甲段\n\n101\n\n剩余");
        var blocked = Source("occupied.txt");
        await Build(text => text == "剩余" ? throw new QuotaExhaustedException("额度不足") : Task.FromResult(text),
            checkpoints: blocked).RunAsync(source, "en", null, default);
        Assert.Contains("未能保存", Assert.Single(_errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Split_unit_keeps_the_paid_half_on_quota_exhaustion()
    {
        var source = Source("split.txt", "左半\n\n右半");
        await Build(text => text switch
        {
            "左半" => Task.FromResult("译完"),
            "右半" => throw new QuotaExhaustedException("额度不足"),
            _ => throw new IOException("整包失败后拆分"),
        }).RunAsync(source, "en", null, default);
        Assert.Empty(_results);
        Assert.Contains("额度不足", Assert.Single(_errors), StringComparison.Ordinal);
        var retry = new List<string>();
        await Build(text => { retry.Add(text); return Task.FromResult("补译"); }).RunAsync(source, "en", 2, default);
        Assert.Equal("右半", Assert.Single(retry));
        Assert.Equal("译完\n\n补译\n", await File.ReadAllTextAsync(Assert.Single(_results).OutputPath));
    }

    [Fact]
    public async Task A_failed_export_reuses_every_finished_unit_on_retry()
    {
        var source = Source("locked.txt", "第一段\n\n101\n\n第二段");
        var file = Source("occupied");
        var blocked = new DocumentTranslationCoordinator(format => new TextDocumentTranslator(format),
            (text, _, _) => Task.FromResult(text), () => file, _results.Enqueue, _errors.Enqueue, (_, _, _) => { }, _directory);
        await blocked.RunAsync(source, "en", null, default);
        Assert.Empty(_results);
        Assert.Single(_errors);
        var sent = 0;
        await Build(text => { sent++; return Task.FromResult(text); }).RunAsync(source, "en", 0, default);
        Assert.Equal(0, sent);
        Assert.True(File.Exists(Assert.Single(_results).OutputPath));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("incomplete")]
    [InlineData("other-language")]
    [InlineData("source-changed")]
    [InlineData("other-account")]
    [InlineData("valid")]
    public async Task Retry_sends_only_failed_segments_of_the_same_job(string scenario)
    {
        var path = Source("partial.txt", "第一段\n\n101\n\n第二段\n\n202\n\n补译段");
        await Build(text => text == "补译段" ? throw new GatewayResultUnavailableException("no reply")
            : Task.FromResult(text + "译完")).RunAsync(path, "en", null, default);
        var previous = Assert.Single(_results);
        Assert.Single(previous.Failed);
        var checkpoint = Assert.Single(Directory.GetFiles(_directory, "*.json"));
        if (scenario == "missing") File.Delete(checkpoint);
        if (scenario == "corrupt") await File.WriteAllTextAsync(checkpoint, "{");
        if (scenario == "incomplete")
        {
            var payload = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(checkpoint))!;
            payload["segments"]!.AsArray().RemoveAt(0);
            await File.WriteAllTextAsync(checkpoint, payload.ToJsonString());
        }
        if (scenario == "source-changed") await File.AppendAllTextAsync(path, "变更");
        var target = scenario == "other-language" ? "fr" : "en";
        var scope = scenario == "other-account" ? Path.Combine(_directory, "another") : _directory;
        var sent = new ConcurrentQueue<string>();
        var retry = Build(text => { sent.Enqueue(text); return Task.FromResult("完成"); }, checkpoints: scope);
        await retry.RetryAsync(path, target, null, previous, default);
        if (scenario == "valid")
        {
            Assert.Equal("补译段", Assert.Single(sent));
            Assert.Empty(_errors);
            Assert.Equal(2, _results.Count);
        }
        else
        {
            Assert.Empty(sent);
            Assert.Contains("重试", Assert.Single(_errors), StringComparison.Ordinal);
            Assert.Single(_results);
        }
    }

    [Fact]
    public async Task Unwritable_checkpoint_is_throttled_but_final_flush_still_retries()
    {
        var source = Source("pending.txt");
        var blocked = Source("blocked");
        var segments = Enumerable.Range(1, 3)
            .Select(i => new DocumentSegment(i, $"line{i}", "原文", null, SegmentStatus.Pending)).ToArray();
        var job = new DocumentJob(source, "pending.en.txt", "en", segments, blocked);
        var errors = new List<string>();
        var saves = new DocumentCheckpoints(job, errors.Add);
        foreach (var segment in segments)
            await saves.RecordAsync([segment with { Target = "done", Status = SegmentStatus.Done }]);

        Assert.Single(errors);
        File.Delete(blocked);
        Assert.True(await saves.FlushAsync());
        Assert.True(await job.TryRestoreCheckpointAsync(default));
        Assert.All(job.Segments, item => Assert.Equal("done", item.Target));
    }

    [Theory]
    [InlineData("unwritable")]
    [InlineData("rolled-back")]
    [InlineData("saved")]
    public async Task Repeated_retry_cannot_resend_a_paid_unit_after_interruption(string scenario)
    {
        var path = Source("repeated.txt", "甲段\n\n101\n\n乙段\n\n202\n\n丙段");
        await Build(text => text == "甲段" ? Task.FromResult("完成") :
            throw new GatewayResultUnavailableException("no reply")).RunAsync(path, "en", null, default);
        var previous = Assert.Single(_results);
        var checkpoint = Assert.Single(Directory.GetFiles(_directory, "*.json"));
        Assert.True(previous.CanRetry);
        var copy = checkpoint + ".previous";
        File.Copy(checkpoint, copy);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Build(async text =>
        {
            if (text == "乙段")
            {
                // 读取旧进度后模拟磁盘拒绝替换该文件，保留上一次仍然可读的旧内容。
                if (scenario == "unwritable")
                {
                    File.Delete(checkpoint);
                    Directory.CreateDirectory(checkpoint);
                }
                return "乙段已译";
            }
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            throw new QuotaExhaustedException("额度不足");
        }, count => { if (count == 2) completed.TrySetResult(); }).RetryAsync(path, "en", null, previous, default);

        var error = Assert.Single(_errors);
        if (scenario == "unwritable")
        {
            Assert.Contains("未能保存", error, StringComparison.Ordinal);
            Assert.False(previous.CanRetry);
            Directory.Delete(checkpoint);
        }
        else Assert.True(previous.CanRetry);
        if (scenario != "saved") File.Move(copy, checkpoint, overwrite: true);
        var sent = new ConcurrentQueue<string>();
        await Build(text => { sent.Enqueue(text); return Task.FromResult("完成"); })
            .RetryAsync(path, "en", null, previous, default);
        if (scenario == "saved")
        {
            Assert.Equal("丙段", Assert.Single(sent));
            Assert.False(previous.CanRetry);
            Assert.Equal(2, _results.Count);
            return;
        }
        Assert.Empty(sent);
        Assert.Single(_results);
    }

    public void Dispose() => Directory.Delete(_directory, true);
}
