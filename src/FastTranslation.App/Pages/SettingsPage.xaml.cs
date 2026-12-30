using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FastTranslation.Core;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App.Pages;

/// <summary>
/// 设置作为外壳里的一个页面。控件还是旧设置窗口那一套，没动；变的是生命周期：页面只构建
/// 一次并复用，所以「把模型读进控件」必须是显式的 <see cref="ReloadFromSettings"/> 调用，
/// 而不能是构造函数的副作用。
/// </summary>
public partial class SettingsPage : UserControl
{
    private readonly AppSettings _settings;
    private readonly SettingsService _service;
    private readonly ISecretStore _secrets;
    private readonly HotkeyService _hotkey;
    private readonly HotkeyService _imageHotkey;
    private readonly Func<Task>? _checkUpdates;

    // 强调色是「待保存」的页面状态：点保存才落盘。界面本身在点选时就预览（v84），
    // 离开本页或取消则退回已保存的外观，免得预览和 settings.json 长期不一致。
    private AccentTheme _accent = AccentTheme.Electro;
    // v143：排除名单在页面里先改副本，点「保存」才写回设置。
    // 原实现直接改 _settings，点取消也回不去，划走页面还会让未保存的名单继续生效。
    private List<string> _excluded = [];
    private bool _checkingUpdate;
    private bool _reloading;
    // v150：保存成功的回执只在底栏停留 8 秒，避免「已保存」一直挂着、和之后未保存的改动冲突。
    private readonly DispatcherTimer _saveHintTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    private readonly string _saveHintText;

    /// <summary>取消设置后触发，好让外壳回到用户来的地方。</summary>
    public event Action? Closed;

