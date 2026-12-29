using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FastTranslation.Core;
using FastTranslation.Core.Speech;

namespace FastTranslation.App.Speech;

internal sealed record CaptionSample(string Source, string Target, string Next);

/// <summary>空闲时显示本机样片，采集时只镜像正在显示的浮窗，不另建字幕队列或计时器。</summary>
public sealed partial class CaptionPreview : UserControl
{
    private bool _night;
    private bool _full;
    private bool _standard;
    private bool _autoWidth;
    private int _scale = 100;
    private SpeechWindow? _session;
    private bool _fixedPair;
    private CaptionColors? _displayColors;
    internal bool IsExpanded { get; private set; }
    internal event Action<bool>? ExpandedChanged;
    internal CaptionSample SizeSample => new(Original.Text, Translation.Text, _standard ? Next.Text : "");

    public CaptionPreview()
    {
        InitializeComponent();
        ThemeBridge.SetCaptionColors(Resources, CaptionColors.Default);
        IsVisibleChanged += (_, _) => UpdateMirror();
    }

    internal void SetSession(SpeechWindow? session)
    {
        _session = session;
        LiveView.DataContext = session?.ModeButton;
        LiveView.Visibility = session is null ? Visibility.Collapsed : Visibility.Visible;
        FullButton.Visibility = Captions.Visibility = session is null ? Visibility.Visible : Visibility.Collapsed;
        UpdateMirror();
        LayoutSample();
    }

    private void UpdateMirror()
    {
        Mirror.Fill = IsVisible && _session?.Content is Visual surface
            ? new VisualBrush(surface) { Stretch = Stretch.Uniform, AlignmentY = AlignmentY.Bottom, AutoLayoutContent = false }
            : null;
    }

    internal void ShowSample(AppSettings settings)
    {
        _standard = settings.SpeechMode == SpeechMode.Standard;
        var code = _standard ? settings.SpeechStandardTargetLanguage : settings.SpeechLiveTargetLanguage;
        const string first = "The first light falls on the lake.";
        const string second = "The mountains are still asleep.";
        const string firstChinese = "第一缕晨光落在湖面上。";
        const string secondChinese = "群山还在沉睡。";
        Original.Text = code == "en" ? firstChinese : first;
        Next.Text = code == "en" ? secondChinese : second;
        (Translation.Text, NextTranslation.Text) = code switch
        {
            "en" => (first, second),
            "ja" => ("最初の光が湖面に降り注ぐ。", "山々はまだ眠っている。"),
            "ko" => ("첫 햇살이 호수 위에 내려앉아요.", "산들은 아직 잠들어 있어요."),
            "fr" => ("La première lueur se pose sur le lac.", "Les montagnes dorment encore."),
            "es" => ("La primera luz cae sobre el lago.", "Las montañas siguen dormidas."),
            "de" => ("Das erste Licht fällt auf den See.", "Die Berge schlafen noch."),
            "ru" => ("Первые лучи падают на озеро.", "Горы ещё спят."),
            _ => (firstChinese, secondChinese)
        };
        _fixedPair = code is not ("zh" or "en" or "ja" or "ko" or "fr" or "es" or "de" or "ru");
        ApplyAppearance(CaptionAppearance.From(settings));
    }

    internal void ApplyAppearance(CaptionAppearance value)
    {
        _scale = value.Scale;
        _autoWidth = value.IsAutoWidth;
        if (_displayColors != value.Colors)
        {
            _displayColors = value.Colors;
            ThemeBridge.SetCaptionColors(Captions.Resources, value.Colors);
            PreviewText.Effect = value.Shadow();
        }
        Plate.Opacity = 1 - value.Transparency / 100d;
        LayoutSample();
    }

    private void LayoutSample()
    {
        var scale = _scale / 100d;
        Captions.HorizontalAlignment = !_full && _autoWidth ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        ModeText.Text = _session is not null ? "当前浮窗" : _fixedPair ? "中英示例" : _full ? "全文预览" : "字幕预览";
        ModeText.ToolTip = _session is not null ? "当前会话的真实字幕" :
            _fixedPair ? "仅用中英示例预览外观，实际翻译使用所选语言" : "本机示例，不采集声音";
        FullButton.Content = _full ? "字幕" : "全文";
        Original.TextAlignment = Translation.TextAlignment = Next.TextAlignment =
            _full ? TextAlignment.Left : TextAlignment.Center;
        Original.FontSize = (_full ? 13 : 16) * scale;
        Next.FontSize = (_full ? 13 : 14) * scale;
        Translation.FontSize = NextTranslation.FontSize = (_full ? 16 : 21) * scale;
        Original.Opacity = _full ? 0.84 : 0.94;
        Next.Opacity = _full ? 0.84 : 0.72;
        Next.Margin = new Thickness(0, _full ? 12 : 5, 0, 0);
        Next.Visibility = _full || _standard ? Visibility.Visible : Visibility.Collapsed;
        NextTranslation.Visibility = _full ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Lighting_Click(object sender, RoutedEventArgs e)
    {
        _night = !_night;
        var image = _night ? "LakeNight" : "LakeDawn";
        Lake.ImageSource = new BitmapImage(new Uri($"pack://application:,,,/FastTranslation;component/Speech/{image}.png"));
        Lighting.ToolTip = _night ? "切换到清晨" : "切换到夜景";
    }

    private void ViewMode_Click(object sender, RoutedEventArgs e)
    {
        if (_session is { } window)
        {
            if (window.IsVisible) window.ToggleMode();
            return;
        }
        _full = !_full;
        LayoutSample();
    }

    private void ExpandButton_Click(object sender, RoutedEventArgs e)
    {
        IsExpanded = !IsExpanded;
        ExpandIcon.Data = (Geometry)FindResource(IsExpanded ? "ShrinkIcon" : "Outline.expand");
        ExpandedChanged?.Invoke(IsExpanded);
    }
}
