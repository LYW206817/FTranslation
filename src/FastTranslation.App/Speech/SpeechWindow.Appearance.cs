using System.Windows;
using System.Windows.Input;
using FastTranslation.Core;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App.Speech;

public sealed partial class SpeechWindow
{
    private const double MinControlsBackdropOpacity = 0.80;
    private double _previewHeight;
    private CaptionAppearance? _lastLook;

    internal event Action? AppearanceCommitted;
    internal CaptionAppearance Appearance => AppearanceEditor.Value;
    internal int FontScale => Appearance.Scale;

    internal void SetAppearance(AppSettings settings)
    {
        var value = CaptionAppearance.From(settings);
        AppearanceEditor.LoadAppearance(value);
        PreviewAppearance(value);
    }

    private void PreviewAppearance(CaptionAppearance value)
    {
        if (_lastLook?.Colors != value.Colors)
        {
            ThemeBridge.SetCaptionColors(Resources, value.Colors);
            MoviePanel.Effect = LineScroll.Effect = value.Shadow();
        }

        // 完全透明时保留一档命中区，操作条只补足自身可读性需要的底色。
        var opacity = Math.Max(1d / byte.MaxValue, 1 - value.Transparency / 100d);
        Backdrop.Opacity = opacity;
        ControlsShade.Opacity = opacity < MinControlsBackdropOpacity
            ? (MinControlsBackdropOpacity - opacity) / (1 - opacity)
            : 0;

        var resize = _lastLook?.Scale != value.Scale;
        _lastLook = value;
        if (!IsLoaded) Height = HeightForFont(Width, Height, value.Scale);
        else if (IsVisible && resize)
        {
            var width = IsMovie ? ActualWidth : _otherSize.Width;
            var baseline = AppearancePopup.IsOpen ? _previewHeight : IsMovie ? ActualHeight : _otherSize.Height;
            var size = new Size(width, HeightForFont(width, baseline, value.Scale));
            if (!IsMovie) _otherSize = size;
            else Place(MonitorWorkArea.ForWindow(this), PointToScreen(new Point(width / 2, ActualHeight)), size);
        }
        if (resize) FitContent();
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
        AppearanceEditor.FocusSlider();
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

    private static double HeightForFont(double width, double height, int scale)
    {
        // v229：增大字号时仍要容纳两行原文和两行译文。只在调字号和首次打开时补足空间，
        // 多留 1 DIP 抵消跨 DPI 取整，不改变最小高度；之后仍能手动拖矮，不在出字时反复调整。
        if (scale <= 100) return height;
        var pairHeight = width < CompactWidth ? CompactPairHeight : PairHeight;
        return Math.Max(height, Math.Ceiling(CaptionInsets + 2 * pairHeight * scale / 100 + 1));
    }
}
