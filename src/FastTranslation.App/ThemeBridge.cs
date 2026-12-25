using System.Windows;
using System.Windows.Media;
using FastTranslation.Platform.Windows;

namespace FastTranslation.App;

/// <summary>
/// 启动时把解析好的调色板写入 App.xaml 资源（v24）。
///
/// XAML 里每处画刷引用都是 `{DynamicResource …Brush}`，换掉这里的条目就够了：
/// 元素会重新解析到新的（冻结）画刷。v89 之前这里靠就地改 `Color`，代价是画刷必须
/// 保持可变、每帧重新送给渲染线程；现在一律整支替换。
///
/// v60 起这里还负责组装两支渐变（页面底色、侧栏底色）与四档自评色：
/// 渐变的两个端点必须来自调色板，XAML 里没法拼 `Color` 级的 DynamicResource。
/// </summary>
internal static class ThemeBridge
{
    internal static void Apply(AppTheme theme, string? accent = null)
    {
        ThemePalette.Use(theme, accent);
        var c = ThemePalette.Active;
        var r = Application.Current?.Resources;
        if (r is null) return;

        SetPalette(r, c, theme);
        SetReviewGrades(r, c);
        SetBackgrounds(r, c);
        SetWindowChrome(r, c, ThemePalette.Current == AppTheme.Dark);
    }

    private static void SetPalette(ResourceDictionary r, ThemeColors c, AppTheme theme)
    {
        // 记录中的模式标记不随用户选择的主色互换，两套明暗色仍复用现有配色表。
        var blue = ThemePalette.PaletteFor(theme, AccentTheme.Electro);
        Set(r, "RecordBlueFillBrush", blue.BrandFill);
        Set(r, "RecordBlueTextBrush", blue.BrandText);
        var violet = ThemePalette.PaletteFor(theme, AccentTheme.Violet);
        Set(r, "RecordVioletFillBrush", violet.BrandFill);
        Set(r, "RecordVioletTextBrush", violet.BrandText);
        var lake = ThemePalette.PaletteFor(theme, AccentTheme.Lake);
        Set(r, "RecordLakeFillBrush", lake.BrandFill);
        Set(r, "RecordLakeTextBrush", lake.BrandText);
        Set(r, "BrandBrush", c.Brand);
        Set(r, "BrandHoverBrush", c.BrandHover);
        Set(r, "BrandPressedBrush", c.BrandPressed);
        Set(r, "BrandFillBrush", c.BrandFill);
        Set(r, "BrandFillHoverBrush", c.BrandFillHover);
        Set(r, "AccentBrush", c.Accent);
        Set(r, "WindowBgBrush", c.WindowBg);
        Set(r, "SurfaceBrush", c.Surface);
        Set(r, "HairBrush", c.Hair);
        // v68：PrimaryButton 的禁用态一直引用 HairStrongBrush，但这个键从来没被
        // 注入过(DynamicResource 找不到就取默认值=透明)，于是禁用按钮仍是蓝底。
        Set(r, "HairStrongBrush", c.HairStrong);
        Set(r, "BorderStrongBrush", c.BorderStrong);
        Set(r, "HoverBrush", c.Hover);
        Set(r, "TextPrimaryBrush", c.TextPrimary);
        Set(r, "TextSecondaryBrush", c.TextSecondary);
        Set(r, "TextMutedBrush", c.TextMuted);
        Set(r, "DangerBrush", c.Danger);
        Set(r, "OnBrandTextBrush", c.OnBrandText);
        // v69：品牌色当文字用的那一支，和 BrandBrush 分开——描边和图标继续用 Brand。
        Set(r, "BrandTextBrush", c.BrandText);

        var successToast = ThemePalette.SuccessToastFor(theme, ThemePalette.CurrentAccent);
        Set(r, "ToastSuccessFillBrush", successToast.Fill);
        Set(r, "ToastSuccessBorderBrush", successToast.Border);
        Set(r, "ToastSuccessGlyphBrush", successToast.Glyph);
    }

    private static void SetReviewGrades(ResourceDictionary r, ThemeColors c)
    {
        // 四档自评：文字 / 底色 / 描边各一条，XAML 只引用键名
        SetGrade(r, "Known", c.GradeKnown, c.GradeKnownFill, c.GradeKnownBorder);
        SetGrade(r, "Familiar", c.GradeFamiliar, c.GradeFamiliarFill, c.GradeFamiliarBorder);
        SetGrade(r, "Fuzzy", c.GradeFuzzy, c.GradeFuzzyFill, c.GradeFuzzyBorder);
        SetGrade(r, "Forgot", c.GradeForgot, c.GradeForgotFill, c.GradeForgotBorder);
        // 深色主题的档位色是亮色，选中实底时必须配深字；浅色则相反。
        Set(r, "GradeSelectedTextBrush", (ThemePalette.Current == AppTheme.Dark ? ThemePalette.Dark : ThemePalette.Light).OnBrandText);
    }

