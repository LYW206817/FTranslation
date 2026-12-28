using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace FastTranslation.Platform.Windows;

/// <summary>划词浮层的品牌图形和小尺寸操作控件。标识按矢量绘制，跟随屏幕缩放和主题变化。</summary>
internal static class ResultCardVisuals
{
    internal const string Insert = "M3 4H11 M7 4V20 M3 20H11 M16 8V16 M12 12H20";
    internal const string Replace = "M3.4 7.5H20.2L15.7 3.1 M20.6 16.5H3.8L8.3 20.9";
    internal const string Bookmark = "M5.3 5.2A2.2 2.2 0 0 1 7.5 3H16.5A2.2 2.2 0 0 1 18.7 5.2V20L12 16.5L5.3 20Z";
    internal const string Copy = "M10 8H18Q21 8 21 11V18Q21 21 18 21H11Q8 21 8 18V11Q8 8 10 8Z M16 5Q16 3 14 3H5Q3 3 3 5V14Q3 16 5 16";
    internal const string Down = "M5 9L12 16L19 9";
    internal const string Up = "M5 16L12 9L19 16";
    internal const string Close = "M5 5L19 19 M19 5L5 19";
    internal const string Done = "M4 12L9 17L20 7";
    internal const string Expand = "M14 4H20V10 M20 4L13 11 M10 20H4V14 M4 20L11 13";
    internal const string Shrink = "M20 10H14V4 M14 10L21 3 M4 14H10V20 M10 14L3 21";
    private const string BlueWing = "M3 58.5C3 46.4 10.2 39.4 21.4 38.3C35.6 36.9 35 12.5 58 12.5H94C94 23.8 86.4 31 74.5 31H61.2C53.2 31 48.6 34.8 44.1 40.5H48.3C41.9 50.1 35.1 58.5 20.4 58.5Z";
    private const string MintWing = "M3 68H20.4C47.8 68 50.7 40 65.8 40H94C94 50.8 86.9 57.5 76 57.5H72.8L69.5 66.2C65.2 77.5 57.4 85 45.2 85L56.5 57.5H54.6C46.2 57.5 45.1 85 22.3 85H21C10.3 85 3 78.2 3 68Z";

    internal static Viewbox Mark()
    {
        var canvas = new Canvas { Width = 96, Height = 96 };
        canvas.Children.Add(new Path { Data = Geometry.Parse(BlueWing) }.Bind(Shape.FillProperty, FtTheme.Keys.MarkBlue));
        canvas.Children.Add(new Path { Data = Geometry.Parse(MintWing) }.Bind(Shape.FillProperty, FtTheme.Keys.MarkMint));
        var logo = new Viewbox { Width = 26, Height = 26, Child = canvas, Margin = new Thickness(0, 0, 7, 0) };
        AutomationProperties.SetName(logo, "Fast Translation");
        return logo;
    }

    internal static Viewbox Ribbon()
    {
        var canvas = new Canvas { Width = 120, Height = 36 };
        AddWave(canvas, "M0 23 C28 23 36 4 60 10 S93 30 120 12", FtTheme.Keys.MarkBlue);
        AddWave(canvas, "M0 12 C26 15 39 33 64 24 S92 5 120 17", FtTheme.Keys.MarkMint);
        var fade = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        fade.GradientStops.Add(new GradientStop(Colors.Transparent, 0));
        fade.GradientStops.Add(new GradientStop(Colors.Black, 0.24));
        fade.GradientStops.Add(new GradientStop(Colors.Black, 0.76));
        fade.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        fade.Freeze();
        return new Viewbox
        {
            Child = canvas, Height = 36, MaxWidth = 166, Margin = new Thickness(6, 0, 10, 0),
            Stretch = Stretch.Fill, IsHitTestVisible = false, OpacityMask = fade,
        };
    }

    private static void AddWave(Canvas canvas, string path, string key)
    {
        var geometry = Geometry.Parse(path);
        geometry.Freeze();
        foreach (var (width, alpha, offset) in new[] { (7d, 0.07, 0), (1.2, 0.45, 0), (0.7, 0.26, 2), (0.7, 0.26, -2) })
        {
            var stroke = new Path { Data = geometry, StrokeThickness = width, Opacity = alpha }
                .Bind(Shape.StrokeProperty, key);
            Canvas.SetTop(stroke, offset);
            canvas.Children.Add(stroke);
        }
    }

    internal static Button Action(string name, string label = "", string? path = null, bool primary = false)
    {
        var button = new Button
        {
            Style = primary ? FtTheme.Primary() : FtTheme.PillGhost(), FontSize = 13.5,
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal, Height = 34,
            Padding = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
        };
        SetAction(button, name, label, path, primary);
        return button;
    }

    internal static void SetAction(Button button, string name, string label, string? path, bool primary = false)
    {
        AutomationProperties.SetName(button, name);
        button.ToolTip = name != label ? name : null;
        if (path is null)
        {
            button.Content = label;
            return;
        }
        var icon = FtTheme.Icon(path, primary ? FtTheme.Keys.OnBrandText : FtTheme.Keys.TextSecondary);
        icon.Width = icon.Height = path is Up or Down ? 10 : path is Close ? 12 : 14;
        icon.StrokeThickness = path is Down or Up ? 1.15 : 1.4;
        if (label.Length == 0)
        {
            button.Content = icon;
            button.Width = 32;
            button.Padding = new Thickness(0);
            return;
        }
        icon.Margin = new Thickness(0, 0, 7, 0);
        button.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { icon, new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center } },
        };
    }

    internal static TextBlock Paragraph(string text, double fontSize, double lineHeight, string key = FtTheme.Keys.TextPrimary) =>
        new TextBlock
        {
            FontFamily = FtTheme.UiFont, Text = text, FontSize = fontSize, LineHeight = lineHeight,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight, TextWrapping = TextWrapping.Wrap,
        }.Bind(TextBlock.ForegroundProperty, key);
}
