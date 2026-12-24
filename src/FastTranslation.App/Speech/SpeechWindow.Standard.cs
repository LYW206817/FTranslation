using System.Windows.Controls;
using System.Windows.Threading;
using FastTranslation.Core.Speech;

namespace FastTranslation.App.Speech;

public sealed partial class SpeechWindow
{
    private const double LastPageStartBudgetMs = 800;
    private const double MinimumPageIntervalMs = 400;
    private const double DensePageIntervalMs = 950;
    private readonly DispatcherTimer _pageTimer = new(DispatcherPriority.Background);
    private (int Id, int TargetEnd, string Target)? _pagedCaption;
    private int _pageIndex;

    private bool FollowStandardPages()
    {
        if (Mode != SpeechMode.Standard || MoviePanel.DataContext is not SpeechLineRow row
            || string.IsNullOrWhiteSpace(row.MovieTargetText)) return false;

        // v263：长译文只滚到末尾会丢掉开头。按控件实际折行翻页，不拆原文、历史项或上游请求。
        var pages = Math.Max(PageCount(MovieSource), PageCount(MovieTarget));
        if (pages <= 1)
        {
            ResetPages();
            return false;
        }

        // v265：识别终稿只改标点也曾把末页拉回首页。用累计译文终点区分同句内的重复片段，
        // 不拿还会变化的原文当翻页标识。原文仍立即更新，折行数变化由下方重新限制页码。
        var caption = (row.SentenceId, row.Line.Target.Length, row.MovieTargetText);
        if (_pagedCaption != caption)
        {
            // 原文草稿可能连续刷新上一对字幕。相同片段不重置时钟，新译文不排队等旧页。
            _pageTimer.Stop();
            _pagedCaption = caption;
            _pageIndex = 0;
        }
        _pageIndex = Math.Min(_pageIndex, pages - 1);
        ShowPage(MovieSource, pages);
        ShowPage(MovieTarget, pages);
        if (_pageIndex + 1 < pages && !_paused) SchedulePage(pages, row.MovieTargetText.Length);
        else _pageTimer.Stop();
        return true;

        static int PageCount(TextBox box) => box.IsVisible ? (box.LineCount - 1) / box.MaxLines + 1 : 0;
    }

    private void SchedulePage(int pages, int targetLength)
    {
        // v265：按旧节奏，多行窗还没翻第二页就被下一次短译替换。两至三页时为末页
        // 留出一个阅读间隔；页数更多也不无限加速，不为播放旧页阻塞新译文。
        // 密集长译文每页接近整行，400 ms 只够扫到开头。只放慢这类长页，新译文仍优先。
        var minimum = pages >= 3 && targetLength >= 20 * pages ? DensePageIntervalMs : MinimumPageIntervalMs;
        var interval = TimeSpan.FromMilliseconds(Math.Max(minimum, LastPageStartBudgetMs / (pages - 1)));
        // 相同片段的草稿刷新不重置剩余时间；只在实际折行数改变时调整节奏。
        if (_pageTimer.Interval != interval) _pageTimer.Interval = interval;
        _pageTimer.Start();
    }

    private void ShowPage(TextBox box, int pages)
    {
        if (!box.IsVisible || box.LineCount <= 0) return;
        // 双语行数常不相等。按各自可滚动行数同步推进，末屏靠底，不跳过中间行。
        var extra = Math.Max(0, box.LineCount - box.MaxLines);
        var first = (int)Math.Round((double)extra * _pageIndex / (pages - 1));
        var caret = box.GetCharacterIndexFromLineIndex(first);
        if (caret >= 0) box.CaretIndex = caret;
        box.ScrollToVerticalOffset(first * box.ExtentHeight / box.LineCount);
    }

    private void PageTimer_Tick(object? sender, EventArgs e)
    {
        if (!IsVisible || !IsMovie || _paused || SelectedCaption() is not null) return;
        _pageIndex++;
        if (!FollowStandardPages()) ResetPages();
    }

    private void ResetPages()
    {
        _pageTimer.Stop();
        _pagedCaption = null;
        _pageIndex = 0;
    }
}