    private static void SetBackgrounds(ResourceDictionary r, ThemeColors c)
    {
        SetGradient(r, "PageGradientBrush", c.PageFrom, c.PageEnd, middle: (c.PageTo, 0.58));
        SetGradient(r, "SidebarGradientBrush", c.SidebarFrom, c.SidebarTo);
        // 品牌光从左上打进来；引文线只照到横向的 35%，不能铺满整列。
        SetGradient(r, "BrandGradientBrush", c.Brand, c.BrandPressed);
        SetGradient(r, "BoltRuleBrush", c.BoltFrom, c.BoltTo, endX: 0.35);
        // 沿用设计稿的相对坐标，色彩在椭圆半径的 85% 处完全淡出，缩放时没有矩形边缘。
        const double fade = 0.85;
        SetRadial(r, "GlowBrandBrush", c.GlowBrand, null, new Point(0.94, -0.03), 0.50 * fade, 0.45 * fade);
        SetRadial(r, "GlowWarmBrush", c.GlowWarm, null, new Point(1.00, 1.04), 0.58 * fade, 0.53 * fade);
        Set(r, "GlassBrush", c.Glass);
        Set(r, "GlassEdgeBrush", c.GlassEdge);
        Set(r, "WarmBrush", c.Warm);
    }

    private static void SetWindowChrome(ResourceDictionary r, ThemeColors c, bool dark)
    {
        // v189：自定义无边框标题栏的右上角磨砂控制胶囊与悬停色，随深浅主题切换保持通透与对比。
        Set(r, "TitleBarGlassBrush", dark ? "#8A1F242C" : "#9EFFFFFF");
        Set(r, "TitleBarButtonHoverBrush", dark ? "#1AFFFFFF" : "#141B2536");
        Set(r, "TitleBarButtonPressedBrush", dark ? "#28FFFFFF" : "#221B2536");
        Set(r, "TitleBarCloseHoverBrush", ThemePalette.Light.Danger);
        Set(r, "TitleBarClosePressedBrush", "#B91C1C");
        Set(r, "TitleBarCloseIconBrush", ThemePalette.Light.OnBrandText);

        // v91：深色装饰底只取「卡片面 → 窗口底」的一点落差，照搬浅色冷雾会亮成一块斑。
        SetRadial(r, "StageWashBrush", c.Surface, dark ? c.WindowBg : "#F2F7FF", new Point(0.5, 0.34), 0.78);
        SetGradient(r, "TileGradientBrush", dark ? c.BrandFill : "#EFF4FF", dark ? c.Surface : "#E1EAFF");
    }

    // 只写入浮窗资源，全文、外观面板和主程序仍跟随应用主题。
    internal static void SetCaptionColors(ResourceDictionary r, Core.Speech.CaptionColors colors)
    {
        var light = colors.UsesLightBackground();
        Set(r, "CinemaBackdropBrush", colors.Background);
        Set(r, "CinemaTextBrush", colors.Text);
        Set(r, "CinemaSecondaryBrush", light ? "#414C5C" : "#F0F3F7");
        Set(r, "CinemaHoverBrush", light ? "#D3D9E1" : "#33FFFFFF");
    }

    internal static SolidColorBrush AccentSwatch(AccentTheme accent)
    {
        var brush = new SolidColorBrush(Parse(ThemePalette.BrandOf(ThemePalette.Current, accent)));
        brush.Freeze();
        return brush;
    }

    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static void Store(ResourceDictionary resources, string key, Brush brush)
    {
        // v89：可变画刷每帧都要重新送到渲染线程；冻结后整支替换，由 DynamicResource 重新解析。
        brush.Freeze();
        resources[key] = brush;
    }

    private static Color Set(ResourceDictionary resources, string key, string hex)
    {
        var color = Parse(hex);
        if (resources[key] is not SolidColorBrush existing || existing.Color != color)
            Store(resources, key, new SolidColorBrush(color));
        return color;
    }

    private static void SetGradient(ResourceDictionary resources, string key, string from, string to,
        double endX = 1, (string Hex, double At)? middle = null)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(endX, 1) };
        brush.GradientStops.Add(new GradientStop(Parse(from), 0));
        if (middle is { } stop)
            brush.GradientStops.Add(new GradientStop(Parse(stop.Hex), stop.At));
        brush.GradientStops.Add(new GradientStop(Parse(to), 1));
        Store(resources, key, brush);
    }

    private static void SetRadial(
        ResourceDictionary resources, string key, string inner, string? outer, Point center, double radiusX, double? radiusY = null)
    {
        // 光晕没有单独的外圈色：保留中心的 RGB 只让透明度渐隐，否则边缘会发灰。
        var color = Parse(inner);
        var edge = outer is null ? Color.FromArgb(0, color.R, color.G, color.B) : Parse(outer);
        var brush = new RadialGradientBrush
        {
            Center = center,
            GradientOrigin = center,
            RadiusX = radiusX,
            RadiusY = radiusY ?? radiusX,
        };
        brush.GradientStops.Add(new GradientStop(color, 0));
        brush.GradientStops.Add(new GradientStop(edge, 1));
        Store(resources, key, brush);
    }

    /// <summary>一档颜色：默认浅底，悬停时向档位色加深 20%；选中态在样式里用实色。</summary>
    private static void SetGrade(ResourceDictionary resources, string name, string grade, string fill, string border)
    {
        var to = Set(resources, $"Grade{name}Brush", grade);
        var from = Set(resources, $"Grade{name}FillBrush", fill);
        Set(resources, $"Grade{name}BorderBrush", border);
        var hover = Color.FromRgb(
            (byte)(from.R + (to.R - from.R) * 0.20),
            (byte)(from.G + (to.G - from.G) * 0.20),
            (byte)(from.B + (to.B - from.B) * 0.20));
        Store(resources, $"Grade{name}HoverBrush", new SolidColorBrush(hover));
    }
}
