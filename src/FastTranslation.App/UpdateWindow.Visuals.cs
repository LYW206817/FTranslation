using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

public partial class UpdateWindow
{
    private static readonly DependencyProperty SweepProperty = DependencyProperty.Register(
        "Sweep", typeof(double), typeof(UpdateWindow),
        new PropertyMetadata(0d, (sender, e) => ((UpdateWindow)sender).RevealArc((double)e.NewValue)));

    // 更新窗口与独立安装器共享系统外观，即使主窗自选了其他主题。
    private void ApplySystemColors() => ApplyPalette(ThemePalette.Resolve(ThemePalette.SystemSetting));

    private void ApplyPalette(AppTheme appearance)
    {
        bool dark = appearance == AppTheme.Dark;
        var theme = dark ? ThemePalette.Dark : ThemePalette.Light;
        var contrast = SystemParameters.HighContrast;
        Resources["Ink"] = contrast ? SystemColors.WindowTextBrush : BrushOf(theme.TextPrimary);
        Resources["Dim"] = contrast ? SystemColors.WindowTextBrush : BrushOf(theme.TextSecondary);
        Resources["Accent"] = contrast ? SystemColors.HotTrackBrush : BrushOf(theme.BrandText);
        Resources["Line"] = contrast ? SystemColors.WindowTextBrush : BrushOf(theme.BorderStrong);
        Resources["Soft"] = contrast ? SystemColors.WindowBrush : BrushOf(dark ? theme.BrandFill : theme.WindowBg);
        Resources["PrimaryFill"] = contrast ? SystemColors.HighlightBrush : BrushOf(ThemePalette.Light.BrandHover);
        Resources["PrimaryText"] = contrast ? SystemColors.HighlightTextBrush : BrushOf(ThemePalette.Light.OnBrandText);
        Resources["DialInk"] = BrushOf(theme.TextPrimary);
        LoadArtwork(dark, contrast);
    }

    private static SolidColorBrush BrushOf(string value)
    {
        var result = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        result.Freeze();
        return result;
    }

    // 与 WizardUpdate.iss 共用 2 倍图。光带、两排步骤图标、三种表盘，均不含文字和进度值。
    private void LoadArtwork(bool dark, bool contrast)
    {
        var name = dark ? "update-dark.png" : "update-light.png";
        var sheet = new BitmapImage(new Uri($"pack://application:,,,/FastTranslation;component/{name}"));
        BitmapSource Crop(int x, int y, int w, int h) =>
            new CroppedBitmap(sheet, new Int32Rect(x * 2, y * 2, w * 2, h * 2));

        Ribbon.Source = Crop(0, 0, 416, 194);
        Ribbon.Visibility = contrast ? Visibility.Hidden : Visibility.Visible;
        Steps.Source = Crop(0, 226, 416, 32);
        OfferDial.Source = Crop(0, 258, 136, 136);
        IdleDial.Source = Crop(136, 258, 136, 136);
        FullDial.Source = Crop(272, 258, 136, 136);
        // 取步骤图标左侧的纯色背景，避免光带下沿与安装器底色之间产生色差。
        Resources["Paper"] = contrast ? SystemColors.WindowBrush : new ImageBrush(Crop(0, 194, 2, 2));
    }

    private void SetDialMode(bool active)
    {
        var opacity = active ? 0d : 1d;
        var animate = SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
        OfferDial.BeginAnimation(OpacityProperty, animate
            ? new DoubleAnimation(1 - opacity, opacity, TimeSpan.FromMilliseconds(230))
            : null);
        OfferDial.Opacity = opacity;
        if (!active) DrawProgress(0);
    }

    private void DrawProgress(double fraction)
    {
        var current = (double)GetValue(SweepProperty);
        var smooth = fraction > current && fraction < 1 && SystemParameters.ClientAreaAnimation;
        BeginAnimation(SweepProperty, smooth
            ? new DoubleAnimation(current, fraction, TimeSpan.FromMilliseconds(240))
            : null);
        SetValue(SweepProperty, fraction);
    }

    // 用扇形裁剪同一张完整渐变环，保证不同进度下刻度和渐变起点固定。
    private void RevealArc(double value)
    {
        const double center = 68;
        const double radius = 136 * 60.0 / 144;
        var radians = value * Math.Tau;
        Point At(double r) => new(center + r * Math.Sin(radians), center - r * Math.Cos(radians));
        FullDial.Visibility = Needle.Visibility = value <= 0 ? Visibility.Hidden : Visibility.Visible;
        if (value <= 0) return;
        var tip = At(radius);
        Canvas.SetLeft(Needle.Children[0], tip.X - 4.5);
        Canvas.SetTop(Needle.Children[0], tip.Y - 4.5);
        if (value >= 1)
        {
            FullDial.Clip = null;
            return;
        }

        var sector = new StreamGeometry();
        using (var path = sector.Open())
        {
            path.BeginFigure(new Point(center, center), true, true);
            path.LineTo(new Point(center, 0), false, false);
            path.ArcTo(At(center), new Size(center, center), 0, value > 0.5, SweepDirection.Clockwise, false, false);
        }
        sector.Freeze();
        FullDial.Clip = sector;
    }
}
