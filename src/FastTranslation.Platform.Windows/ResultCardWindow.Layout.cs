using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using FastTranslation.Core;
using V = FastTranslation.Platform.Windows.ResultCardVisuals;

namespace FastTranslation.Platform.Windows;

public sealed partial class ResultCardWindow
{
    private readonly Viewbox _mark = V.Mark();
    private readonly Grid _targetGroup = new();
    private readonly Button _direction = V.Action("切换目标语言");
    private readonly TextBlock _from = V.Paragraph("", 13, 20, FtTheme.Keys.TextSecondary);
    private readonly TextBlock _to = V.Paragraph("", 13, 20);
    private readonly Button _expand = V.Action("展开阅读", path: V.Expand);
    private readonly Button _saveButton = V.Action("保存", path: V.Bookmark);
    private readonly Button _close = V.Action("关闭", path: V.Close);
    private readonly Button _copyButton = V.Action("复制", "复制", V.Copy, primary: true);
    private readonly Button _replaceButton = V.Action("替换原文", "替换", V.Replace);
    private readonly Button _insertButton = V.Action("插入译文", "插入", V.Insert);
    private readonly Button _toggle = V.Action("展开原文", "原文", V.Down);
    private readonly Button _translation = V.Action("译文", "译文");
    private readonly Button _both = V.Action("对照", "对照");
    private readonly Button _original = V.Action("原文", "原文");
    private readonly Button _retry = V.Action("重试", "重试");
    private readonly DockPanel _header = new() { Height = 36 };
    private readonly Border _footer = new();
    private readonly StackPanel _viewActions = new() { Orientation = Orientation.Horizontal };
    private readonly Border _modes = new();
    private readonly ResultCardReading _reading = new();
    private readonly TextBlock _status = V.Paragraph("", 13, 20, FtTheme.Keys.Notice);
    private readonly ReadAloudButton _readSource = new() { Margin = new Thickness(1, 0, 0, 0) };
    private readonly ReadAloudButton _readTarget = new() { Margin = new Thickness(1, 0, 0, 0) };
    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Focusable = false, CanContentScroll = false, BorderThickness = new Thickness(0), Padding = new Thickness(0),
    };

    private Border CreateContent()
    {
        CreateHeader();
        CreateFooter();
        _status.TextWrapping = TextWrapping.Wrap;
        _status.Margin = new Thickness(0, 6, 0, 0);
        _scroll.Content = _reading;
        _scroll.PreviewMouseWheel += Scroll_PreviewMouseWheel;
        AutomationProperties.SetName(_scroll, "阅读区");
        DockPanel.SetDock(_header, Dock.Top);
        DockPanel.SetDock(_footer, Dock.Bottom);
        var content = new DockPanel { Children = { _header, _footer, _scroll } };
        var root = new Border
        {
            CornerRadius = new CornerRadius(15), BorderThickness = new Thickness(1), Child = content,
        }.Bind(Border.BackgroundProperty, FtTheme.Keys.Surface).Bind(Border.BorderBrushProperty, FtTheme.Keys.HairStrong);
        root.MouseLeftButtonDown += Root_MouseLeftButtonDown;
        return root;
    }

    private void CreateLanguageControls()
    {
        _from.VerticalAlignment = VerticalAlignment.Center;
        var separator = V.Paragraph("→", 15, 20, FtTheme.Keys.TextSecondary);
        var arrow = FtTheme.Icon(V.Down, FtTheme.Keys.TextSecondary);
        arrow.Width = arrow.Height = 10;
        arrow.StrokeThickness = 1.15;
        arrow.Margin = new Thickness(3, 0, 0, 0);
        // 文字和箭头的点击落在同一个语言按钮上。喇叭与按钮同级，播放不会触发切换语言。
        separator.IsHitTestVisible = _to.IsHitTestVisible = arrow.IsHitTestVisible = false;
        _targetGroup.Children.Add(_direction);
        var language = Row(separator, _to, _readTarget, arrow);
        language.Margin = new Thickness(2, 0, 5, 0);
        _targetGroup.Children.Add(language);
        _to.Margin = new Thickness(7, 0, 0, 0);
        _to.VerticalAlignment = separator.VerticalAlignment = VerticalAlignment.Center;
        _to.FontWeight = FontWeights.Medium;
        _from.TextWrapping = _to.TextWrapping = TextWrapping.NoWrap;
        _from.TextTrimming = _to.TextTrimming = TextTrimming.CharacterEllipsis;
        _direction.Click += Direction_Click;
    }

    private void CreateHeader()
    {
        CreateLanguageControls();
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Children = { _saveButton, _expand, _close },
        };
        DockPanel.SetDock(actions, Dock.Right);
        _header.Children.Add(actions);
        _header.Children.Add(_mark);
        _header.Children.Add(_spinner);
        _header.Children.Add(_from);
        _header.Children.Add(_readSource);
        _header.Children.Add(_targetGroup);
        // 隐藏目标语言会让朗读按钮停止播放。划选原文时，复制操作只替换装饰波纹。
        var ribbon = V.Ribbon();
        var copy = _reading.Source.CopySelection;
        copy.HorizontalAlignment = HorizontalAlignment.Center;
        copy.IsVisibleChanged += (_, _) =>
        {
            ribbon.Visibility = Visible(!copy.IsVisible);
            SizeLanguageLabels();
        };
        _header.Children.Add(new Grid { Children = { ribbon, copy } });
        _saveButton.Click += (_, _) => SaveRequested?.Invoke();
        _close.Click += (_, _) => Dismiss();
        _expand.Click += (_, _) => ChangeView(_reading.ToggleSize);
    }

    private void CreateFooter()
    {
        _copyButton.Width = 78;
        _copyButton.Margin = new Thickness(6, 0, 0, 0);
        _insertButton.Margin = new Thickness(0, 0, 4, 0);
        _toggle.Padding = new Thickness(2, 0, 6, 0);
        _toggle.SetResourceReference(Control.ForegroundProperty, FtTheme.Keys.TextSecondary);
        _modes.CornerRadius = new CornerRadius(8);
        _modes.BorderThickness = new Thickness(1);
        _modes.Padding = new Thickness(2);
        _modes.SetResourceReference(Border.BackgroundProperty, FtTheme.Keys.WindowBg);
        _modes.SetResourceReference(Border.BorderBrushProperty, FtTheme.Keys.Hair);
        _modes.Child = Row(_translation, _both, _original);
        foreach (var button in new[] { _translation, _both, _original })
        {
            button.Height = 28;
            button.Width = 48;
            button.Padding = new Thickness(0);
        }
        _footer.SetResourceReference(Border.BorderBrushProperty, FtTheme.Keys.Hair);
        _viewActions.Children.Add(_toggle);
        _viewActions.Children.Add(_modes);
        var right = Row(_insertButton, _replaceButton, _copyButton, _retry);
        right.HorizontalAlignment = HorizontalAlignment.Right;
        var actions = new DockPanel { Children = { _viewActions, right } };
        _footer.Child = new StackPanel { Children = { _status, actions } };
        _copyButton.Click += (_, _) => CopyRequested?.Invoke();
        _replaceButton.Click += (_, _) => ReplaceRequested?.Invoke();
        _insertButton.Click += (_, _) => InsertRequested?.Invoke();
        _retry.Click += (_, _) => RetryRequested?.Invoke();
        _toggle.Click += (_, _) => ChangeView(() => _reading.Switch(CardView.Source));
        _translation.Click += (_, _) => ChangeView(() => _reading.Switch(CardView.Translation));
        _both.Click += (_, _) => ChangeView(() => _reading.Switch(CardView.Both));
        _original.Click += (_, _) => ChangeView(() => _reading.Switch(CardView.Source));
    }

    private static StackPanel Row(params UIElement[] elements)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var item in elements) panel.Children.Add(item);
        return panel;
    }

    private void SetDirection(string? direction, string fallbackTarget)
    {
        var labels = direction?.Split('→');
        var source = labels is { Length: 2 } ? FriendlyName(labels[0]) : "原文";
        _from.Text = source == "自动检测" ? "自动" : source;
        _to.Text = FriendlyName(labels is { Length: 2 } ? labels[1] : LanguageCatalog.DisplayNameForApiName(fallbackTarget));
        _direction.ToolTip = $"切换目标语言 · {source} → {_to.Text}";
        _direction.IsEnabled = TargetLanguageRequested is not null;
        _targetGroup.Visibility = Visible(_to.Text.Length > 0);
    }

    private static string FriendlyName(string label) => label.Trim() switch
    {
        "中文(简体)" => "简体中文",
        "中文(繁体)" => "繁体中文",
        var name => name,
    };

    private void ChangeView(Action change)
    {
        var location = _reading.Locate(_scroll);
        var progress = _scroll.ScrollableHeight > 0 ? _scroll.VerticalOffset / _scroll.ScrollableHeight : 0;
        change();
        SetCopyState(false);
        UpdateControls();
        MeasureCard();
        _window.UpdateLayout();
        _reading.Restore(_scroll, location, progress);
        ClampAfterLayout();
    }

    private void UpdateControls()
    {
        var longForm = _reading.LongForm;
        var enlarged = _reading.Expanded;
        var ready = _result is { Succeeded: true };
        _expand.Visibility = Visible(longForm);
        _modes.Visibility = Visible(longForm && ready);
        _both.Visibility = Visible(_reading.CanCompare);
        _toggle.Visibility = Visible(!longForm && _reading.Source.Text.Length > 0);
        V.SetAction(_expand, enlarged ? "收起阅读" : "展开阅读", "", enlarged ? V.Shrink : V.Expand);
        V.SetAction(_toggle, _reading.SourceOpen ? "收起原文" : "展开原文", "原文", _reading.SourceOpen ? V.Up : V.Down);
        SetSelected(_translation, _reading.View == CardView.Translation);
        SetSelected(_both, _reading.View == CardView.Both);
        SetSelected(_original, _reading.View == CardView.Source);
    }

    private static void SetSelected(Button button, bool selected)
    {
        button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        button.SetResourceReference(Control.ForegroundProperty, selected ? FtTheme.Keys.BrandText : FtTheme.Keys.TextSecondary);
        if (selected)
        {
            button.SetResourceReference(Control.BackgroundProperty, FtTheme.Keys.Surface);
            button.SetResourceReference(Control.BorderBrushProperty, FtTheme.Keys.HairStrong);
            button.BorderThickness = new Thickness(1);
        }
        else
        {
            button.ClearValue(Control.BackgroundProperty);
            button.BorderThickness = new Thickness(0);
        }
    }

    private void MeasureCard()
    {
        var monitor = MonitorWorkArea.ForPoint(_lastAnchor);
        var longForm = _reading.LongForm;
        var enlarged = _reading.Expanded;
        var width = enlarged ? 692 : longForm ? 544 : ResultCardReading.ShortWidth;
        _window.Width = Math.Min(width, monitor.Width);
        _window.MaxHeight = Math.Min(enlarged ? 756 : 564, monitor.Height * (enlarged ? 0.78 : 0.6));
        var side = enlarged ? 28 : longForm ? 22 : 18;
        _header.Margin = new Thickness(side, longForm ? 9 : 11, side - 8, longForm ? 11 : 10);
        _footer.Margin = new Thickness(side, longForm ? 10 : 17, side, longForm ? 13 : 15);
        _footer.BorderThickness = new Thickness(0, longForm ? 1 : 0, 0, 0);
        _footer.Padding = new Thickness(0, longForm ? 11 : 0, 0, 0);
        _scroll.Margin = new Thickness(side, 0, 5, 0);
        _reading.Margin = new Thickness(0, 0, side - 5, 0);
        // 高缩放窄屏先让阅读切换另起一行，保留全部写入按钮及其完整点击区域。
        var available = _window.Width - side * 2 - 2;
        var stack = available < (longForm ? 420 : 330) && _insertButton.Visibility == Visibility.Visible;
        DockPanel.SetDock(_viewActions, stack ? Dock.Top : Dock.Left);
        _viewActions.Margin = new Thickness(0, 0, 0, stack ? 6 : 0);
        SizeLanguageLabels();
    }

    private void SizeLanguageLabels()
    {
        var available = _window.Width - _header.Margin.Left * 2 - 2;
        var copy = _reading.Source.CopySelection;
        copy.Measure(new Size(double.PositiveInfinity, _header.Height));
        var speakerWidth = _readTarget.Visibility == Visibility.Visible ? _readTarget.Width + _readTarget.Margin.Left : 0;
        var fixedWidth = (_reading.LongForm ? 194 : 162) + speakerWidth + copy.DesiredSize.Width;
        _from.MaxWidth = _to.MaxWidth = Math.Clamp((available - fixedWidth) / 2, 16, 100);
    }

    private void Scroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_scroll.ScrollableHeight <= 0) return;
        _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset - e.Delta * 0.65);
        e.Handled = true;
    }

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed || _reading.Source.IsMouseOver) return;
        _window.DragMove();
    }
}
