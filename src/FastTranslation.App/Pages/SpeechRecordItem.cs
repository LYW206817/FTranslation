using FastTranslation.Core;
using FastTranslation.Core.Speech;

namespace FastTranslation.App.Pages;

/// <summary>两个最近列表和独立记录页共用同一套时间、语言与模式标记。</summary>
internal sealed class SpeechRecordItem(SpeechRecordSummary record)
{
    internal SpeechRecordSummary Record => record;
    public string Title => record.Title;
    public string Preview => record.Preview;
    public bool IsLive => record.Mode == SpeechMode.Live;
    public string Mode => IsLive ? "实时同传" : "标准翻译";
    public string Source => record.SourceLanguage switch
    {
        "multi" => "多语",
        "zh" => "中文",
        _ => LanguageCatalog.TryGet(record.SourceLanguage, out var lang) ? lang.DisplayName : "自动"
    };
    public string Initial => Source == "自动" ? "译" : Source[..1];
    public string Language => Source + " → " + LanguageCatalog.LiveTranslationTargets.GetValueOrDefault(
        record.TargetLanguage, record.TargetLanguage);
    public string Duration => Clock(record.Duration);
    public string Day => DayLabel(record.StartedAt.LocalDateTime);
    public string Time => record.StartedAt.LocalDateTime.ToString("HH:mm");
    public string When => $"{Day} {Time}";
    public string ListDetail => $"{Language}   ·   {Duration}";

    internal static string Clock(TimeSpan time) => time.TotalHours >= 1
        ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
        : $"{time.Minutes:00}:{time.Seconds:00}";

    private static string DayLabel(DateTime local) => (DateTime.Today - local.Date).Days switch
    {
        0 => "今天",
        1 => "昨天",
        _ => local.ToString(local.Year == DateTime.Today.Year ? "M 月 d 日" : "yyyy/MM/dd")
    };
}
