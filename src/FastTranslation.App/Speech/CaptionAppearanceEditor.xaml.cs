using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using FastTranslation.Core;
using FastTranslation.Core.Speech;

namespace FastTranslation.App.Speech;

internal readonly record struct CaptionAppearance(CaptionColors Colors, int Scale, int Transparency, bool IsAutoWidth)
{
    internal static CaptionAppearance From(AppSettings settings) =>
        new(settings.SpeechColors, settings.SpeechFontScale, settings.SpeechBackgroundTransparency, settings.IsSpeechAutoWidth);

    internal void CopyTo(AppSettings settings)
    {
        settings.SpeechColors = Colors;
        settings.SpeechFontScale = Scale;
        settings.SpeechBackgroundTransparency = Transparency;
        settings.IsSpeechAutoWidth = IsAutoWidth;
    }

    internal DropShadowEffect Shadow()
    {
        var shadow = new DropShadowEffect
        {
            Color = Colors.UsesLightBackground() ? System.Windows.Media.Colors.White : System.Windows.Media.Colors.Black,
            Opacity = 0.9, BlurRadius = 4, ShadowDepth = 1, Direction = 270
        };
        shadow.Freeze();
        return shadow;
    }
}

/// <summary>语音主页和悬浮窗共用编辑器。绑定外部偏好不会触发反向保存。</summary>
public sealed partial class CaptionAppearanceEditor : UserControl
{
    private bool _binding;
    private CaptionColors _colors = CaptionColors.Default;
    internal event Action<CaptionAppearance>? Edited;
    internal event Action? CloseRequested;
    internal CaptionAppearance Value => new(_colors, (int)FontScaleSlider.Value, (int)TransparencySlider.Value, AutoWidth.IsChecked == true);

    public CaptionAppearanceEditor()
    {
        InitializeComponent();
        FontScaleSlider.Maximum = AppSettings.MaxSpeechFontScale;
        FontScaleSlider.Minimum = AppSettings.MinSpeechFontScale;
        AddSwatches(TextSwatches, CaptionColors.Texts, "文字");
        AddSwatches(BackgroundSwatches, CaptionColors.Backgrounds, "背景");
        LoadAppearance(CaptionAppearance.From(AppSettings.Default()));
        FontScaleSlider.ValueChanged += Slider_ValueChanged;
        TransparencySlider.ValueChanged += Slider_ValueChanged;
    }

    internal void LoadAppearance(CaptionAppearance value)
    {
        _binding = true;
        try
        {
            _colors = value.Colors;
            (value.IsAutoWidth ? AutoWidth : ManualWidth).IsChecked = true;
            SetWidthHint();
            FontScaleSlider.Value = value.Scale;
            TransparencySlider.Value = value.Transparency;
            foreach (RadioButton choice in TextSwatches.Children) choice.IsChecked = Equals(choice.Tag, _colors.Text);
            foreach (RadioButton choice in BackgroundSwatches.Children) choice.IsChecked = Equals(choice.Tag, _colors.Background);
            SetContrastHint();
        }
        finally { _binding = false; }
    }

    private void AddSwatches(StackPanel group, IReadOnlyDictionary<string, string> palette, string label)
    {
        foreach (var (hex, name) in palette)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            var button = new RadioButton
            {
                Tag = hex, ToolTip = name, Style = (Style)FindResource("CaptionSwatch"),
                Background = new SolidColorBrush(color),
                Foreground = color.G > 128 ? Brushes.Black : Brushes.White
            };
            AutomationProperties.SetName(button, label + " · " + name);
            button.Checked += Swatch_Checked;
            group.Children.Add(button);
        }
    }

    private void Swatch_Checked(object sender, RoutedEventArgs e)
    {
        if (_binding || sender is not RadioButton { Tag: string hex } button) return;
        var chosen = button.Parent == TextSwatches ? _colors.WithText(hex) : _colors.WithBackground(hex);
        LoadAppearance(Value with { Colors = chosen });
        Edited?.Invoke(Value);
    }

    private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_binding) return;
        SetContrastHint();
        Edited?.Invoke(Value);
    }

    private void WidthMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_binding) return;
        SetWidthHint();
        Edited?.Invoke(Value);
    }

    private void SetWidthHint() => WidthHint.Text = AutoWidth.IsChecked == true
        ? "移开鼠标后贴合字幕，拖动两侧设最大宽度。"
        : "拖动浮窗两侧调宽度，拖动四角调大小。";

    private void SetContrastHint() => ContrastHint.Text = TransparencySlider.Value > 65
        ? "画面复杂时，可降低背景透明度。" : "字幕和全文共用字号与配色，尺寸分别记忆。";

    private void ResetAppearanceButton_Click(object sender, RoutedEventArgs e)
    {
        LoadAppearance(CaptionAppearance.From(AppSettings.Default()));
        Edited?.Invoke(Value);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    internal void FocusSlider() => FontScaleSlider.Focus();
}
