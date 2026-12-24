using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using FastTranslation.Core;
using FastTranslation.Core.Speech;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App.Speech;

public sealed partial class SpeechWindow
{
    private const double MinControlsBackdropOpacity = 0.80;
    private double _previewHeight;

    internal event Action? AppearanceCommitted;
    internal int BackgroundTransparency => (int)TransparencySlider.Value;
    internal int FontScale => (int)FontScaleSlider.Value;
    internal CaptionColors Colors { get; private set; } = CaptionColors.Default;

    internal void SetAppearance(AppSettings settings)
    {
        if (TextSwatches.Children.Count == 0)
        {
            AddSwatches(TextSwatches, CaptionColors.Texts, "文字");
            AddSwatches(BackgroundSwatches, CaptionColors.Backgrounds, "背景");
        }
        ApplyColors(settings.SpeechColors);
        TransparencySlider.Value = settings.SpeechBackgroundTransparency;
        FontScaleSlider.Value = settings.SpeechFontScale;
        // 首次 Show 以 WPF 的 Height 建窗；只改尚未显示的 HWND 会被 XAML 初值覆盖。
        if (!IsLoaded) Height = HeightForFont(Width, Height, FontScale);
    }

    private void AddSwatches(StackPanel group, IReadOnlyDictionary<string, string> palette, string label)
    {
        foreach (var (hex, name) in palette)
        {
            var button = new RadioButton
            {
                Tag = hex, ToolTip = name, Style = (Style)FindResource("CaptionSwatch"),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex))
            };
            AutomationProperties.SetName(button, label + " · " + name);
            button.Checked += Swatch_Checked;
            group.Children.Add(button);
        }
    }

    private void Swatch_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string hex } button) return;
        var chosen = button.Parent == TextSwatches ? Colors.WithText(hex) : Colors.WithBackground(hex);
        if (chosen != Colors) ApplyColors(chosen);
    }

    private void ApplyColors(CaptionColors colors)
    {
        Colors = colors;
        ThemeBridge.SetCaptionColors(Resources, colors);
        // 全文只对滚动视口投影，长记录不逐段创建效果。
        var shadow = new DropShadowEffect
        {
            Color = colors.UsesLightBackground() ? System.Windows.Media.Colors.White : System.Windows.Media.Colors.Black,
            Opacity = 0.9, BlurRadius = 4, ShadowDepth = 1, Direction = 270
        };
        shadow.Freeze();
        MoviePanel.Effect = LineScroll.Effect = shadow;
        foreach (RadioButton choice in TextSwatches.Children) choice.IsChecked = Equals(choice.Tag, colors.Text);
        foreach (RadioButton choice in BackgroundSwatches.Children) choice.IsChecked = Equals(choice.Tag, colors.Background);
    }

    private void Appearance_Click(object sender, RoutedEventArgs e)
    {
        // Popup 不跟着宿主移动。预留最大字号会向上扩出的正文高度，拖动过程中滑轨保持原位。
        // 若屏幕上方放不下，候选位置从整窗下缘算起，而不是从按钮下缘盖在字幕上。
        var maxHeight = IsMovie ? HeightForFont(ActualWidth, ActualHeight, AppSettings.MaxSpeechFontScale) : ActualHeight;
        var reserve = Math.Max(0, maxHeight - ActualHeight - ControlsBar.ActualHeight);
        AppearancePopup.PlacementRectangle = new Rect(0, -reserve, AppearanceButton.ActualWidth, ActualHeight + reserve + 8);
        AppearancePopup.IsOpen = !AppearancePopup.IsOpen;
    }

    private void AppearancePopup_Opened(object? sender, EventArgs e)
    {
        _previewHeight = IsMovie ? ActualHeight : _otherSize.Height;
        UpdateControls();
        TransparencySlider.Focus();
    }

    private void AppearancePopup_Closed(object? sender, EventArgs e)
    {
        UpdateControls();
        AppearanceCommitted?.Invoke();
    }

    private void Appearance_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        AppearancePopup.IsOpen = false;
        AppearanceButton.Focus();
    }

    private void ResetAppearance_Click(object sender, RoutedEventArgs e) => SetAppearance(AppSettings.Default());

    private void Transparency_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // 分层窗口像素的透明度为零时鼠标会穿透。留一档最小 alpha，才能悬停唤回操作条。
        var opacity = Math.Max(1d / byte.MaxValue, 1 - e.NewValue / 100);
        Backdrop.Opacity = opacity;
        // 只补足叠加后的对比度，避免背景已经够深时仍叠出一条色带。
        ControlsShade.Opacity = opacity < MinControlsBackdropOpacity
            ? (MinControlsBackdropOpacity - opacity) / (1 - opacity)
            : 0;
    }

    private void FontScale_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsVisible && AppearancePopup.IsOpen)
        {
            var width = IsMovie ? ActualWidth : _otherSize.Width;
            var size = new Size(width, HeightForFont(width, _previewHeight, FontScale));
            if (!IsMovie) _otherSize = size;
            else Place(MonitorWorkArea.ForWindow(this), PointToScreen(new Point(width / 2, ActualHeight)), size);
        }
        FitContent();
    }

    private static double HeightForFont(double width, double height, int scale)
    {
        // v229：增大字号时仍要容纳两行原文和两行译文。只在调字号和首次打开时补足空间，
        // 多留 1 DIP 抵消跨 DPI 取整，不改变最小高度；之后仍能手动拖矮，不在出字时反复调整。
        if (scale <= 100) return height;
        var pairHeight = width < CompactWidth ? CompactPairHeight : PairHeight;
        return Math.Max(height, Math.Ceiling(CaptionInsets + 2 * pairHeight * scale / 100 + 1));
    }
}
