using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FastTranslation.App.Speech;
using FastTranslation.Core;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App.Pages;

/// <summary>共用实际语音入口和浮窗的外观偏好，场景预览本身不启动采集。</summary>
public sealed partial class SpeechPage : UserControl
{
    private readonly Func<AppSettings> _settings;
    private readonly SettingsService _settingsService;
    private readonly string _startupHotkey;
    private readonly DispatcherTimer _saveDelay = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private bool _loading = true;

    /// <summary>会话、额度预检和采集由 App 管理。</summary>
    public event Action? SpeechStartRequested;
    internal event Action? AppearanceChanged;
    internal event Action<CaptionSample?>? SizePreviewRequested;
    internal event Action? HistoryPreferenceChanged;

    public SpeechPage(Func<AppSettings> settings, SettingsService settingsService, AccountCoordinator account)
    {
        InitializeComponent();
        _settings = settings;
        _settingsService = settingsService;
        _startupHotkey = settings().SpeechHotkey;
        Launcher.Bind(this, settings, settingsService, account, horizontal: false);
        Launcher.StartRequested += () => SpeechStartRequested?.Invoke();
        Launcher.PreferencesRequested += () => TogglePanel(Preferences);
        Launcher.SelectionChanged += () => Sample.ShowSample(_settings());
        Editor.Edited += AppearanceEdited;
        Editor.CloseRequested += ClosePanel;
        // 只响应语音页的主动点击。回填已存选项不弹窗，已选手动时还可以再次点开。
        Editor.ManualWidth.Click += (_, _) => SizePreviewRequested?.Invoke(Sample.SizeSample);
        Editor.IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is false) SizePreviewRequested?.Invoke(null);
        };
        Sample.ExpandedChanged += Expand;
        SizeChanged += (_, e) => FitPreview(e.NewSize);
        _saveDelay.Tick += (_, _) => FlushAppearance();
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is false) FlushAppearance();
            else FitPreview(RenderSize);
        };
        MaxSentencesCombo.ItemsSource = new[] { 100, 200, 500 };
        ReadPreferences();
        RefreshAppearance();
    }

    internal void Reload()
    {
        Launcher.Reload();
        ReadPreferences();
        RefreshAppearance();
    }

    internal void SetTargetLocked(bool locked) => Launcher.SetTargetLocked(locked);

    /// <summary>由会话协调器更新状态，包含启动失败和尾句异常。</summary>
    public void SetState(string text, bool isError = false)
    {
        if (Dispatcher.CheckAccess()) Launcher.SetState(text, isError);
        else Dispatcher.BeginInvoke(() => Launcher.SetState(text, isError));
    }

    private void ReadPreferences()
    {
        _loading = true;
        var settings = _settings();
        KeepHistory.IsChecked = settings.IsSpeechHistoryEnabled;
        if (_settingsService.HasLoadError)
        {
            KeepHistory.IsEnabled = false;
            HistorySaveWarning.Visibility = Visibility.Visible;
            RetryHistorySave.Visibility = Visibility.Collapsed;
            HistorySaveMessage.Text = "未能读取本机设置，已暂停自动保存。请检查设置文件后重启。";
        }
        MaxSentencesCombo.SelectedItem = settings.SpeechMaxSentences is 100 or 200 or 500 ? settings.SpeechMaxSentences : 200;
        HotkeyBox.Text = settings.SpeechHotkey;
        HotkeyHint.Text = HotkeyHelp(settings.SpeechHotkey);
        _loading = false;
    }

    internal void RefreshAppearance()
    {
        Editor.LoadAppearance(CaptionAppearance.From(_settings()));
        Sample.ShowSample(_settings());
    }

    private void AppearanceEdited(CaptionAppearance value)
    {
        value.CopyTo(_settings());
        Sample.ApplyAppearance(value);
        AppearanceChanged?.Invoke();
        _saveDelay.Stop();
        _saveDelay.Start();
    }

    private void FlushAppearance()
    {
        if (!_saveDelay.IsEnabled) return;
        _saveDelay.Stop();
        Launcher.SavePreferences();
    }

    private void TogglePanel(FrameworkElement panel)
    {
        var open = panel.Visibility != Visibility.Visible;
        ClosePanel();
        if (!open) return;
        Launcher.Visibility = Visibility.Collapsed;
        panel.Visibility = Visibility.Visible;
        if (panel == Preferences) KeepHistory.Focus();
        else Editor.FocusSlider();
    }

    private void ClosePanel()
    {
        FlushAppearance();
        Editor.Visibility = Preferences.Visibility = Visibility.Collapsed;
        Launcher.Visibility = Visibility.Visible;
    }

    private void Expand(bool expanded)
    {
        Grid.SetColumnSpan(Sample, expanded ? 2 : 1);
        Grid.SetColumn(SidePanel, expanded ? 0 : 1);
        Grid.SetColumnSpan(SidePanel, expanded ? 2 : 1);
        Grid.SetRow(SidePanel, expanded ? 1 : 0);
        Launcher.LayoutPanel(expanded);
        FitPreview(RenderSize);
    }

    private void FitPreview(Size size)
    {
        var height = size.Height;
        if (height <= 0) return;
        var compact = height < 650;
        Sample.MinHeight = Sample.IsExpanded ? 414 : Math.Clamp(height - (compact ? 336 : 419), 230, 340);
        Recent.Margin = new Thickness(0, compact ? 9 : 22, 0, 0);
        var inset = compact ? 3 : 12;
        SidePanel.Margin = Sample.IsExpanded ? new Thickness(14, 16, 14, 6) : size.Width < 904
            ? new Thickness(17, inset, 8, inset) : new Thickness(36, inset, 24, inset);
    }

    private void KeepHistory_Checked(object sender, RoutedEventArgs e) => ApplyHistoryPreference();
    private void KeepHistory_Unchecked(object sender, RoutedEventArgs e) => ApplyHistoryPreference();

    private void ApplyHistoryPreference()
    {
        if (_loading) return;
        _settings().IsSpeechHistoryEnabled = KeepHistory.IsChecked == true;
        HistoryPreferenceChanged?.Invoke();
        SaveHistoryPreference();
    }

    private void RetryHistorySave_Click(object sender, RoutedEventArgs e) => SaveHistoryPreference();

    private void SaveHistoryPreference() =>
        HistorySaveWarning.Visibility = Launcher.SavePreferences() ? Visibility.Collapsed : Visibility.Visible;

    private void SpeechPage_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || Launcher.Visibility == Visibility.Visible) return;
        var target = Editor.IsVisible ? AppearanceButton : PreferenceButton;
        ClosePanel();
        target.Focus();
        e.Handled = true;
    }

    private void PreferenceButton_Click(object sender, RoutedEventArgs e) => TogglePanel(Preferences);
    private void AppearanceButton_Click(object sender, RoutedEventArgs e) => TogglePanel(Editor);
    private void ClosePreferences_Click(object sender, RoutedEventArgs e) => ClosePanel();

    private void MaxSentencesCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || MaxSentencesCombo.SelectedItem is not int count) return;
        _settings().SpeechMaxSentences = count;
        Launcher.SavePreferences();
    }

    private string HotkeyHelp(string key) => string.Equals(key, _startupHotkey, StringComparison.OrdinalIgnoreCase)
        ? "输入组合键，翻译中再按一次即可结束。" : $"重启后生效，当前仍用 {_startupHotkey}。";

    // 语音键下次启动才注册，先排除已保存的划词与截图热键，避免重启后静默冲突。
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
            HotkeyHint.Text = HotkeyHelp(text);
            return;
        }
        var settings = _settings();
        if (HotkeyService.AreEquivalent(text, settings.ImageHotkey) || HotkeyService.AreEquivalent(text, settings.Hotkey))
        {
            HotkeyBox.Text = settings.SpeechHotkey;
            HotkeyHint.Text = "语音快捷键不能与划词或截图翻译重复，已还原。";
            return;
        }
        var previous = settings.SpeechHotkey;
        settings.SpeechHotkey = text;
        if (Launcher.SavePreferences()) HotkeyHint.Text = HotkeyHelp(text);
        else
        {
            HotkeyBox.Text = settings.SpeechHotkey = previous;
            HotkeyHint.Text = "保存失败，当前快捷键未更改。";
        }
    }
}
