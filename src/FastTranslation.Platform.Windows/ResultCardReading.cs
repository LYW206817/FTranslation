using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using FastTranslation.Core;

namespace FastTranslation.Platform.Windows;

internal enum CardView { Translation, Both, Source }

/// <summary>只负责排版。保存、朗读、复制与写回始终使用未拆分的字符串。</summary>
internal sealed class ResultCardReading : StackPanel
{
    internal const double ShortWidth = 420;
    private const double ContentWidth = ShortWidth - 38;
    private const int MaxShortLines = 5;
    private readonly StackPanel _paragraphs = new();
    private readonly List<(TextBlock Block, string Text)> _lines = [];
    private double _layoutWidth;
    internal ResultCardSource Source { get; } = new();
    internal StackPanel Dictionary { get; } = new();
    private string[] _original = [];
    private string[] _translated = [];
    private string _translation = "";
    private double _shortSize;
    internal bool LongForm { get; private set; }
    internal bool CanCompare => LongForm && _original.Length > 1 && _original.Length == _translated.Length;
    internal CardView View { get; private set; }
    internal bool Expanded { get; private set; }
    internal bool SourceOpen { get; private set; }

    internal ResultCardReading()
    {
        Children.Add(_paragraphs);
        Children.Add(Dictionary);
        Children.Add(Source);
    }

    internal void Reset(string source, string translation, bool dictionary = false, string? language = null)
    {
        _paragraphs.Children.Clear();
        Dictionary.Children.Clear();
        Source.Text = source;
        _translation = translation;
        _shortSize = language is "English" or "en" ? 18 : 17;
        SourceOpen = Expanded = false;
        View = CardView.Translation;
        LongForm = !dictionary && (NeedsReader(source, 17) || NeedsReader(translation, _shortSize));
        _original = LongForm ? Paragraphs(source) : [];
        _translated = LongForm ? Paragraphs(translation) : [];
        Dictionary.Visibility = dictionary ? Visibility.Visible : Visibility.Collapsed;
        Present();
    }

    private static bool NeedsReader(string text, double fontSize)
    {
        if (text.Length == 0) return false;
        // 用短卡正文的真实字形和可用宽度决定模式，中文、拉丁字符和显式换行都参与测量。
        var probe = ResultCardVisuals.Paragraph(text, fontSize, 27);
        probe.Measure(new Size(ContentWidth, double.PositiveInfinity));
        return probe.DesiredSize.Height > 27 * MaxShortLines + 1;
    }

    private static string[] Paragraphs(string text) =>
        text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal void Switch(CardView view)
    {
        if (!LongForm) SourceOpen = !SourceOpen;
        else View = view;
        Present();
    }

    internal void ToggleSize()
    {
        Expanded = !Expanded;
        Present();
    }

    private void Present()
    {
        Source.Present(SourceOpen || View == CardView.Source, LongForm, Expanded);
        _paragraphs.Children.Clear();
        _lines.Clear();
        _layoutWidth = 0;
        if (View == CardView.Source || Dictionary.Visibility == Visibility.Visible || _translation.Length == 0) return;
        if (!LongForm)
        {
            var text = ResultCardVisuals.Paragraph(_translation, _shortSize, 27);
            AutomationProperties.SetName(text, "译文");
            _paragraphs.Children.Add(text);
            return;
        }
        for (var i = 0; i < _translated.Length; i++)
        {
            var group = new StackPanel();
            var paragraph = ResultCardVisuals.Paragraph(_translated[i], Expanded ? 17 : 16, Expanded ? 29 : 26);
            _lines.Add((paragraph, _translated[i]));
            group.Children.Add(paragraph);
            if (View == CardView.Both && CanCompare) group.Children.Add(OriginalLine(_original[i]));
            if (i != 0) group.Margin = new Thickness(0, View == CardView.Both ? 18 : Expanded ? 15 : 12, 0, 0);
            _paragraphs.Children.Add(group);
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_layoutWidth != availableSize.Width && double.IsFinite(availableSize.Width))
        {
            _layoutWidth = availableSize.Width;
            foreach (var (block, text) in _lines) BalanceLines(block, text, _layoutWidth);
        }
        return base.MeasureOverride(availableSize);
    }

    // 中文短段尽量在标点处换行。只有实测行数不增加时才采用，展开和收起都从原字符串重排。
    private static void BalanceLines(TextBlock block, string text, double width)
    {
        block.Text = text;
        if (width <= 0 || text.AsSpan().IndexOfAny("，。！？；：") < 0) return;
        var available = new Size(width, double.PositiveInfinity);
        block.Measure(available);
        var height = block.DesiredSize.Height;
        var count = (int)Math.Round(height / block.LineHeight);
        if (count is < 2 or > 4) return;
        var parts = System.Text.RegularExpressions.Regex.Split(text, "(?<=[，。！？；：])");
        if (parts.Length < count) return;

        var probe = ResultCardVisuals.Paragraph("", block.FontSize, block.LineHeight);
        var line = "";
        var lines = new List<string>();
        foreach (var part in parts)
        {
            probe.Text = line + part;
            probe.Measure(available);
            if (probe.DesiredSize.Height > block.LineHeight + 1)
            {
                if (line.Length == 0 || lines.Count + 1 >= count) return;
                lines.Add(line);
                line = part;
            }
            else line += part;
        }
        if (lines.Count == 0) return;
        lines.Add(line);
        block.Text = string.Join('\n', lines);
        block.Measure(available);
        if (block.DesiredSize.Height > height + 1) block.Text = text;
    }

    private Grid OriginalLine(string text)
    {
        var source = ResultCardVisuals.Paragraph(text, Expanded ? 15 : 14, Expanded ? 24 : 22, FtTheme.Keys.TextSecondary);
        source.Margin = new Thickness(13, 0, 0, 0);
        var line = new Border
        {
            Width = 2, CornerRadius = new CornerRadius(1), Margin = new Thickness(0, 4, 0, 3),
            HorizontalAlignment = HorizontalAlignment.Left, Opacity = 0.64,
        }.Bind(Border.BackgroundProperty, FtTheme.Keys.MarkMint);
        return new Grid { Margin = new Thickness(0, 6, 0, 0), Children = { line, source } };
    }

    // 译文和对照按段定位。任一端分段不一致或原文整篇可选时，按已读比例恢复。
    internal (int Paragraph, double Fraction) Locate(ScrollViewer scroll)
    {
        var offset = scroll.VerticalOffset;
        var fraction = scroll.ScrollableHeight > 0 ? offset / scroll.ScrollableHeight : 0;
        if (offset <= 0 || fraction >= 1 || _paragraphs.Children.Count < 2) return (-1, fraction);
        for (var i = _paragraphs.Children.Count - 1; i >= 0; i--)
        {
            var paragraph = (FrameworkElement)_paragraphs.Children[i];
            var top = paragraph.TranslatePoint(default, this).Y;
            if (top <= offset) return (i, (offset - top) / Math.Max(1, paragraph.ActualHeight));
        }
        return (-1, 0);
    }

    internal void Restore(ScrollViewer scroll, (int Paragraph, double Fraction) position, double progress)
    {
        if (position.Paragraph >= 0 && position.Paragraph < _paragraphs.Children.Count)
        {
            var block = (FrameworkElement)_paragraphs.Children[position.Paragraph];
            scroll.ScrollToVerticalOffset(block.TranslatePoint(default, this).Y + block.ActualHeight * position.Fraction);
        }
        else scroll.ScrollToVerticalOffset(scroll.ScrollableHeight * progress);
    }
}
