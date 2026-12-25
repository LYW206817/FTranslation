using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using FastTranslation.App.Speech;
using FastTranslation.Core;
using FastTranslation.Core.Speech;

namespace FastTranslation.App.Pages;

/// <summary>首页卡片与语音记录顶栏的模式、报价、目标和开场逻辑只有一份。</summary>
public sealed partial class SpeechLauncher : UserControl
{
    private Func<AppSettings> _settings = null!;
    private SettingsService _service = null!;
    private AccountUsageRefresh _usage = null!;
    private bool _loading = true;
    private bool _locked;
    private SpeechWindow? _session;

    internal event Action? StartRequested;
    internal event Action? PreferencesRequested;
    internal event Action? SelectionChanged;

    public SpeechLauncher() => InitializeComponent();

    internal void Bind(FrameworkElement page, Func<AppSettings> settings, SettingsService service,
        AccountCoordinator account, bool horizontal)
    {
        _settings = settings;
        _service = service;
        _usage = account.UsageRefresh;
        // 热键仅在启动时注册。修改后仍标出本次启动实际使用的组合键。
        ShortcutLabel.Text = settings().SpeechHotkey.Replace("+", " + ");
        LayoutPanel(horizontal);
        LoadChoice();
        // 只在整页重新可见时刷新，打开和关闭外观编辑器不请求额度。
        AccountPageEvents.Bind(page, account, Reload, RenderQuota, () =>
        {
            _usage.EnsureLoaded();
            RenderQuota();
        });
        page.IsVisibleChanged += async (_, e) =>
        {
            if (e.NewValue is true && !_locked) await _usage.RefreshAsync();
        };
    }

    internal void LayoutPanel(bool horizontal)
    {
        var details = horizontal ? Visibility.Collapsed : Visibility.Visible;
        InputHeader.Visibility = Balance.Visibility = details;
        LiveRate.Visibility = StandardRate.Visibility = horizontal ? Visibility.Visible : Visibility.Collapsed;
        Panel.ColumnDefinitions[1].Width = new GridLength(horizontal ? 1.1 : 0, GridUnitType.Star);
        Panel.ColumnDefinitions[2].Width = new GridLength(horizontal ? 0.78 : 0, GridUnitType.Star);
        Grid.SetColumn(Direction, horizontal ? 1 : 0);
        Grid.SetColumn(Actions, horizontal ? 2 : 0);
        Grid.SetRow(Direction, horizontal ? 1 : 2);
        Grid.SetRow(Actions, horizontal ? 1 : 3);
        Direction.Margin = horizontal ? new Thickness(14, 0, 20, 0) : new Thickness(1, 16, 1, 21);
    }

    internal void Reload()
    {
        LoadChoice();
        RenderQuota();
    }

    internal void SetSession(SpeechWindow? window)
    {
        _session = window;
        StartButton.Visibility = window is null ? Visibility.Visible : Visibility.Collapsed;
        ActiveControls.Visibility = window is null ? Visibility.Collapsed : Visibility.Visible;
        Pause.DataContext = window?.PauseButton;
    }

    internal void SetTargetLocked(bool locked)
    {
        _locked = locked;
        LiveTargetCombo.IsEnabled = Modes.IsEnabled = !locked;
        UpdateStart();
    }

    internal void SetState(string text, bool isError)
    {
        StateText.Text = text;
        StateText.SetResourceReference(TextBlock.ForegroundProperty, isError ? "DangerBrush" : "TextSecondaryBrush");
        StateText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        UpdateStart();
    }

    private void UpdateStart()
    {
        var label = _locked ? "正在准备…" : "开始翻译";
        StartButton.IsEnabled = !_locked;
        StartLabel.Text = label;
        AutomationProperties.SetName(StartButton, label);
    }

