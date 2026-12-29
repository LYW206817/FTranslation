using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace FastTranslation;

internal enum SpeechTrial { Baseline, NoFilter, LowerVad, MusicRecovery, Standard }
internal enum SpeechSide { Desktop, Gateway }
internal enum SpeechPoint
{
    Start, End, Capture, Sent, Received, Forwarded, Stream, Setup, Configured, Ready, Reconnect, Lost, Error,
    VadStart, VadStop, SourceDelta, SourceDone, TargetDelta, TargetDone, ResponseDone, Usage, ModelOther,
    SpeechFailed, ModelError, ModelFinished, Unit, Item, EmptyTurn, AttemptSwitch, Switched, Kept,
    MusicBlocked, MusicAllowed, MtStart, MtDone, CaptionOut, CaptionIn, Dispatch, Display, Stop, Finished
}

// 只允许固定事件与数值。绝不把 PCM、正文、上游标识、异常消息或请求对象送进写入队列。
internal readonly record struct SpeechSample(
    SpeechPoint Point, int? Id = null, int? Link = null, long? PcmMs = null,
    int? Bytes = null, int? Rms = null, int? InputRms = null, bool? Music = null, bool? Filtering = null,
    bool? Speaking = null, bool? Signal = null, bool? Cut = null, int? Vad = null, int? SilenceMs = null,
    int? Source = null, int? Target = null, bool? Final = null, int? Latin = null, int? Cyrillic = null,
    int? Han = null, int? AudioTokens = null, int? TextTokens = null, int? DurationMs = null,
    bool? SourceChanged = null, bool? TargetChanged = null);

/// <summary>本机两进程共享一次试验编号，不更改语音协议。仅显式开启的回环会话可用。</summary>
internal sealed class LocalSpeechTrace : IAsyncDisposable
{
    internal const string EnvironmentKey = "FT_SPEECH_TRIAL_ID";
    private const int MaxEvents = 24_000;
    private static readonly TimeSpan Duration = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly record struct Row(long At, long Tick, SpeechSample Sample);
    private readonly Channel<Row> _queue = Channel.CreateBounded<Row>(new BoundedChannelOptions(1024)
    {
        SingleReader = true, AllowSynchronousContinuations = false
    });
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly Task _writing;
    private int _events;
    private int _dropped;
    private int _closed;
    internal SpeechTrial Trial { get; }

    private LocalSpeechTrace(FileStream stream, SpeechTrial trial)
    {
        Trial = trial;
        _writing = Task.Run(() => WriteAsync(stream));
        Mark(new(SpeechPoint.Start));
    }

    // 本机操作员在启动前给两个进程同一个随机编号，再单独为下一轮写短时指令。
    // 使用固定文件名、白名单和 CreateNew，旧指令、重复启动或写入失败都回到默认参数。
    internal static LocalSpeechTrace? Open(string? key, SpeechSide side, bool standard)
    {
        if (!Guid.TryParseExact(key, "N", out var token)) return null;
        try
        {
            var folder = Path.GetTempPath();
            var arm = new FileInfo(Path.Combine(folder, $"ft-speech-{token:N}.arm"));
            if (!arm.Exists || arm.Length is < 34 or > 64 || arm.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || (DateTime.UtcNow - arm.LastWriteTimeUtc).TotalSeconds is < 0 or > 90) return null;
            var fields = File.ReadAllText(arm.FullName).Trim().Split(' ');
            if (fields.Length != 2 || !Guid.TryParseExact(fields[0], "N", out var run)
                || !Enum.TryParse<SpeechTrial>(fields[1], out var trial) || trial.ToString() != fields[1]
                || !Enum.IsDefined(trial) || (trial == SpeechTrial.Standard) != standard) return null;
            var file = Path.Combine(folder, $"ft-speech-{run:N}-{side}.jsonl");
            return new(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read), trial);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal static int Level(ReadOnlySpan<byte> pcm)
    {
        long power = 0;
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(pcm[i..]);
            power += sample * sample;
        }
        return pcm.Length < 2 ? 0 : (int)Math.Sqrt(power / (pcm.Length / 2));
    }

    internal void Audio(SpeechPoint point, ReadOnlySpan<byte> pcm) =>
        Mark(new(point, Bytes: pcm.Length, Rms: Level(pcm)));

    internal void Text(SpeechPoint point, string? source, string? target, int? id = null, bool? final = null,
        int? link = null, bool? sourceChanged = null, bool? targetChanged = null)
    {
        var latin = 0;
        var cyrillic = 0;
        var han = 0;
        foreach (var c in source ?? "")
        {
            if (char.IsAsciiLetter(c)) latin++;
            if (c is >= '\u0400' and <= '\u04ff') cyrillic++;
            if (c is >= '\u4e00' and <= '\u9fff') han++;
        }
        Mark(new(point, id, link, Source: source?.Length, Target: target?.Length, Final: final,
            Latin: latin, Cyrillic: cyrillic, Han: han, SourceChanged: sourceChanged, TargetChanged: targetChanged));
    }

    internal void Mark(SpeechSample sample)
    {
        if (Volatile.Read(ref _closed) != 0) return;
        if (Stopwatch.GetElapsedTime(_started) >= Duration || Interlocked.Increment(ref _events) > MaxEvents)
        {
            Complete();
            return;
        }
        var row = new Row(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Stopwatch.GetTimestamp(), sample);
        if (!_queue.Writer.TryWrite(row)) Interlocked.Increment(ref _dropped);
    }

    private async Task WriteAsync(FileStream stream)
    {
        try
        {
            using var file = stream;
            using var writer = new StreamWriter(file);
            writer.WriteLine(JsonSerializer.Serialize(new { trial = Trial, frequency = Stopwatch.Frequency }, Json));
            writer.Flush();
            var flushed = Stopwatch.GetTimestamp();
            await foreach (var row in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                writer.WriteLine(JsonSerializer.Serialize(row, Json));
                if (Stopwatch.GetElapsedTime(flushed).TotalMilliseconds < 200) continue;
                writer.Flush();
                flushed = Stopwatch.GetTimestamp();
            }
            writer.WriteLine(JsonSerializer.Serialize(new { dropped = Volatile.Read(ref _dropped) }, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Complete();
        }
    }

    private void Complete()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) _queue.Writer.TryComplete();
    }

    public ValueTask DisposeAsync()
    {
        Mark(new(SpeechPoint.End));
        Complete();
        return new ValueTask(_writing);
    }
}
