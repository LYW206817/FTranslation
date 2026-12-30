using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FastTranslation.Core;
using FastTranslation.Core.Account;
using FastTranslation.Platform.Windows;
using FastTranslation.Providers.QwenMt;

namespace FastTranslation.App.Pages;

/// <summary>
/// 首页：一张纸、一个翻译按钮、一份结果。它就是 v47 主窗口的内容搬到页面里——侧边栏和
/// 账号区块留在窗口中。
/// </summary>
public partial class MainPage : UserControl
{
    private const string ResultPlaceholder = "输入或粘贴文本，点击翻译；或在任意应用里划词使用小工具条。";
    private readonly TranslationService _translation;
    private readonly Func<AppSettings> _settings;
    private readonly SettingsService _settingsService;
    private readonly ISecretStore _secrets;
    private readonly AccountCoordinator _account;
    private CancellationTokenSource? _translateCts;
    private TranslationResult? _lastResult;
    private long _resultGeneration;

    internal bool IsTranslating => _translateCts is not null;
    internal bool HasInput => InputBox.Text.Length > 0;

    /// <summary>「配置 Key」需要设置页，但页面不能自己切换页面。</summary>
    public event Action? SettingsRequested;

    /// <summary>「截图翻译」跑的是和托盘同一套取图流程；由宿主转发。</summary>
    public event Action? ScreenshotRequested;

    /// <summary>保存撞上了订阅闸门；宿主知道怎么去套餐页。</summary>
    public event Action? PlanRequested;

    public MainPage(
        TranslationService translation,
        AccountCoordinator account,
        Func<AppSettings> settings,
        SettingsService settingsService,
        ISecretStore secrets,
        WindowsReadAloud? readAloud = null)
    {
        InitializeComponent();
        _translation = translation;
        _account = account;
        _settings = settings;
        _settingsService = settingsService;
        _secrets = secrets;
        ReadInput.Connect(readAloud, "朗读原文");
        ReadResult.Connect(readAloud, "朗读译文");

        TargetCombo.Items.Add(new ComboBoxItem { Content = "自动（中英互译）", Tag = "auto" });
        foreach (var lang in LanguageCatalog.Languages)
        {
            TargetCombo.Items.Add(new ComboBoxItem { Content = lang.DisplayName, Tag = lang.Code });
        }
        RefreshTargetLanguage();
        ModelLabel.Text = _settings().Model;
        RefreshKeyStatus();
    }

    internal void RefreshHotkeys(bool imageRegistered)
    {
        var settings = _settings();
        var imageKey = imageRegistered ? settings.ImageHotkey : "快捷键未生效";
        HotkeyHint.Text = $"划词 {settings.Hotkey}     截图翻译 {imageKey}";
        ScreenshotButton.ToolTip = imageRegistered
            ? $"选取屏幕区域翻译（{imageKey}）"
            : $"截图快捷键 {settings.ImageHotkey} 未生效，请到设置中更换";
    }

    internal void RefreshTargetLanguage()
    {
        var tag = _settings().TargetLanguage;
        for (var i = 0; i < TargetCombo.Items.Count; i++)
        {
            if (TargetCombo.Items[i] is ComboBoxItem item && (string)item.Tag == tag)
            {
                TargetCombo.SelectedIndex = i;
                return;
            }
        }
        TargetCombo.SelectedIndex = 0;
    }

    private void TargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var settings = _settings();
        var tag = (TargetCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        if (tag is not null && tag != settings.TargetLanguage)
        {
            settings.TargetLanguage = tag;
            if (!_settingsService.TrySave(settings)) ToastWindow.Show("翻译方向仅本次生效，未能保存到本机。");
        }
    }

