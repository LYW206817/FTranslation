using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace FastTranslation.Platform.Windows;

public sealed partial class ImageResultWindow
{
    private static TextBox ResultTextBox(bool isReadOnly) => new TextBox
    {
        AcceptsReturn = true,
        IsReadOnly = isReadOnly,
        TextWrapping = TextWrapping.Wrap,
        VerticalContentAlignment = VerticalAlignment.Stretch,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        FontSize = 13,
        Padding = new Thickness(6, 4, 6, 4),
    }.Bind(TextBox.BackgroundProperty, FtTheme.Keys.WindowBg)
     .Bind(TextBox.ForegroundProperty, FtTheme.Keys.TextPrimary);

    private DockPanel CreateTextPanel(string title, string resizeLabel, TextBox box, ReadAloudButton reader, TextBlock? status = null)
    {
        var label = new TextBlock { Text = title, FontSize = 12, VerticalAlignment = VerticalAlignment.Center }
            .Bind(TextBlock.ForegroundProperty, FtTheme.Keys.TextSecondary);
        AutomationProperties.SetLabeledBy(box, label);
        var heading = new DockPanel { Margin = new Thickness(0, 3, 0, 1), Height = 26 };
        reader.Margin = new Thickness(4, 0, 0, 0);
        heading.Children.Add(label);
        heading.Children.Add(reader);
        reader.HorizontalAlignment = HorizontalAlignment.Left;
        if (status is not null)
        {
            status.TextAlignment = TextAlignment.Right;
            status.VerticalAlignment = VerticalAlignment.Center;
            heading.Children.Add(status);
        }

        var panel = new DockPanel();
        var grip = CreateTextGrip(panel, resizeLabel);
        DockPanel.SetDock(heading, Dock.Top);
        DockPanel.SetDock(grip, Dock.Bottom);
        panel.Children.Add(heading);
        panel.Children.Add(grip);
        panel.Children.Add(box);
        return panel;
    }

