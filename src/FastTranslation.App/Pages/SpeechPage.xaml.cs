using System.Windows;
using System.Windows.Controls;
using FastTranslation.Core;
using FastTranslation.Core.Speech;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App.Pages;

/// <summary>
/// 语音翻译的设置页。只负责「开始前」的配置与会话入口；字幕浮窗由 App 在组装会话时拉起。
/// 设置走 Func&lt;AppSettings&gt;（与 DocumentPage 同因）：设置页随时会改，页面不缓存快照。
/// </summary>
public sealed partial class SpeechPage : UserControl
{
    private readonly Func<AppSettings> _settings;
    private readonly SettingsService _settingsService;
    private readonly AccountUsageRefresh _usage;
    private bool _loading;

    /// <summary>「开始」被点；会话的组装、额度预检与采集都在 App 层做。</summary>
    public event Action? SpeechStartRequested;

    public SpeechPage(Func<AppSettings> settings, SettingsService settingsService, AccountCoordinator account)
    {
        InitializeComponent();
        _settings = settings;
        _settingsService = settingsService;
        _usage = account.UsageRefresh;
        _loading = true;
        ModeCombo.Items.Add(new ComboBoxItem { Content = "实时同传", Tag = SpeechMode.Live });
        ModeCombo.Items.Add(new ComboBoxItem { Content = "标准翻译", Tag = SpeechMode.Standard });
        ModeCombo.SelectedValue = _settings().SpeechMode == SpeechMode.Standard ? SpeechMode.Standard : SpeechMode.Live;
        ApplyMode();
        MaxSentencesCombo.ItemsSource = new[] { 100, 200, 500 };
        MaxSentencesCombo.SelectedItem = _settings().SpeechMaxSentences is 100 or 200 or 500
            ? _settings().SpeechMaxSentences
            : 200;
        HotkeyBox.Text = _settings().SpeechHotkey;
        _loading = false;

        AccountPageEvents.Bind(this, account, Reload, RenderQuota, () =>
        {
            // 续签也会发出账号变化通知；这里只补空缺，避免续签引起新的查询循环。
            _usage.EnsureLoaded();
            RenderQuota();
        });
    }

    internal void Reload()
    {
        // v262：网关切换不会改变登录会话，复用旧快照会一直显示旧报价。
        // 重新进入或选择模式时读最新用量，进行中的查询由共享刷新器合并；采集时不开新报价。
        if (IsVisible && ModeCombo.IsEnabled) _ = _usage.RefreshAsync();
        RenderQuota();
    }

    internal void SetTargetLocked(bool locked)
    {
        // 暂停后会重新连接，但仍属于同一轮；不可悄悄把后半段改成另一种语言。
        LiveTargetCombo.IsEnabled = !locked;
        ModeCombo.IsEnabled = !locked;
    }

    /// <summary>
    /// App 回报页面状态（空闲/进行中/暂停/失败原因），加载完成后调用。
    /// <paramref name="isError"/> 只影响颜色：失败原因用危险色，进行中/已结束用弱化色。
    /// </summary>
    public void SetState(string text, bool isError = false)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StateText.Text = text;
            StateText.Foreground = (System.Windows.Media.Brush)FindResource(
                isError ? "DangerBrush" : "TextMutedBrush");
        });
    }

    private void RenderQuota()
    {
        if (_usage.Result?.Value is not { } usage)
        {
            QuotaText.Text = _usage.IsLoading ? "正在读取额度…" : _usage.Result?.Error is not null
                ? "暂时读不到额度，开始前会重新检查。" : "";
            return;
        }
        var monthly = usage.RemainingMonthlyChars;
        var text = $"本月共享余额 {monthly:N0} 字符";
        if (usage.RemainingDailyChars is { } daily) text += $"，今日剩余 {daily:N0} 字符";
        if (SpeechQuotaGate.QuotedRate(usage, SpeechMode.Standard) is not { } standard
            || SpeechQuotaGate.QuotedRate(usage, SpeechMode.Live) is not { } live)
        {
            QuotaText.Text = $"{text}\n暂未取得完整费率，开始前会重新检查。";
            return;
        }
        var available = Math.Min(monthly, usage.RemainingDailyChars ?? monthly);
        string Estimate(int rate) => $"{rate} 字符/秒（约 {SpeechQuotaGate.DescribeDuration(available, rate)}）";
        QuotaText.Text = $"{text}\n标准 {Estimate(standard)} · 实时 {Estimate(live)}";
    }

    private void ModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ModeCombo.SelectedValue is not SpeechMode mode) return;
        _settings().SpeechMode = mode;
        _loading = true;
        ApplyMode();
        _loading = false;
        _settingsService.Save(_settings());
        Reload();
    }

    private void ApplyMode()
    {
        var standard = _settings().SpeechMode == SpeechMode.Standard;
        StartButton.Content = standard ? "开始标准翻译" : "开始实时同传";
        ModeHint.Text = standard
            ? "先识别原文，句子说完后翻译；与实时同传共用月额度。"
            : "原文和译文流式显示；与标准翻译共用月额度。";
        LiveTargetCombo.Items.Clear();
        foreach (var (code, name) in standard ? LanguageCatalog.StandardSpeechTargets : LanguageCatalog.LiveTranslationTargets)
            LiveTargetCombo.Items.Add(new ComboBoxItem { Content = name, Tag = code });
        LiveTargetCombo.SelectedValue = standard ? _settings().SpeechStandardTargetLanguage : _settings().SpeechLiveTargetLanguage;
    }

    private void Start_Click(object sender, RoutedEventArgs e) => SpeechStartRequested?.Invoke();

    private void LiveTargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LiveTargetCombo.SelectedValue is not string code) return;
        if (_settings().SpeechMode == SpeechMode.Standard) _settings().SpeechStandardTargetLanguage = code;
        else _settings().SpeechLiveTargetLanguage = code;
        _settingsService.Save(_settings());
    }

    private void MaxSentences_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || MaxSentencesCombo.SelectedItem is not int count) return;
        _settings().SpeechMaxSentences = count;
        _settingsService.Save(_settings());
    }

    // 失焦才校验，避免输入一半就弹冲突提示；校验用 HotkeyService.TryParse，
    // 注册（连同占用检测）在 App 的热键重注册里做，与 SettingsPage 的分工一致。
    private void HotkeyBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var text = HotkeyBox.Text.Trim();
        if (!HotkeyService.TryParse(text, out _, out _))
        {
            HotkeyBox.Text = _settings().SpeechHotkey;
            HotkeyHint.Text = "组合键无效，已还原";
            return;
        }
        if (string.Equals(text, _settings().SpeechHotkey, StringComparison.OrdinalIgnoreCase))
        {
            HotkeyHint.Text = "";
            return;
        }
        _settings().SpeechHotkey = text;
        _settingsService.Save(_settings());
        HotkeyHint.Text = "已保存，重启程序后生效";
    }
}