    private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ReadInput.SetText(InputBox.Text);
        TranslateButton.IsEnabled = !string.IsNullOrWhiteSpace(InputBox.Text);
        UpdateInputHintVisibility();
        UpdateClearAvailability();
    }

    // v284：占位提示只在「空且未聚焦」时出现。聚焦后光标停在索引 0，若保留提示，
    // 插入光标会压在「输」字起笔上，看起来像紧挨着提示文字的一根竖线。
    private void InputBox_FocusChanged(object sender, KeyboardFocusChangedEventArgs e) =>
        UpdateInputHintVisibility();

    private void UpdateInputHintVisibility() =>
        InputHint.Visibility = InputBox.Text.Length == 0 && !InputBox.IsKeyboardFocused
            ? Visibility.Visible : Visibility.Collapsed;

    private void InputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            if (TranslateButton.IsEnabled) TranslateButton_Click(this, e);
        }
    }

    private async void TranslateButton_Click(object sender, RoutedEventArgs e)
    {
        var text = InputBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;

        var generation = _account.SessionGeneration;
        BeginTranslation();
        using var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _translateCts, cts);
        // 取消回调属于旧请求，即使它抛错也不能拦住新输入。
        try { previous?.Cancel(); }
        catch (AggregateException ex) { System.Diagnostics.Debug.WriteLine($"cancel translation: {ex.GetType().Name}"); }

        try
        {
            var result = await _translation.TranslateAsync(text, _settings(), cts.Token);
            if (cts.IsCancellationRequested || generation != _account.SessionGeneration) return;
            if (!result.Succeeded)
            {
                ShowTranslationError(result.Error?.Message ?? "翻译失败");
                return;
            }

            ResultBlock.Text = result.TranslatedText;
            ReadResult.SetText(result.TranslatedText, result.TargetLanguage);
            ResultBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            CopyResultButton.IsEnabled = true;
            SaveButton.IsEnabled = true;
            ClearResultButton.IsEnabled = true;
            UpdateClearAvailability();
            // 划词和设置页都能改变下一次翻译的方向，保存仍须绑定当前译文和未经规范化的原文。
            _lastResult = result with { RequestText = text };
        }
        catch (Exception)
        {
            // async void 的异常会直接终结 UI 线程；翻译链路失败只该毁掉这一次结果。
            if (!cts.IsCancellationRequested && generation == _account.SessionGeneration)
                ShowTranslationError("翻译失败，请稍后再试");
        }
        finally
        {
            // v253：连续翻译时曾反复取消已释放的请求。只撤下本次登记，不能清掉后来的请求。
            if (ReferenceEquals(Interlocked.CompareExchange(ref _translateCts, null, cts), cts))
                TranslateButton.IsEnabled = !string.IsNullOrWhiteSpace(InputBox.Text);
        }
    }

    private void BeginTranslation()
    {
        ReadResult.SetText(null);
        TranslateButton.IsEnabled = false;
        ResultBlock.Text = "正在翻译…";
        // 新一笔结果从「保存」开始，旧保存请求回包时也不能改写它的按钮。
        _resultGeneration++;
        SaveButton.Content = "保存";
        CopyResultButton.IsEnabled = false;
        SaveButton.IsEnabled = false;
        ClearResultButton.IsEnabled = true;
        UpdateClearAvailability();
        _lastResult = null;
    }

    private void ShowTranslationError(string message)
    {
        ReadResult.SetText(null);
        // v143：失败文案原来沿用正文颜色，读起来像一条正常译文。
        ResultBlock.Text = message;
        ResultBlock.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
        ClearResultButton.IsEnabled = true;
        UpdateClearAvailability();
    }

    /// <summary>注销也要清理 WPF 的撤销栈，避免另一账号用 Ctrl+Z 恢复原文。</summary>
    internal void ResetForAccountChange()
    {
        CancelTranslation();
        var undo = InputBox.IsUndoEnabled;
        InputBox.IsUndoEnabled = false;
        InputBox.Clear();
        InputBox.IsUndoEnabled = undo;
        ResetResult();
    }

    private void ClearInputButton_Click(object sender, RoutedEventArgs e)
    {
        CancelTranslation();
        if (InputBox.Text.Length > 0) InputBox.Text = string.Empty;
        ResetResult();
        InputBox.Focus();
    }

    private void ClearResultButton_Click(object sender, RoutedEventArgs e)
    {
        CancelTranslation();
        ResetResult();
    }

    private void CancelTranslation()
    {
        var cts = Interlocked.Exchange(ref _translateCts, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (AggregateException ex) { System.Diagnostics.Debug.WriteLine($"cancel translation: {ex.GetType().Name}"); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// v284：把译文卡恢复为空状态。递增结果代次，让清空前已经发出的保存请求不能在清空后
    /// 再把「已保存/保存失败」写回按钮。
    /// </summary>
    private void ResetResult()
    {
        _resultGeneration++;
        _lastResult = null;
        ReadResult.SetText(null);
        ResultBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        ResultBlock.Text = ResultPlaceholder;
        CopyResultButton.IsEnabled = false;
        SaveButton.Content = "存到单词本";
        SaveButton.IsEnabled = false;
        ClearResultButton.IsEnabled = false;
        TranslateButton.IsEnabled = !string.IsNullOrWhiteSpace(InputBox.Text);
        UpdateClearAvailability();
    }

    // 「清空」在没有原文但译文仍在（例如手动删了原文）时也要能把整张页清掉。
    private void UpdateClearAvailability()
    {
        ClearInputButton.IsEnabled = InputBox.Text.Length > 0 || ClearResultButton.IsEnabled;
    }

    private void CopyResultButton_Click(object sender, RoutedEventArgs e)
    {
        try { ClipboardService.SetText(ResultBlock.Text); }
        catch (System.Runtime.InteropServices.COMException)
        {
            ToastWindow.Show("剪贴板被占用，请再试一次");
        }
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveButton.IsEnabled || _lastResult is not { } result) return;
        var resultGeneration = _resultGeneration;
        var accountGeneration = _account.SessionGeneration;
        SaveButton.IsEnabled = false;
        var original = SaveButton.Content;
        SaveButton.Content = "保存中…";
        try
        {
            // 首页不指定分类，交给服务端判断；来源就是本程序，不额外记录。
            var saved = await _account.SaveNoteAsync(
                kind: null,
                sourceText: result.RequestText,
                targetText: result.TranslatedText,
                sourceLang: LanguageOrAuto(result.SourceLanguage),
                targetLang: LanguageOrAuto(result.TargetLanguage),
                model: result.Model,
                originApp: string.Empty,
                cancellationToken: CancellationToken.None,
                dictionary: result.Dictionary);

            // 切账号后不能提示前一个账号的结果；只切了译文时仍可提示保存成功。
            var sameResult = resultGeneration == _resultGeneration;
            if (accountGeneration != _account.SessionGeneration)
            {
                if (sameResult) RestoreSaveButton(original);
                return;
            }
            if (saved.Succeeded)
            {
                if (sameResult) SaveButton.Content = "已保存";
                ToastWindow.ShowNoteSaved(saved.Value!.Kind);
                return;
            }
            if (sameResult) ShowSaveError(saved.Error!, original);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"manual note save failed: {ex.GetType().Name}");
            if (resultGeneration != _resultGeneration) return;
            RestoreSaveButton(accountGeneration == _account.SessionGeneration ? "保存失败" : original);
        }
    }

    private static string LanguageOrAuto(string? language) =>
        string.IsNullOrWhiteSpace(language) ? "auto" : language;

    private void ShowSaveError(AccountError error, object? original)
    {
        if (error.Code is AccountErrorCode.NotSignedIn or AccountErrorCode.SubscriptionRequired)
        {
            RestoreSaveButton(original);
            PlanRequested?.Invoke();
            return;
        }
        RestoreSaveButton("保存失败");
        ReadResult.SetText(null);
        ResultBlock.Text = error.Display;
    }

    private void RestoreSaveButton(object? content)
    {
        SaveButton.Content = content;
        SaveButton.IsEnabled = true;
    }

    private void ScreenshotButton_Click(object sender, RoutedEventArgs e) => ScreenshotRequested?.Invoke();

    private void KeyButton_Click(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    /// <summary>由窗口在 Key 变更后调用，也在页面重新回到视野时调用。</summary>
    public void RefreshKeyStatus()
    {
        var hasKey = !string.IsNullOrWhiteSpace(_secrets.LoadSecret(QwenMtProvider.ApiKeySecretName));
        // v184：登录才是翻译的前置条件，自带 Key 只决定额度用尽后还能不能继续；
        // 这行文案要说清两者的关系，否则「已配置 Key」会被读成「现在能翻译了」。
        KeyStatus.Text = hasKey
            ? "API Key：已配置（额度用尽后回落）"
            : "API Key：未配置（登录后可用免费额度）";
        KeyButton.Visibility = hasKey ? Visibility.Collapsed : Visibility.Visible;
    }
}
