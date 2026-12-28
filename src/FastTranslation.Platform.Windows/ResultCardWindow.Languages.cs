using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using FastTranslation.Core;

namespace FastTranslation.Platform.Windows;

public sealed partial class ResultCardWindow
{
    private readonly Popup _languages = new()
    {
        AllowsTransparency = true, Placement = PlacementMode.Bottom, StaysOpen = true,
        Focusable = false, VerticalOffset = 3,
    };

    private void Direction_Click(object sender, RoutedEventArgs e)
    {
        if (_languages.Child is null)
        {
            // 下拉层不激活窗口，切换方向后沿用同一次捕获，写入前仍复核原选区。
            var items = new StackPanel();
            items.Children.Add(LanguageButton("auto", "自动（中英互译）"));
            foreach (var language in LanguageCatalog.Languages)
                items.Children.Add(LanguageButton(language.Code, FriendlyName(language.DisplayName)));
            var menu = new Border
            {
                Padding = new Thickness(5), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
                Child = new ScrollViewer
                {
                    Focusable = false, Content = items, MaxHeight = 265,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                },
            }.Bind(Border.BorderBrushProperty, FtTheme.Keys.HairStrong).Bind(Border.BackgroundProperty, FtTheme.Keys.Surface);
            menu.Resources.MergedDictionaries.Add(FtTheme.Resources);
            _languages.Child = menu;
            _languages.PlacementTarget = _direction;
        }
        _languages.IsOpen = !_languages.IsOpen;
    }

    private Button LanguageButton(string code, string label)
    {
        var item = ResultCardVisuals.Action(label, label);
        item.Width = 164;
        item.Click += (_, _) =>
        {
            _languages.IsOpen = false;
            TargetLanguageRequested?.Invoke(code);
        };
        return item;
    }

    private bool ContainsLanguageMenu(ScreenPoint point) =>
        _languages.IsOpen && PresentationSource.FromVisual(_languages.Child) is HwndSource source
        && NativeMethods.GetWindowRect(source.Handle, out var rect)
        && point.X >= rect.Left && point.X < rect.Right && point.Y >= rect.Top && point.Y < rect.Bottom;

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_direction.IsMouseOver) _languages.IsOpen = false;
    }
}