    public SettingsPage(
        AppSettings settings,
        SettingsService service,
        ISecretStore secrets,
        HotkeyService hotkey,
        HotkeyService imageHotkey,
        Func<Task>? checkUpdates = null)
    {
        InitializeComponent();
        _saveHintText = SaveHint.Text;
        _settings = settings;
        _service = service;
        _secrets = secrets;
        _hotkey = hotkey;
        _imageHotkey = imageHotkey;
        _checkUpdates = checkUpdates;
        CheckUpdateButton.IsEnabled = checkUpdates is not null;
        if (WindowPrivilege.IsElevated)
        {
            PrivilegeHint.Text = "当前以管理员身份运行。退出后从普通入口重新打开，即可恢复普通权限。";
            RestartElevatedButton.Visibility = Visibility.Collapsed;
        }

        // 目标语言下拉框：自动 + 目录
        TargetCombo.Items.Add(new ComboBoxItem { Content = "自动（中英互译）", Tag = "auto" });
        foreach (var lang in LanguageCatalog.Languages)
        {
            TargetCombo.Items.Add(new ComboBoxItem { Content = lang.DisplayName, Tag = lang.Code });
        }

        AboutText.Text = AboutLine();
        ReloadFromSettings();

        _saveHintTimer.Tick += (_, _) => HideSaveHint();
        // 页面常驻在 PageHost 里靠 Visibility 切换：切走或关窗时把预览过的外观退回已保存的那一套
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is false)
            {
                HideSaveHint();
                RevertAppearance();
            }
        };
        Unloaded += (_, _) =>
        {
            HideSaveHint();
            RevertAppearance();
        };
    }

    /// <summary>
    /// 页面每次显示时由宿主调用。「取消」也会调它：页面是缓存的，否则未保存的改动会在你
    /// 下次回来时仍留在控件里。
    /// </summary>
    public void ReloadFromSettings()
    {
        _reloading = true;
        try
        {
            SelectTag(TargetCombo, string.IsNullOrEmpty(_settings.TargetLanguage) ? "auto" : _settings.TargetLanguage);
            // 用 Tag 而不是索引：加 Lite 后索引会变，选择与落盘必须读同一个值。
            SelectTag(ModelCombo, string.IsNullOrWhiteSpace(_settings.Model) ? "qwen-mt-flash" : _settings.Model);
            ThemeCombo.SelectedIndex = _settings.Theme?.Trim().ToLowerInvariant() switch
            {
                ThemePalette.LightSetting => 1,
                ThemePalette.DarkSetting => 2,
                _ => 0,
            };
            _accent = ThemePalette.ResolveAccent(_settings.Accent);
            UpdateAccentChips();
            HotkeyBox.Text = _settings.Hotkey;
            ImageHotkeyBox.Text = _settings.ImageHotkey;
            ImageHotkeyHint.Text = _imageHotkey.IsRegistered
                ? "输入组合键，保存后在任意窗口按下即可框选。"
                : "当前未注册成功。请更换组合键，或释放占用后重新保存。";
            ClipboardFallbackCheck.IsChecked = _settings.ClipboardFallbackEnabled;
            WriteBackCheck.IsChecked = _settings.WriteBackEnabled;
            BaseUrlBox.Text = _settings.OverrideBaseUrl;
            AccountUrlBox.Text = _settings.AccountBaseUrl;
            AutoStartCheck.IsChecked = StartupRegistration.IsEnabled();
            StatisticsCheck.IsEnabled = App.Distribution is not null;
            StatisticsCheck.IsChecked = App.Distribution?.Enabled == true;
            if (!StatisticsCheck.IsEnabled) StatisticsDescription.Text = "仅正式安装版提供，本副本不发送统计。";
            // 低内存模式只决定下次启动用哪种 WPF 渲染，不影响当前进程
            SoftwareRenderingCheck.IsChecked = _settings.SoftwareRendering;
            // Key 在磁盘上由 DPAPI 加密，且从不回显：输入框为空表示「别动它」
            KeyBox.Clear();
            HotkeyError.Visibility = Visibility.Collapsed;
            ExclusionHint.Visibility = Visibility.Collapsed;
            _excluded = [.. _settings.ExcludedProcesses];
            RefreshExcludedList();
        }
        finally
        {
            _reloading = false;
        }
    }

    // 不把管理员模式写进设置或启动项。重启前后都检查草稿，尤其不能丢掉新输入的密钥。
    internal bool HasUnsavedPreferences
    {
        get
        {
            using var key = KeyBox.SecurePassword;
            return _checkingUpdate || key.Length != 0 || ExclusionInput.Text.Length > 0
                || ((TargetCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto") != _settings.TargetLanguage
                || ((ModelCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "qwen-mt-flash") != _settings.Model
                || SelectedThemeSetting != _settings.Theme || _accent != ThemePalette.ResolveAccent(_settings.Accent)
                || HotkeyBox.Text != _settings.Hotkey || ImageHotkeyBox.Text != _settings.ImageHotkey
                || ClipboardFallbackCheck.IsChecked != _settings.ClipboardFallbackEnabled
                || WriteBackCheck.IsChecked != _settings.WriteBackEnabled
                || SoftwareRenderingCheck.IsChecked != _settings.SoftwareRendering
                || BaseUrlBox.Text != _settings.OverrideBaseUrl || AccountUrlBox.Text != _settings.AccountBaseUrl
                || AutoStartCheck.IsChecked != StartupRegistration.IsEnabled()
                || StatisticsCheck.IsChecked != (App.Distribution?.Enabled == true)
                || !_excluded.SequenceEqual(_settings.ExcludedProcesses);
        }
    }

    private async void RestartElevatedButton_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is not App app || !RestartElevatedButton.IsEnabled) return;
        RestartElevatedButton.IsEnabled = false;
        try { await app.RestartElevatedAsync(); }
        finally { RestartElevatedButton.IsEnabled = !WindowPrivilege.IsElevated; }
    }

    private static string AboutLine()
    {
        var asm = typeof(SettingsPage).Assembly;
        var version = asm.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(version))
            version = asm.GetName().Version?.ToString() ?? "1.0.0";
        // 1.0.0+<40 位十六进制> 告诉不了用户任何东西；只保留短的 commit id
        var plus = version.IndexOf('+');
        if (plus > 0 && version.Length - plus > 8)
            version = version[..(plus + 8)];
        var build = asm.Location is { Length: > 0 } location
            ? System.IO.File.GetLastWriteTime(location).ToString("yyyy-MM-dd")
            : "unknown";
        return $"Fast Translation {version}\n构建日期 {build}";
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        // v143：原来是 fire-and-forget，提示永远停在「正在检查更新…」。检查本身是异步的，
        // 必须等它回来再把按钮和提示复原；重复点击也在这里挡住，避免叠出两个结果弹窗。
        if (_checkUpdates is null || _checkingUpdate) return;
        _checkingUpdate = true;
        CheckUpdateButton.IsEnabled = false;
        UpdateHint.Text = "正在检查更新…";
        try
        {
            await _checkUpdates();
        }
        catch (Exception)
        {
            // UpdateCoordinator 内部已把失败转成提示窗；这里只兜住意外，事件处理器不能崩进程
        }
        finally
        {
            _checkingUpdate = false;
            CheckUpdateButton.IsEnabled = true;
            UpdateHint.Text = "检查完了，有新版本会弹出下载提示。";
        }
    }

    private void RefreshExcludedList()
    {
        ExcludedList.Items.Clear();
        foreach (var name in _excluded.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            ExcludedList.Items.Add(name);
        }
        // 有边框的空列表看起来像控件坏了；要说清它为什么是空的
        ExclusionEmpty.Visibility = ExcludedList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FillForeground_Click(object sender, RoutedEventArgs e)
    {
        var name = ForegroundInfo.ProcessName();
        // 点按钮时本页在前台——如实提示，而不是悄悄把自己填进去
        //（用户必须切到别的窗口才能选另一个应用）
        if (string.IsNullOrEmpty(name) || string.Equals(name, "FastTranslation", StringComparison.OrdinalIgnoreCase))
        {
            ShowHint("当前前台是本程序，请切到目标应用后再点「填入前台应用」，或直接输入进程名。");
            return;
        }
        ExclusionInput.Text = name;
        ShowHint(string.Empty);
    }

    private void AddExclusion_Click(object sender, RoutedEventArgs e)
    {
        var name = ExclusionInput.Text.Trim();
        if (name.Length == 0) { ShowHint("请输入进程名，例如 chrome。"); return; }
        if (_excluded.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
        {
            ShowHint($"「{name}」已在列表里。");
            return;
        }
        _excluded.Add(name);
        ExclusionInput.Text = string.Empty;
        RefreshExcludedList();
        ShowHint($"已加入「{name}」,点保存生效。");
    }

    private void ShowHint(string message)
    {
        ExclusionHint.Text = message;
        ExclusionHint.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RemoveExclusion_Click(object sender, RoutedEventArgs e)
    {
        if (ExcludedList.SelectedItem is not string name) return;
        _excluded.RemoveAll(
            n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        RefreshExcludedList();
        ExclusionHint.Visibility = Visibility.Collapsed;
    }

    internal void RefreshTargetLanguage(string previous)
    {
        // 划词切换语言时仅同步未改过的下拉框，保留用户正在编辑的设置草稿。
        if (TargetCombo.SelectedItem is ComboBoxItem { Tag: string current } && current == previous)
            SelectTag(TargetCombo, _settings.TargetLanguage);
    }

    private void TargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 没有额外处理；到「保存」时才落盘
    }

    private void SelectTag(ComboBox combo, string tag)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && (string)item.Tag == tag)
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        // 上一次的回执先收起：这次若失败，不能还挂着「已保存」。
        HideSaveHint();
        if (_service.HasLoadError)
        {
            HotkeyError.Text = "未能读取原设置。为保护已有配置，请检查设置文件后重启再试。";
            HotkeyError.Visibility = Visibility.Visible;
            return;
        }
        var textKey = HotkeyBox.Text.Trim();
        var imageKey = ImageHotkeyBox.Text.Trim();
        if (!ValidateHotkeys(textKey, imageKey)) return;

        // 两项都预留成功并且写盘成功才切换。中途失败时由 using 释放预留，旧组合键始终有效。
        using var textChange = _hotkey.Prepare(textKey);
        if (textChange is null && textKey != _settings.Hotkey)
        {
            HotkeyFailure("划词热键被占用，请更换组合键。", HotkeyBox);
            return;
        }
        using var imageChange = _imageHotkey.Prepare(imageKey);
        if (imageChange is null && imageKey != _settings.ImageHotkey)
        {
            HotkeyFailure("截图翻译热键被占用，请更换组合键。", ImageHotkeyBox);
            return;
        }
        ApplyPreferences();
        var previous = (_settings.Hotkey, _settings.ImageHotkey);
        (_settings.Hotkey, _settings.ImageHotkey) = (textKey, imageKey);
        if (!_service.TrySave(_settings))
        {
            (_settings.Hotkey, _settings.ImageHotkey) = previous;
            HotkeyFailure("本机设置未保存，热键未更改。请检查存储空间和文件权限后重试。");
            return;
        }
        textChange?.Apply();
        imageChange?.Apply();
        CompleteSave();
    }

    private void ApplyPreferences()
    {
        _settings.TargetLanguage = (TargetCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
        // Tag 是设置里的真实模型名；不能用 SelectedIndex，Lite 插进来后索引不再固定。
        _settings.Model = (ModelCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "qwen-mt-flash";
        _settings.Theme = SelectedThemeSetting;
        _settings.Accent = ThemePalette.AccentSetting(_accent);

        _settings.ClipboardFallbackEnabled = ClipboardFallbackCheck.IsChecked == true;
        _settings.WriteBackEnabled = WriteBackCheck.IsChecked == true;
        _settings.SoftwareRendering = SoftwareRenderingCheck.IsChecked == true;
        _settings.OverrideBaseUrl = BaseUrlBox.Text.Trim();
        _settings.AccountBaseUrl = AccountUrlBox.Text.Trim();
        _settings.ExcludedProcesses.Clear();
        _settings.ExcludedProcesses.AddRange(_excluded);

        var key = new string(KeyBox.Password.Where(c => !char.IsWhiteSpace(c)).ToArray());
        if (key.Length > 0)
        {
            _secrets.SaveSecret(Providers.QwenMt.QwenMtProvider.ApiKeySecretName, key);
            KeyBox.Clear();
        }
    }

    private void CompleteSave()
    {
        // 开机自启写的是注册表，失败时其它设置已保存，不能让回填清掉错误提示。
        var wantAutoStart = AutoStartCheck.IsChecked == true;
        var autoStartFailed = StartupRegistration.IsEnabled() != wantAutoStart
            && !StartupRegistration.SetEnabled(wantAutoStart);
        if (autoStartFailed)
        {
            HotkeyError.Text = "开机启动设置失败（注册表不可写），其他设置已保存。";
            HotkeyError.Visibility = Visibility.Visible;
        }

        // v149：保存后留在设置页；先应用外观再回填控件，确保界面与落盘设置一致。
        App.ApplyAppearance(_settings.Theme, _settings.Accent);
        // 上次清理未完成时开关已经是关，用户再次保存仍要重试。
        var allowStatistics = StatisticsCheck.IsChecked == true;
        if (App.Distribution is { } statistics && (!allowStatistics || !statistics.Enabled)
            && !statistics.TrySetEnabled(allowStatistics))
        {
            HotkeyError.Text = "匿名统计选项保存失败，请检查本机用户权限。";
            HotkeyError.Visibility = Visibility.Visible;
            return;
        }
        if (autoStartFailed) return;

        ReloadFromSettings();
        if (!_imageHotkey.IsRegistered || !_hotkey.IsRegistered)
        {
            var name = _imageHotkey.IsRegistered ? "划词" : "截图翻译";
            HotkeyFailure($"其他设置已保存，{name}热键仍未生效，请更换组合键。");
            return;
        }
        // 回填之后才显示：ReloadFromSettings 会清掉各条临时提示，先显示会被一并清掉。
        ShowSaveHint();
    }

    private bool ValidateHotkeys(string text, string image)
    {
        HotkeyError.Visibility = Visibility.Collapsed;
        if (text == _settings.Hotkey && image == _settings.ImageHotkey) return true;
        if (text != _settings.Hotkey && !HotkeyService.TryParse(text, out _, out _))
            return HotkeyFailure("划词热键无效，请输入组合键，例如 Ctrl+Alt+T。", HotkeyBox);
        if (image != _settings.ImageHotkey && !HotkeyService.TryParse(image, out _, out _))
            return HotkeyFailure("截图翻译热键无效，请输入组合键，例如 Ctrl+Alt+S。", ImageHotkeyBox);
        if (HotkeyService.AreEquivalent(text, image))
            return HotkeyFailure("截图翻译与划词不能使用同一个热键。", ImageHotkeyBox);
        // 语音页可能已保存下次启动才生效的新键，单靠本次进程中的占用检查无法识别。
        if (image != _settings.ImageHotkey && HotkeyService.AreEquivalent(_settings.SpeechHotkey, image))
            return HotkeyFailure("截图翻译与语音翻译不能使用同一个热键。", ImageHotkeyBox);
        if (text != _settings.Hotkey && HotkeyService.AreEquivalent(_settings.SpeechHotkey, text))
            return HotkeyFailure("划词与语音翻译不能使用同一个热键。", HotkeyBox);
        return true;
    }

    private bool HotkeyFailure(string message, TextBox? box = null)
    {
        HotkeyError.Text = message;
        HotkeyError.Visibility = Visibility.Visible;
        box?.Focus();
        box?.SelectAll();
        HotkeyError.BringIntoView();
        return false;
    }

    /// <summary>
    /// v150：保存成功后给一条完整回执——哪些改动已立即生效、哪些要等下次启动。
    /// 停留 8 秒自动收起，免得「已保存」和之后未保存的改动同时挂在页面上。
    /// </summary>
    private void ShowSaveHint()
    {
        SaveHint.Text = _saveHintText;
        SaveHint.Visibility = Visibility.Visible;
        _saveHintTimer.Stop();
        _saveHintTimer.Start();
    }

    private void HideSaveHint()
    {
        _saveHintTimer.Stop();
        // 隐藏的同时清空文本：Visibility.Hidden 的元素仍留在 UIA 树里，
        // 不清空的话读屏仍会念出「已保存」，脚本也无法用 Name 判断它已收起。
        SaveHint.Text = string.Empty;
        SaveHint.Visibility = Visibility.Hidden;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        HideSaveHint();
        ReloadFromSettings(); // 丢弃未保存的改动：页面不像窗口那样会被重建
        RevertAppearance();
        Closed?.Invoke();
    }

    internal string PreviewThemeSetting => SelectedThemeSetting;

    internal string PreviewAccentSetting => ThemePalette.AccentSetting(_accent);

    internal void RefreshAccentChips() => UpdateAccentChips();

    /// <summary>下拉框当前选项对应的设置值；预览与保存都读它，避免两处 switch 走岔。</summary>
    private string SelectedThemeSetting => ThemeCombo.SelectedIndex switch
    {
        1 => ThemePalette.LightSetting,
        2 => ThemePalette.DarkSetting,
        _ => ThemePalette.SystemSetting,
    };

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 构造与 ReloadFromSettings 里设 SelectedIndex 也会走到这里，那时还没显示或在回填，别预览
        if (IsVisible && !_reloading) PreviewAppearance();
    }

    internal void PreviewFromTitleBar(string? theme, string? accent)
    {
        if (accent is not null) _accent = ThemePalette.ResolveAccent(accent);
        if (theme is not null) ThemeCombo.SelectedIndex = theme == ThemePalette.DarkSetting ? 2 : 1;
        else PreviewAppearance();
    }

    private void AccentChip_Click(object sender, RoutedEventArgs e)
    {
        _accent = ThemePalette.ResolveAccent((sender as FrameworkElement)?.Tag as string);
        PreviewAppearance();
    }

    /// <summary>
    /// 把「当前控件里的选择」直接铺到整个界面上，让用户不用重启就能看到效果（v84）。
    /// 只改运行时画刷与标题栏，不落盘；落盘仍然只发生在保存按钮里。
    /// </summary>
    private void PreviewAppearance()
    {
        App.ApplyAppearance(SelectedThemeSetting, ThemePalette.AccentSetting(_accent));
        // 色块显示的是「该色在当前主题下」的品牌色，换主题后必须重取值
        UpdateAccentChips();
    }

    /// <summary>退回 settings.json 里那套外观：取消或未保存切走页面时走这里。</summary>
    private void RevertAppearance()
        => App.ApplyAppearance(_settings.Theme, _settings.Accent);

    /// <summary>
    /// 三枚色块永远显示该强调色在**当前**主题下的品牌色（于是深色下看到的是深色那一支），
    /// 选中标记用正在运行的品牌色，未选中的用发丝线边框。
    /// </summary>
    private void UpdateAccentChips()
    {
        var chips = new (AccentTheme Accent, Button Chip, Border Dot)[]
        {
            (AccentTheme.Electro, AccentElectroChip, AccentElectroDot),
            (AccentTheme.Lake, AccentLakeChip, AccentLakeDot),
            (AccentTheme.Violet, AccentVioletChip, AccentVioletDot),
        };

        foreach (var (accent, chip, dot) in chips)
        {
            dot.Background = ThemeBridge.AccentSwatch(accent);
            var selected = accent == _accent;
            chip.SetResourceReference(BorderBrushProperty, selected ? "BrandBrush" : "BorderStrongBrush");
            chip.SetResourceReference(BackgroundProperty, selected ? "BrandFillBrush" : "SurfaceBrush");
            chip.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }
}
