using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

internal partial class ReleaseNotesView : UserControl
{
    private sealed record Row(ReleaseNotes.Item Item, string Number, bool IsCompact, bool IsDetail,
        Thickness Divider, Thickness Padding);

    private bool _isDetail;
    internal bool IsUpgrade { get; }
    internal event Action? Dismissed;

    internal ReleaseNotesView(bool afterUpgrade)
    {
        InitializeComponent();
        IsUpgrade = afterUpgrade;
        Width = IsUpgrade ? 456 : 380;
        HorizontalAlignment = IsUpgrade ? HorizontalAlignment.Center : HorizontalAlignment.Right;
        VerticalAlignment = IsUpgrade ? VerticalAlignment.Center : VerticalAlignment.Top;
        Margin = IsUpgrade ? new Thickness(14) : new Thickness(14, 52, 16, 14);
        Pointer.Visibility = IsUpgrade ? Visibility.Collapsed : Visibility.Visible;
        Footer.Margin = IsUpgrade ? new Thickness(24, 0, 24, 0) : new Thickness(18, 0, 18, 0);
        Footer.Padding = IsUpgrade ? new Thickness(0, 16, 0, 19) : new Thickness(0, 12, 0, 15);
        WelcomeVersion.Text = VersionLabel.Text = UpdateCoordinator.CurrentVersion.ToString();
        var ink = (Color)ColorConverter.ConvertFromString(ThemePalette.Light.TextPrimary);
        // 安装向导与主窗使用不同的深色底，在光带下方过渡到当前窗口底色。
        Ribbon.OpacityMask = new LinearGradientBrush(ink, Colors.Transparent,
            new Point(0, 0.72), new Point(0, 1));
        if (!SystemParameters.HighContrast)
            Silhouette.Effect = new DropShadowEffect
            {
                Color = ink, BlurRadius = 28, Direction = 270, ShadowDepth = 6, Opacity = 0.24
            };
        SampleBox.Background = new SolidColorBrush(ink) { Opacity = 0.79 };
        CaptionText.Foreground = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(ThemePalette.Light.OnBrandText));
        RefreshArtwork();
        SetDetail(false);
    }

    internal void Place(double availableWidth, Point bell)
    {
        Width = Math.Min(IsUpgrade ? 456 : 380, Math.Max(0, availableWidth - Margin.Left - Margin.Right));
        if (IsUpgrade) return;
        Margin = new Thickness(14, bell.Y + 13, 16, 14);
        var offset = bell.X - (availableWidth - Margin.Right - Width);
        Pointer.Margin = new Thickness(Math.Clamp(offset, 21, Math.Max(21, Width - 21)) - 8, -7, 0, 0);
    }

    internal void FocusAction() => AcknowledgeButton.Focus();

    internal void RefreshArtwork()
    {
        var dark = ThemePalette.Current == AppTheme.Dark;
        if (IsUpgrade)
        {
            Ribbon.Visibility = SystemParameters.HighContrast ? Visibility.Collapsed : Visibility.Visible;
            Welcome.Margin = SystemParameters.HighContrast ? new Thickness(0, 26, 0, 0) : new Thickness();
            Ribbon.Background = HeaderBrush(dark);
            return;
        }
        var lake = dark ? "LakeNight.png" : "LakeDawn.png";
        Sample.Background = new ImageBrush(Artwork($"Speech/{lake}")) { Stretch = Stretch.UniformToFill };
    }

    private static BitmapImage Artwork(string name) =>
        new(new Uri($"pack://application:,,,/FastTranslation;component/{name}"));

    // 安装向导的 2 倍图集。横向延展光带两端，中心徽标保持正圆。
    private static ImageBrush HeaderBrush(bool dark)
    {
        var sheet = Artwork(dark ? "update-dark.png" : "update-light.png");
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
        {
            void Draw(int x, int y, int width, int height, Rect target) =>
                context.DrawImage(new CroppedBitmap(sheet, new Int32Rect(x * 2, y * 2, width * 2, height * 2)), target);
            Draw(0, 0, 140, 194, new Rect(0, 0, 187, 116));
            Draw(140, 0, 136, 194, new Rect(186, 0, 82, 116));
            Draw(276, 0, 140, 194, new Rect(267, 0, 187, 116));
            Draw(0, 258, 136, 136, new Rect(186, 11, 82, 82));
        }
        var brush = new ImageBrush(new DrawingImage(drawing)) { Stretch = Stretch.UniformToFill };
        brush.Freeze();
        return brush;
    }

    private void SetDetail(bool detail)
    {
        _isDetail = detail;
        var hero = IsUpgrade && !detail;
        Welcome.Visibility = hero ? Visibility.Visible : Visibility.Collapsed;
        SmallHeading.Visibility = hero ? Visibility.Collapsed : Visibility.Visible;
        HeadingLabel.Text = detail ? "本版全部更新 " : "更新公告 ";
        Sample.Visibility = !IsUpgrade && !detail ? Visibility.Visible : Visibility.Collapsed;
        Back.Visibility = detail ? Visibility.Visible : Visibility.Collapsed;
        Forward.Visibility = detail ? Visibility.Collapsed : Visibility.Visible;
        DetailsLabel.Text = detail ? "返回更新亮点" : $"查看全部 {ReleaseNotes.Changes.Count} 项";
        AutomationProperties.SetName(ToggleDetailsButton, DetailsLabel.Text);
        var items = detail ? ReleaseNotes.Changes : ReleaseNotes.Highlights;
        var inset = IsUpgrade ? 25 : 19;
        var padding = detail ? 8 : IsUpgrade ? 12 : 10;
        Entries.Margin = new Thickness(inset, 2, inset, 9);
        Entries.ItemsSource = items.Select((item, i) => new Row(item,
            (i + 1).ToString("D2", CultureInfo.InvariantCulture), !hero, detail,
            new Thickness(0, i == 0 ? 0 : 1, 0, 0), new Thickness(0, padding, 0, padding))).ToArray();
        Body.ScrollToTop();
    }

    private void ToggleDetailsButton_Click(object sender, RoutedEventArgs e) => SetDetail(!_isDetail);
    private void CloseAnnouncementButton_Click(object sender, RoutedEventArgs e) => Dismissed?.Invoke();
    private void AcknowledgeButton_Click(object sender, RoutedEventArgs e) => Dismissed?.Invoke();
}