    private Thumb CreateTextGrip(DockPanel panel, string label)
    {
        var grip = new Thumb
        {
            Cursor = Cursors.SizeNS,
            Height = 10,
            Focusable = true,
            ToolTip = label + "（可拖动或使用上下方向键）",
            Template = TextGripTemplate(),
        };
        AutomationProperties.SetName(grip, label);
        var startingHeight = 0d;
        var startingTop = 0d;
        grip.DragStarted += (_, _) =>
        {
            startingHeight = panel.Height;
            startingTop = grip.TranslatePoint(new Point(), _window).Y;
        };
        grip.DragDelta += (_, e) =>
        {
            // 文本区会随高度调整而移动，Thumb 的局部坐标差要加回手柄位移，才是实际拖动距离。
            var top = grip.TranslatePoint(new Point(), _window).Y;
            ResizeTextPanel(panel, startingHeight + e.VerticalChange + top - startingTop);
        };
        grip.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Up or Key.Down)) return;
            e.Handled = true;
            ResizeTextPanel(panel, panel.Height + (e.Key == Key.Up ? -TextResizeStep : TextResizeStep));
        };
        return grip;
    }

    private static ControlTemplate TextGripTemplate()
    {
        var hitArea = new FrameworkElementFactory(typeof(Border));
        hitArea.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var handle = new FrameworkElementFactory(typeof(Border), "Handle");
        handle.SetValue(FrameworkElement.WidthProperty, 28d);
        handle.SetValue(FrameworkElement.HeightProperty, 2d);
        handle.SetValue(Border.CornerRadiusProperty, new CornerRadius(1));
        handle.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        handle.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        handle.SetResourceReference(Border.BackgroundProperty, FtTheme.Keys.TextMuted);
        hitArea.AppendChild(handle);

        var template = new ControlTemplate(typeof(Thumb)) { VisualTree = hitArea };
        foreach (var property in new[] { UIElement.IsMouseOverProperty, UIElement.IsKeyboardFocusedProperty, Thumb.IsDraggingProperty })
        {
            var active = new Trigger { Property = property, Value = true };
            active.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension(FtTheme.Keys.Brand), "Handle"));
            template.Triggers.Add(active);
        }
        return template;
    }

    private void FitTextPanels()
    {
        if (_textHost.Visibility != Visibility.Visible) return;
        var bilingual = _translatedHost.Visibility == Visibility.Visible;
        var count = bilingual ? 2 : 1;
        var available = AvailableTextHeight(count);
        var defaultHeight = _hasPictureSpace
            ? (bilingual ? DefaultBilingualPanelHeight : DefaultOriginalPanelHeight)
            : available / count;
        var original = _preferredOriginalHeight ?? defaultHeight;
        var translation = bilingual ? _preferredTranslationHeight ?? defaultHeight : 0;

        // 缩小窗口时两框共享可用高度，但只收紧当前布局，窗口拉大后可恢复用户拖好的高度。
        var minimum = count * MinTextPanelHeight;
        var scale = Math.Min(1, (available - minimum) / Math.Max(1, original + translation - minimum));
        _recognizedHost.Height = MinTextPanelHeight + (original - MinTextPanelHeight) * scale;
        if (bilingual) _translatedHost.Height = MinTextPanelHeight + (translation - MinTextPanelHeight) * scale;
    }

    private void ResizeTextPanel(DockPanel panel, double requested)
    {
        var bilingual = _translatedHost.Visibility == Visibility.Visible;
        var available = AvailableTextHeight(bilingual ? 2 : 1);
        var sibling = ReferenceEquals(panel, _recognizedHost) ? _translatedHost : _recognizedHost;
        // 有译图时只借图区空间；仅文字已经填满窗口时，才压缩另一框，并守住它的最小高度。
        var reserved = bilingual ? (_hasPictureSpace ? sibling.Height : MinTextPanelHeight) : 0;
        var height = Math.Clamp(requested, MinTextPanelHeight, Math.Max(MinTextPanelHeight, available - reserved));
        SetPreferredTextHeight(panel, height);
        if (bilingual && sibling.Height > available - height)
            SetPreferredTextHeight(sibling, available - height);
    }

    private void SetPreferredTextHeight(DockPanel panel, double height)
    {
        panel.Height = height;
        if (ReferenceEquals(panel, _recognizedHost)) _preferredOriginalHeight = height;
        else _preferredTranslationHeight = height;
    }

    private double AvailableTextHeight(int count)
    {
        // ShowResult 有时在第一次显示前执行，此时须先测标题行才能预留不会跳动的图区。
        _header.Measure(new Size(_window.Width, double.PositiveInfinity));
        var height = Math.Max(_window.MinHeight, _window.Height) - ContentMargin.Top - ContentMargin.Bottom
            - WindowBorder.Top - WindowBorder.Bottom - _header.DesiredSize.Height;
        return Math.Max(MinTextPanelHeight * count, height - (_hasPictureSpace ? MinPictureHeight : 0));
    }

    private void ShowText(string? recognized)
    {
        _textHost.Visibility = recognized is null ? Visibility.Collapsed : Visibility.Visible;
        _saveNote.IsEnabled = recognized is not null && !_saved;

        // 译图回包会再次展示同一段文字。不重填输入框，才能保留用户改过的原文和当前的译文选区。
        var original = recognized?.Trim() ?? string.Empty;
        if (recognized is null || !string.Equals(_recognizedOriginal, original, StringComparison.Ordinal))
        {
            _recognized.Text = recognized ?? string.Empty;
            _recognizedOriginal = original;
        }

        var translated = recognized is null ? string.Empty : _noteContext.TargetText;
        _translatedHost.Visibility = string.IsNullOrWhiteSpace(translated) ? Visibility.Collapsed : Visibility.Visible;
        if (!string.Equals(_translated.Text, translated, StringComparison.Ordinal)) _translated.Text = translated;
        _readTranslation.SetText(translated, _noteContext.TargetLang);
    }
}
