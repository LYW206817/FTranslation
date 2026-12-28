using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace FastTranslation.Platform.Windows;

/// <summary>浮层各界面共用的设计 token(与 App.xaml 的配色一致)。</summary>
internal static class FtTheme
{
    internal static class Keys
    {
        internal const string Brand = "FtBrandBrush";
        internal const string BrandText = "FtBrandTextBrush";
        internal const string MarkBlue = "FtMarkBlueBrush";
        internal const string MarkMint = "FtMarkMintBrush";
        internal const string BrandHover = "FtBrandHoverBrush";
        internal const string BrandPressed = "FtBrandPressedBrush";
        internal const string BrandFill = "FtBrandFillBrush";
        internal const string OnBrandText = "FtOnBrandTextBrush";
        internal const string Accent = "FtAccentBrush";
        internal const string WindowBg = "FtWindowBgBrush";
        internal const string Surface = "FtSurfaceBrush";
        internal const string Hair = "FtHairBrush";
        internal const string HairStrong = "FtHairStrongBrush";
        internal const string BorderStrong = "FtBorderStrongBrush";
        internal const string Hover = "FtHoverBrush";
        internal const string TextPrimary = "FtTextPrimaryBrush";
        internal const string TextSecondary = "FtTextSecondaryBrush";
        internal const string TextMuted = "FtTextMutedBrush";
        internal const string Danger = "FtDangerBrush";
        internal const string Notice = "FtNoticeBrush";
    }

    // v148：v144 把可变 SolidColorBrush 直接塞进 Button Style 的 Setter/Trigger；WPF 首次
    // 封口（Seal）Style 时会自动 Freeze 其中的 Freezable，导致首次切主题时 FtTheme.Refresh
    // 就地改色直接抛 InvalidOperationException，进而打断 App.ApplyAppearance（标题栏和强调色
    // 芯片卡死在旧主题）。改为共享 ResourceDictionary 放冻结画刷，模板和元素统一走 DynamicResource。
    internal static readonly ResourceDictionary Resources = CreateResources();
    internal static readonly FontFamily UiFont = new("Segoe UI, Microsoft YaHei UI");

    private static ResourceDictionary CreateResources()
    {
        var resources = new ResourceDictionary();
        ApplyPalette(resources);
        return resources;
    }

    internal static void Attach(Window window)
    {
        if (!window.Resources.MergedDictionaries.Contains(Resources))
            window.Resources.MergedDictionaries.Add(Resources);
    }

    internal static T Bind<T>(this T element, DependencyProperty property, string resourceKey)
        where T : FrameworkElement
    {
        element.SetResourceReference(property, resourceKey);
        return element;
    }

    /// <summary>主题或强调色切换后，把浮层资源字典里的冻结画刷整支替换，由 DynamicResource 自动重解析。</summary>
    internal static void Refresh() => ApplyPalette(Resources);

    private static void ApplyPalette(ResourceDictionary resources)
    {
        var p = ThemePalette.Active;
        Set(resources, Keys.Brand, p.Brand);
        Set(resources, Keys.BrandText, p.BrandText);
        Set(resources, Keys.MarkBlue, ThemePalette.MarkBlue);
        Set(resources, Keys.MarkMint, ThemePalette.MarkMint);
        Set(resources, Keys.BrandHover, p.BrandHover);
        Set(resources, Keys.BrandPressed, p.BrandPressed);
        Set(resources, Keys.BrandFill, p.BrandFill);
        Set(resources, Keys.OnBrandText, p.OnBrandText);
        Set(resources, Keys.Accent, p.Accent);
        Set(resources, Keys.WindowBg, p.WindowBg);
        Set(resources, Keys.Surface, p.Surface);
        Set(resources, Keys.Hair, p.Hair);
        Set(resources, Keys.HairStrong, p.HairStrong);
        Set(resources, Keys.BorderStrong, p.BorderStrong);
        Set(resources, Keys.Hover, p.Hover);
        Set(resources, Keys.TextPrimary, p.TextPrimary);
        Set(resources, Keys.TextSecondary, p.TextSecondary);
        Set(resources, Keys.TextMuted, p.TextMuted);
        Set(resources, Keys.Danger, p.Danger);
        Set(resources, Keys.Notice, p.Notice);
    }

