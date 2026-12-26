using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace FastTranslation.Platform.Windows;

/// <summary>结果卡原文。一个只读文本框承载完整文本，切换布局时不替换选区或拼接省略号。</summary>
internal sealed class ResultCardSource : Grid
{
    private const int PreviewLines = 4;
    private const double InlineHeight = 54;
    private readonly ReadAloudButton _reader;
    private readonly Button _close;
    private readonly Button _toggle = Link("展开原文");
    private readonly Button _copy = Link("复制选中");
    private readonly TextBlock _label = new TextBlock { Text = "原文", FontSize = 12 }
        .Bind(TextBlock.ForegroundProperty, FtTheme.Keys.TextSecondary);
    private readonly TextBlock _direction = new TextBlock
    {
        FontSize = 11,
        VerticalAlignment = VerticalAlignment.Center,
        TextAlignment = TextAlignment.Right,
        MaxWidth = 220,
        TextTrimming = TextTrimming.CharacterEllipsis,
    }.Bind(TextBlock.ForegroundProperty, FtTheme.Keys.TextMuted);
    private readonly TextBox _text = new TextBox
    {
        Style = null, BorderThickness = new Thickness(0), Padding = new Thickness(0),
        Background = Brushes.Transparent, FontSize = 12, VerticalAlignment = VerticalAlignment.Top,
        IsReadOnly = true, IsUndoEnabled = false, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsInactiveSelectionHighlightEnabled = true,
        FocusVisualStyle = null, AllowDrop = false,
    }.Bind(TextBox.ForegroundProperty, FtTheme.Keys.TextSecondary);
    private readonly Grid _actions;
    private readonly Action _resize;
    private bool _expanded;
    private double _measuredWidth = double.NaN;
    private int _expandedLines;

    internal ResultCardSource(ReadAloudButton reader, Button close, Action resize)
    {
        _reader = reader;
        _close = close;
        _resize = resize;
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
            ColumnDefinitions.Add(new() { Width = width });
        _actions = new Grid { Margin = new Thickness(0, 0, 8, 0), Children = { _direction, _copy } };
        Add(reader, 0);
        Add(_label, 1);
        Add(_toggle, 1);
        Add(_actions, 2);
        Add(close, 3);
        Add(_text, 1);
        AutomationProperties.SetName(_text, "原文");
        AutomationProperties.SetHelpText(_text, "划选后按 Ctrl+C 复制，Ctrl+A 全选原文");
        _copy.ToolTip = "复制选中的原文 (Ctrl+C)";
        _text.PreviewMouseLeftButtonDown += Text_PreviewMouseLeftButtonDown;
        _text.SelectionChanged += Text_SelectionChanged;
        _text.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(Text_ScrollChanged));
        _toggle.Click += Toggle_Click;
        _copy.Click += (_, _) => _text.Copy();
        SetText(string.Empty, string.Empty);
    }

    private void Add(UIElement child, int column)
    {
        SetColumn(child, column);
        Children.Add(child);
    }

    private static Button Link(string label)
    {
        var link = new Button
        {
            Style = FtTheme.PillGhost(), FontSize = 12, Padding = new Thickness(4, 1, 4, 1),
            HorizontalAlignment = HorizontalAlignment.Left, Content = label,
        }.Bind(Button.ForegroundProperty, FtTheme.Keys.Brand);
        AutomationProperties.SetName(link, label);
        return link;
    }

    internal void SetText(string text, string direction)
    {
        _text.Text = text;
        _text.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _direction.Text = direction;
        _actions.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _copy.Visibility = Visibility.Collapsed;
        _direction.Visibility = Visibility.Visible;
        _label.Visibility = _toggle.Visibility = Visibility.Collapsed;
        _measuredWidth = double.NaN;
        SetExpanded(false);
        InvalidateMeasure();
        // 加载和成功时原文可能完全相同，滚动范围未变时也要在排版后恢复展开入口。
        if (text.Length > 0) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateToggle);
    }

    // 预览能否放下取决于实际字体、方向标签和可用宽度，按字符数判断会截掉宽字符和题目末项。
    protected override Size MeasureOverride(Size availableSize)
    {
        if (_text.Visibility == Visibility.Visible && _measuredWidth != availableSize.Width)
        {
            _measuredWidth = availableSize.Width;
            _reader.Measure(availableSize);
            _actions.Measure(availableSize);
            _close.Measure(availableSize);
            var inlineWidth = Math.Max(1, availableSize.Width - _reader.DesiredSize.Width
                - _actions.DesiredSize.Width - _close.DesiredSize.Width);
            _text.Measure(new Size(inlineWidth, double.PositiveInfinity));
            var wide = _text.DesiredSize.Height > InlineHeight;
            SetRow(_text, wide ? 1 : 0);
            SetColumn(_text, wide ? 0 : 1);
            SetColumnSpan(_text, wide ? 4 : 1);
            _text.Margin = wide ? new Thickness(0, 6, 0, 0) : new Thickness(0);
            _label.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        }
        return base.MeasureOverride(availableSize);
    }

    private void Text_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0) UpdateToggle();
    }

    private void UpdateToggle()
    {
        var wide = _text.Visibility == Visibility.Visible && GetRow(_text) == 1;
        var overflow = wide && (_expanded || _text.ExtentHeight > _text.ViewportHeight + 1);
        _toggle.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        _label.Visibility = wide && !overflow ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void LimitExpansion(double height)
    {
        var lineHeight = _text.FontFamily.LineSpacing * _text.FontSize;
        _expandedLines = Math.Max(PreviewLines + 1, (int)(Math.Min(height, 210) / lineHeight));
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        SetExpanded(!_expanded);
        _resize();
    }

    private void SetExpanded(bool expanded)
    {
        _expanded = expanded;
        _toggle.Content = expanded ? "收起原文" : "展开原文";
        AutomationProperties.SetName(_toggle, (string)_toggle.Content);
        // WPF 只要显式设置 MaxHeight（即便为正无穷）就不会应用 MaxLines。
        _text.MaxLines = expanded ? _expandedLines : PreviewLines;
        // Fluent 的滚动条浮在内容上方，展开时给行末留出滚动条的宽度。
        _text.Padding = expanded ? new Thickness(0, 0, 12, 0) : new Thickness(0);
        _text.VerticalScrollBarVisibility = expanded ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
        if (expanded || _text.Text.Length == 0) return;
        _text.Select(0, 0);
        _text.ScrollToHome();
    }

    private void Text_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 浮窗初显和操作按钮均不抢焦点。用户明确点原文才把 Ctrl+C 交给文本框。
        Window.GetWindow(this)?.Activate();
        _text.Focus();
    }

    private void Text_SelectionChanged(object sender, RoutedEventArgs e)
    {
        var selected = _text.SelectionLength > 0;
        _copy.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        _direction.Visibility = selected ? Visibility.Hidden : Visibility.Visible;
    }
}
