using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FastTranslation.Platform.Windows;

/// <summary>原文保留完整字符串，选中与 Ctrl+A 始终针对原文。滚动统一交给外层阅读区。</summary>
internal sealed class ResultCardSource : TextBox
{
    internal Button CopySelection { get; } = ResultCardVisuals.Action("复制选中", "复制选中");

    internal ResultCardSource()
    {
        Style = null;
        BorderThickness = Padding = new Thickness(0);
        Background = Brushes.Transparent;
        FontFamily = FtTheme.UiFont;
        IsReadOnly = true;
        IsUndoEnabled = AllowDrop = false;
        AcceptsReturn = IsInactiveSelectionHighlightEnabled = true;
        TextWrapping = TextWrapping.Wrap;
        HorizontalScrollBarVisibility = VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        FocusVisualStyle = null;
        AutomationProperties.SetName(this, "原文");
        AutomationProperties.SetHelpText(this, "划选后按 Ctrl+C 复制，Ctrl+A 全选原文");
        CopySelection.SetResourceReference(ForegroundProperty, FtTheme.Keys.BrandText);
        CopySelection.Visibility = Visibility.Collapsed;
        CopySelection.Click += (_, _) => Copy();
        SelectionChanged += (_, _) => CopySelection.Visibility =
            SelectionLength > 0 && IsVisible ? Visibility.Visible : Visibility.Collapsed;
        PreviewMouseLeftButtonDown += Text_PreviewMouseLeftButtonDown;
    }

    internal void Present(bool visible, bool longForm, bool enlarged)
    {
        if (!visible) Select(0, 0);
        Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        FontSize = longForm ? enlarged ? 17 : 16 : 14;
        TextBlock.SetLineHeight(this, longForm ? enlarged ? 29 : 26 : 22);
        TextBlock.SetLineStackingStrategy(this, LineStackingStrategy.BlockLineHeight);
        SetResourceReference(ForegroundProperty, longForm ? FtTheme.Keys.TextPrimary : FtTheme.Keys.TextSecondary);
        Margin = longForm ? new Thickness(0) : new Thickness(0, 12, 0, 0);
    }

    private void Text_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 只有用户主动在原文中划选，才把 Ctrl+C 交给卡片。
        Window.GetWindow(this)?.Activate();
        Focus();
    }
}