    private void LoadChoice()
    {
        var settings = _settings();
        var standard = settings.SpeechMode == SpeechMode.Standard;
        _loading = true;
        try
        {
            if (LiveTargetCombo.Items.Count == 0 || Standard.IsChecked != standard)
            {
                Standard.IsChecked = standard;
                Live.IsChecked = !standard;
                ReloadTargets(standard);
            }
            LiveTargetCombo.SelectedValue = standard ? settings.SpeechStandardTargetLanguage : settings.SpeechLiveTargetLanguage;
        }
        finally { _loading = false; }
    }

    private void ReloadTargets(bool standard)
    {
        LiveTargetCombo.Items.Clear();
        var targets = standard ? LanguageCatalog.StandardSpeechTargets : LanguageCatalog.LiveTranslationTargets;
        foreach (var (code, name) in targets)
            LiveTargetCombo.Items.Add(new ComboBoxItem { Content = name, Tag = code });
    }

    private async void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || _locked) return;
        var standard = sender == Standard;
        var settings = _settings();
        settings.SpeechMode = standard ? SpeechMode.Standard : SpeechMode.Live;
        _loading = true;
        try { ReloadTargets(standard); }
        finally { _loading = false; }
        SavePreferences();
        Reload();
        SelectionChanged?.Invoke();
        await _usage.RefreshAsync();
    }

    private void LiveTargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _locked || LiveTargetCombo.SelectedValue is not string code) return;
        var settings = _settings();
        if (settings.SpeechMode == SpeechMode.Standard) settings.SpeechStandardTargetLanguage = code;
        else settings.SpeechLiveTargetLanguage = code;
        SavePreferences();
        SelectionChanged?.Invoke();
    }

    internal bool SavePreferences()
    {
        var saved = _service.TrySave(_settings());
        SaveWarning.Visibility = saved ? Visibility.Collapsed : Visibility.Visible;
        return saved;
    }

    private void RenderQuota()
    {
        var usage = _usage.Result?.Value;
        var rates = SpeechQuotaGate.QuotedRates(usage);
        StandardRate.Text = rates is { } pair ? $"{pair.Standard} 字符/秒" : "待报价";
        LiveRate.Text = rates is { } quote ? $"{quote.Live} 字符/秒" : "待报价";
        Standard.ToolTip = "稳定短句先译，句末补齐。 " + StandardRate.Text;
        Live.ToolTip = "原文和译文流式显示。 " + LiveRate.Text;
        if (usage is null)
        {
            QuotaText.Text = _usage.IsLoading ? "正在读取额度…" : _usage.Result?.Error is not null
                ? "暂时读不到额度，开始前会重新检查。" : "两种模式共用月额度";
            SharedBalance.Text = "";
            QuotaInfo.Visibility = SharedBalance.Visibility = Visibility.Collapsed;
            Modes.ToolTip = QuotaText.Text;
            return;
        }
        QuotaInfo.Visibility = Visibility.Visible;
        var monthly = usage.RemainingMonthlyChars;
        var available = Math.Min(monthly, usage.RemainingDailyChars ?? monthly);
        SharedBalance.Text = $"本月共享余额 {monthly:N0} 字符" +
            (usage.RemainingDailyChars is { } daily ? $" · 今日剩余 {daily:N0}" : "");
        var rate = _settings().SpeechMode == SpeechMode.Standard ? rates?.Standard : rates?.Live;
        QuotaText.Text = rate is { } value
            ? $"{value} 字符/秒 · 剩余约 {SpeechQuotaGate.DescribeDuration(available, value)}"
            : "暂未取得完整费率，开始前会重新检查。";
        Modes.ToolTip = SharedBalance.Text;
    }

    private void QuotaInfo_Click(object sender, RoutedEventArgs e) =>
        SharedBalance.Visibility = SharedBalance.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    private void Shortcut_Click(object sender, RoutedEventArgs e) => PreferencesRequested?.Invoke();
    private void Pause_Click(object sender, RoutedEventArgs e) => _session?.TogglePause();
    private void Finish_Click(object sender, RoutedEventArgs e) => _session?.RequestFinish();
    private void StartButton_Click(object sender, RoutedEventArgs e) => StartRequested?.Invoke();
}
