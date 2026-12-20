using System.Speech.Synthesis;
using FastTranslation.Core;

namespace FastTranslation.Platform.Windows;

/// <summary>只使用已启用的 Windows 桌面语音，按需合成到默认音频输出。</summary>
internal static class SystemSpeechReadAloudPlayer
{
    internal static Task<bool> PlayAsync(string text, string? language, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            // 音色枚举和设备初始化会同步调用系统组件，不能占用划词与窗口所在的 Dispatcher。
            var code = ResolveLanguage(text, language);
            if (code is null) return false;
            using var engine = new SpeechSynthesizer();
            var voices = engine.GetInstalledVoices()
                .Where(voice => voice.Enabled)
                .Select(voice => voice.VoiceInfo);
            var voice = SelectVoice(voices.Select(v => (v.Name, v.Culture.Name)), code);
            if (voice is null) return false;

            cancellationToken.ThrowIfCancellationRequested();
            engine.SelectVoice(voice);
            if (!string.Equals(engine.Voice.Name, voice, StringComparison.OrdinalIgnoreCase)) return false;
            engine.SetOutputToDefaultAudioDevice();
            await SpeakAsync(engine, text, cancellationToken).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    private static async Task SpeakAsync(SpeechSynthesizer engine, string text, CancellationToken cancellationToken)
    {
        // 尚未发起朗读就取消时不会有完成事件，不能落入下面的设备收尾等待。
        cancellationToken.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<SpeakCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCompleted(object? sender, SpeakCompletedEventArgs args) => completion.TrySetResult(args);
        engine.SpeakCompleted += OnCompleted;
        try
        {
            engine.SpeakAsync(text);
            var result = await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (result.Error is { } error) throw error;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !completion.Task.IsCompleted)
        {
            // 发出停止命令不代表声卡已停。回环采集必须等到本次输出完成，避免把朗读送回同传。
            engine.SpeakAsyncCancelAll();
            await completion.Task.ConfigureAwait(false);
        }
        finally
        {
            engine.SpeakCompleted -= OnCompleted;
        }
    }

    internal static string? ResolveLanguage(string text, string? language)
    {
        // 译文的语种来自本次翻译结果，而不是用户可能已经改过的下拉框。
        if (!string.IsNullOrWhiteSpace(language) && !language.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return LanguageCatalog.Languages.FirstOrDefault(item =>
                item.Code.Equals(language, StringComparison.OrdinalIgnoreCase)
                || item.ApiName.Equals(language, StringComparison.OrdinalIgnoreCase))?.Code;
        }

        var detected = SourceLanguageDetector.Detect(text);
        if (detected.IsConfident) return detected.Code;
        // 划词经常只有一个词，不足以命中停用词阈值。非拉丁文字不能强行交给英语音色。
        return text.Any(char.IsAsciiLetter) && !text.Any(c => char.IsLetter(c) && !char.IsAsciiLetter(c))
            ? LanguageCatalog.EnglishCode : null;
    }

    internal static string? SelectVoice(IEnumerable<(string Name, string Culture)> voices, string code)
    {
        var preferred = code switch
        {
            LanguageCatalog.ChineseCode => "zh-CN",
            LanguageCatalog.EnglishCode => "en-US",
            _ => code,
        };
        string? sameLanguage = null;
        foreach (var (name, culture) in voices)
        {
            if (culture.Equals(preferred, StringComparison.OrdinalIgnoreCase)) return name;
            if (culture.StartsWith(code + "-", StringComparison.OrdinalIgnoreCase)) sameLanguage ??= name;
        }
        return sameLanguage;
    }
}