    private static void Set(ResourceDictionary resources, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        if (resources[key] is SolidColorBrush existing && existing.Color == color) return;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }

    private static ControlTemplate ButtonTemplate(CornerRadius corner)
    {
        var bd = new FrameworkElementFactory(typeof(Border), "bd");
        bd.SetValue(Border.CornerRadiusProperty, corner);
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
        bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Button.BorderBrushProperty));
        bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Button.BorderThicknessProperty));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Button.PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        return new ControlTemplate(typeof(Button)) { VisualTree = bd };
    }

    /// <summary>安静的胶囊按钮：透明，悬停时填色。用在工具条内部。</summary>
    internal static Style PillGhost() => TemplateStyle(
        bgKey: null, fgKey: Keys.TextPrimary, borderKey: null, corner: new CornerRadius(6),
        hoverBgKey: Keys.Hover, hoverBorderKey: null, pressedBgKey: Keys.BrandFill);

    /// <summary>标准次要按钮(白底，强细线边框)。</summary>
    internal static Style Ghost() => TemplateStyle(
        bgKey: Keys.Surface, fgKey: Keys.TextPrimary, borderKey: Keys.BorderStrong, corner: new CornerRadius(6),
        hoverBgKey: Keys.Hover, hoverBorderKey: Keys.Accent, pressedBgKey: Keys.BrandFill);

    /// <summary>品牌主按钮。</summary>
    internal static Style Primary() => TemplateStyle(
        bgKey: Keys.Brand, fgKey: Keys.OnBrandText, borderKey: Keys.Brand, corner: new CornerRadius(6),
        hoverBgKey: Keys.BrandHover, hoverBorderKey: null, pressedBgKey: Keys.BrandPressed,
        // v68：禁用态跟 XAML 主按钮对齐(HairStrong 底 + TextSecondary 字)，
        // 旧的 #A9C0F2/#E9EEFB 在深色主题下是一块突兀的浅蓝。
        disabledBgKey: Keys.HairStrong, disabledFgKey: Keys.TextSecondary);

    /// <summary>圆形安静按钮(卡片的 ✕)。</summary>
    internal static Style RoundGhost() => TemplateStyle(
        bgKey: null, fgKey: Keys.TextSecondary, borderKey: null, corner: new CornerRadius(12),
        hoverBgKey: Keys.Hover, hoverBorderKey: null, pressedBgKey: Keys.BrandFill,
        hoverFgKey: Keys.TextPrimary);

    private static Style TemplateStyle(
        string? bgKey, string fgKey, string? borderKey, CornerRadius corner,
        string hoverBgKey, string? hoverBorderKey, string pressedBgKey,
        string? hoverFgKey = null, string? disabledBgKey = null, string? disabledFgKey = null)
    {
        var s = new Style(typeof(Button));
        s.Setters.Add(new Setter(Button.ForegroundProperty, new DynamicResourceExtension(fgKey)));
        s.Setters.Add(new Setter(Button.FontSizeProperty, 12.0));
        s.Setters.Add(new Setter(Button.CursorProperty, Cursors.Hand));
        s.Setters.Add(new Setter(Button.FocusableProperty, false));
        s.Setters.Add(new Setter(Button.TemplateProperty, ButtonTemplate(corner)));
        // 必须总是设置 Background(透明也算)：不设的话，Fluent 主题的
        // 灰色按钮底会透过 TemplateBinding 渗出来(v18 的「灰块」bug)
        s.Setters.Add(new Setter(Button.BackgroundProperty,
            bgKey is null ? Brushes.Transparent : new DynamicResourceExtension(bgKey)));
        if (borderKey is not null)
        {
            s.Setters.Add(new Setter(Button.BorderBrushProperty, new DynamicResourceExtension(borderKey)));
            s.Setters.Add(new Setter(Button.BorderThicknessProperty, new Thickness(1)));
        }
        else
        {
            s.Setters.Add(new Setter(Button.BorderThicknessProperty, new Thickness(0)));
        }

        var hover = new Trigger { Property = Button.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Button.BackgroundProperty, new DynamicResourceExtension(hoverBgKey)));
        if (hoverBorderKey is not null) hover.Setters.Add(new Setter(Button.BorderBrushProperty, new DynamicResourceExtension(hoverBorderKey)));
        if (hoverFgKey is not null) hover.Setters.Add(new Setter(Button.ForegroundProperty, new DynamicResourceExtension(hoverFgKey)));
        s.Triggers.Add(hover);

        var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Button.BackgroundProperty, new DynamicResourceExtension(pressedBgKey)));
        s.Triggers.Add(pressed);

        var disabled = new Trigger { Property = Button.IsEnabledProperty, Value = false };
        if (disabledBgKey is not null) disabled.Setters.Add(new Setter(Button.BackgroundProperty, new DynamicResourceExtension(disabledBgKey)));
        if (disabledFgKey is not null) disabled.Setters.Add(new Setter(Button.ForegroundProperty, new DynamicResourceExtension(disabledFgKey)));
        else disabled.Setters.Add(new Setter(Button.OpacityProperty, 0.45));
        if (disabledBgKey is not null && borderKey is not null)
            disabled.Setters.Add(new Setter(Button.BorderBrushProperty, new DynamicResourceExtension(disabledBgKey)));
        s.Triggers.Add(disabled);
        return s;
    }

    /// <summary>16 单位线性图标几何(Lucide 风格，1.5px 圆头描边)。</summary>
    internal static class Icons
    {
        internal const string Copy =
            "M 5.5,5.5 V 4 A 2,2 0 0 1 7.5,2 H 12 A 2,2 0 0 1 14,4 V 8.5 A 2,2 0 0 1 12,10.5 H 10.5 " +
            "M 10.5,5.5 H 4 A 2,2 0 0 0 2,7.5 V 12 A 2,2 0 0 0 4,14 H 10.5 A 2,2 0 0 0 12.5,12 V 7.5 A 2,2 0 0 0 10.5,5.5 Z";
        internal const string Bolt = "M 9.5,1.5 L 3.5,9.5 H 7.5 L 6.5,14.5 L 12.5,6.5 H 8.5 Z";

        /// <summary>取景框（四角）:截图翻译,与「翻译」的闪电在形状和颜色上都区分开。</summary>
        internal const string Viewfinder =
            "M 2,6.5 V 4 A 2,2 0 0 1 4,2 H 6.5 " +
            "M 9.5,2 H 12 A 2,2 0 0 1 14,4 V 6.5 " +
            "M 14,9.5 V 12 A 2,2 0 0 1 12,14 H 9.5 " +
            "M 6.5,14 H 4 A 2,2 0 0 1 2,12 V 9.5 " +
            "M 10.4,8 A 2.4,2.4 0 1 1 5.6,8 A 2.4,2.4 0 1 1 10.4,8 Z";
        internal const string AudioWave = "M 2,6 V 10 M 5,4 V 12 M 8,2 V 14 M 11,4 V 12 M 14,6 V 10";
        internal const string Bookmark = "M 4,2 H 12 V 14 L 8,11 L 4,14 Z";
    }

    internal static Path Icon(string data, string strokeKey) => new Path
    {
        Data = Geometry.Parse(data),
        StrokeThickness = 1.5,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round,
        Width = 14,
        Height = 14,
        Stretch = Stretch.Uniform,
        VerticalAlignment = VerticalAlignment.Center,
    }.Bind(Shape.StrokeProperty, strokeKey);
}
