using System.Runtime.InteropServices;
using System.Text.Json;

namespace FastTranslation.Server.Gateway;

/// <summary>标准模式的系统回环有时仅在换片时短暂归零。只记最近一次静音的位置，不保留音频。</summary>
internal sealed class StandardSpeechPause
{
    private const int SamplesPerMs = 16; // 标准入口只接受单声道 PCM16，16 kHz
    private const int QuietSamples = 60 * SamplesPerMs;
    private static readonly HashSet<string> Subjects = new(StringComparer.OrdinalIgnoreCase)
    {
        "I", "you", "we", "they", "he", "she", "it"
    };
    private int _quiet;
    private bool _heardSound;
    private volatile int _pauseMs;

    // 只提供草稿显示候选。停顿后新词的首字母偶尔会粘到前一个词，
    // 下一帧再拆开。只接受单个小写字母后跟一个短介词，排除常规的复数和过去式。
    internal static int PreviewEnd(ReadOnlySpan<char> text)
    {
        text = text.TrimEnd();
        int space = text.LastIndexOf(' ');
        if (space < 1) return 0;
        var last = text[(space + 1)..];
        var prefix = text[..space].TrimEnd();
        if (Subjects.GetAlternateLookup<ReadOnlySpan<char>>().Contains(last)) return prefix.Length;
        if (prefix.Length < 2 || last is not ("in" or "to" or "at" or "on" or "of")) return 0;
        char c = prefix[^1];
        if (!char.IsAsciiLetterLower(c) || c == 's' || c == 'd' && prefix[^2] == 'e') return 0;
        return prefix.Length - 1;
    }

    // 只有音频上行写入。允许重采样后极低的底噪，不把普通的低音量说话视为静音。
    internal void Observe(ReadOnlySpan<byte> pcm, long sentBytes)
    {
        if (pcm.Length % sizeof(short) != 0 || sentBytes % sizeof(short) != 0)
        {
            _quiet = 0;
            _heardSound = false;
            return;
        }
        var samples = MemoryMarshal.Cast<byte, short>(pcm);
        for (int i = 0; i < samples.Length; i++)
        {
            if (samples[i] is >= -2 and <= 2)
            {
                if (_heardSound) _quiet++;
                continue;
            }
            if (_quiet >= QuietSamples)
                _pauseMs = (int)((sentBytes / sizeof(short) + i - _quiet / 2) / SamplesPerMs);
            _quiet = 0;
            _heardSound = true;
        }
    }

    // 词时间戳来自识别模型。静音落在一个词的时间范围内才提供候选，
    // 原文与逐词内容不一致时不能用偏移截断，缺失或异常字段都回到普通断句。
    internal int WordEnd(string text, JsonElement sentence)
    {
        var ms = _pauseMs;
        if (ms <= 0 || sentence.Field("words") is not { ValueKind: JsonValueKind.Array } words)
            return 0;
        var hasComma = text.Contains(',');
        var previewEnd = hasComma ? 0 : PreviewEnd(text);
        if (!hasComma && previewEnd == 0) return 0;
        if (sentence.Field("begin_time") is { ValueKind: JsonValueKind.Number } first &&
            first.TryGetInt32(out var start) && start > ms)
            return 0;
        int offset = 0;
        foreach (var word in words.EnumerateArray())
        {
            if (word.ValueKind != JsonValueKind.Object || word.Field("text") is not { ValueKind: JsonValueKind.String } token)
                return 0;
            var value = token.GetString().AsSpan();
            if (!text.AsSpan(offset).StartsWith(value, StringComparison.Ordinal)) return 0;
            offset += value.Length;
            if (word.Field("begin_time") is { ValueKind: JsonValueKind.Number } from && from.TryGetInt32(out var begin)
                && word.Field("end_time") is { ValueKind: JsonValueKind.Number } to && to.TryGetInt32(out var end)
                && begin >= 0 && begin <= ms && ms < end)
                // 无逗号时不能借用更早的静音。
                return hasComma || offset == previewEnd ? offset : 0;
            if (word.Field("punctuation") is not { ValueKind: JsonValueKind.String } mark) continue;
            var punctuation = mark.GetString().AsSpan();
            if (!text.AsSpan(offset).StartsWith(punctuation, StringComparison.Ordinal)) return 0;
            offset += punctuation.Length;
        }
        return 0;
    }
}
