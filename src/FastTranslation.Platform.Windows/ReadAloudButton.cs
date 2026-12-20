using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace FastTranslation.Platform.Windows;

/// <summary>翻译文字旁的朗读开关。隐藏、换页及替换内容时，只停止自己的一段。</summary>
public sealed class ReadAloudButton : Button
{
    private const string Speaker = "M 2,6 H 5 L 9,2.5 V 13.5 L 5,10 H 2 Z M 11.5,5.5 Q 14,8 11.5,10.5 M 14,3 Q 18,8 14,13";
    private const string Stop = "M 3,3 H 13 V 13 H 3 Z";
    private WindowsReadAloud? _reader;
    private string _label = "朗读原文";
    private string? _text;
    private string? _language;

    /// <summary>图形与按钮热区分开，沿用结果卡的透明按钮样式。</summary>
    public ReadAloudButton()
    {
        Resources.MergedDictionaries.Add(FtTheme.Resources);
        Style = FtTheme.RoundGhost();
        Width = Height = 26;
        Padding = new Thickness(0);
        Visibility = Visibility.Collapsed;
        IsVisibleChanged += (_, _) => UpdateSubscription();
        Unloaded += (_, _) => Disconnect();
    }

    /// <summary>把入口接到应用级通道，原文与译文使用不同的无障碍名称。</summary>
    public void Connect(WindowsReadAloud? reader, string label)
    {
        Disconnect();
        _reader = reader;
        _label = label;
        UpdateSubscription();
    }

    /// <summary>传入可朗读的完整文字；空值表示尚无结果，不能播放占位提示。</summary>
    public void SetText(string? text, string? language = null)
    {
        // 迟到的译图可能再次显示同一段文字，不要打断正在播放的内容。
        if (_text == text && _language == language) return;
        _reader?.StopOwned(this);
        _text = text;
        _language = language;
        Visibility = _reader is not null && !string.IsNullOrWhiteSpace(text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSubscription()
    {
        if (_reader is null) return;
        if (!IsVisible)
        {
            Disconnect();
            return;
        }
        _reader.Changed -= Refresh;
        _reader.Changed += Refresh;
        Refresh();
    }

    private void Disconnect()
    {
        if (_reader is null) return;
        _reader.Changed -= Refresh;
        _reader.StopOwned(this);
    }

    /// <inheritdoc/>
    protected override void OnClick()
    {
        base.OnClick();
        if (IsVisible && _reader is not null && _text is not null)
            _ = _reader.ToggleAsync(this, _text, _language);
    }

    private void Refresh()
    {
        var playing = _reader?.IsPlaying(this) == true;
        var label = playing ? "停止朗读" : _label;
        if (Equals(ToolTip, label)) return;
        var icon = FtTheme.Icon(playing ? Stop : Speaker, playing ? FtTheme.Keys.Brand : FtTheme.Keys.TextSecondary);
        if (playing)
        {
            icon.Width = icon.Height = 10;
            icon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, FtTheme.Keys.Brand);
        }
        Content = icon;
        ToolTip = label;
        AutomationProperties.SetName(this, label);
    }
}
