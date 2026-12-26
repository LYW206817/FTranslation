using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FastTranslation.Core;
using Xunit;
using static FastTranslation.Platform.Windows.Tests.OverlayTestThread;

namespace FastTranslation.Platform.Windows.Tests;

[Collection("WpfOverlay")]
public sealed class ResultCardWindowTests
{
    private static readonly CapturedSelection Selection = CapturedSelection.Empty(new ScreenPoint(140, 140));
    private static readonly string LongText = string.Join(" ", Enumerable.Repeat("The train leaves at nine.", 48)) + " Final stop.";

    [Fact]
    public void ShortSourceStaysCompactAndSelectableWithoutExpander() => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        var window = Show(card, "a short sample");
        var box = Source(window);
        Assert.True(box.IsReadOnly);
        Assert.Equal("a short sample", box.Text);
        Assert.InRange(box.ActualHeight, 1, 28);
        Assert.DoesNotContain(Buttons(window), n => n is "展开原文" or "收起原文");
        Assert.False(window.ShowActivated);
        box.Select(2, 5);
        Flush(window);
        Assert.Contains("复制选中", Buttons(window));
        Assert.Equal("short", box.SelectedText);
        Assert.Contains("复制", Buttons(window));
    });

    [Fact]
    public void SourceWrappingBelowOldCharacterLimitHasNoUnreachableLines() => RunInSta(() =>
    {
        const string text = "A) The route begins along the harbor. B) The bridge closes at noon. "
            + "C) A short train stops at the port. D) Return home before sunset.";
        using var card = new ResultCardWindow();
        var window = Show(card, text);
        var box = Source(window);
        Assert.Equal(text, box.Text);
        if (box.ExtentHeight > box.ViewportHeight + 1) Invoke(window, "展开原文");
        Assert.True(box.ExtentHeight <= box.ViewportHeight + 1);
    });

    [Fact]
    public void LongTextExpandsScrollsAndResetsBetweenResults() => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        var window = Show(card, LongText);
        var box = Source(window);
        var compactHeight = box.ActualHeight;
        Assert.Equal(LongText, box.Text);
        Assert.True(box.ExtentHeight > box.ViewportHeight && compactHeight < 100,
            $"Collapsed {box.ActualWidth}x{compactHeight}, extent {box.ExtentHeight}, viewport {box.ViewportHeight}");
        Assert.Contains("展开原文", Buttons(window));
        Invoke(window, "展开原文");
        Assert.True(box.ActualHeight > compactHeight);
        Assert.True(box.ExtentHeight > box.ViewportHeight);
        Assert.Equal(ScrollBarVisibility.Auto, box.VerticalScrollBarVisibility);
        box.ScrollToEnd();
        Flush(window);
        Assert.True(box.VerticalOffset > 0);
        var lastGlyph = box.GetRectFromCharacterIndex(box.Text.Length - 1, trailingEdge: true);
        Assert.False(lastGlyph.IsEmpty);
        Assert.InRange(lastGlyph.Bottom, 1, box.ActualHeight + 1);
        box.Select(box.Text.Length - 11, 11);
        Assert.Equal("Final stop.", box.SelectedText);
        Invoke(window, "收起原文");
        Assert.Equal(0, box.VerticalOffset);
        Assert.Equal(0, box.SelectionLength);
        Invoke(window, "展开原文");
        Show(card, "next");
        Assert.Equal("next", Source(window).Text);
        Assert.DoesNotContain("收起原文", Buttons(window));
        card.ShowNotice("提示");
        Flush(window);
        Assert.False(box.IsVisible);
        Assert.Empty(box.Text);
    });

    [Fact]
    public void LoadingAndHideCannotExposePreviousSelectionOrKeepExpandedState() => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        var window = Show(card, LongText);
        var box = Source(window);
        Invoke(window, "展开原文");
        card.ShowLoading("new preview", Selection);
        Flush(window);
        Assert.Equal("new preview", box.Text);
        Assert.DoesNotContain("收起原文", Buttons(window));
        card.Hide();
        Assert.Empty(box.Text);
        Assert.False(window.IsVisible);
    });

    [Fact]
    public void LoadingToResultOfSameSizeKeepsToggleAndBoundsNearScreenEdge() => RunInSta(() =>
    {
        var work = MonitorWorkArea.ForPoint(Selection.Anchor);
        var edge = Selection with { Anchor = new ScreenPoint(work.WorkPhysical.X + work.WorkPhysical.Width - 8,
            work.WorkPhysical.Y + work.WorkPhysical.Height - 12) };
        using var card = new ResultCardWindow();
        card.ShowLoading(LongText, edge);
        var window = VisibleWindow();
        Flush(window);
        Assert.Contains("展开原文", Buttons(window));
        card.ShowResult(new TranslationResult(LongText, LongText, "auto", "Chinese", "sample", 21, false),
            edge, "英语 → 中文(简体)");
        Flush(window);
        Invoke(window, "展开原文");
        Assert.InRange(window.ActualHeight, 100, work.Height * 0.6 + 1);
        Assert.True(card.OwnsWindow(new System.Windows.Interop.WindowInteropHelper(window).Handle.ToInt64()));
        Assert.False(card.OwnsWindow(0));
        Assert.Contains("复制", Buttons(window));
        Assert.DoesNotContain("替换原文", Buttons(window));
        Assert.DoesNotContain("插入译文", Buttons(window));
        var origin = Assert.IsType<ScreenPoint>(card.VisibleResultOrigin);
        Assert.True(origin.Y + window.ActualHeight * work.ScaleY <= work.WorkPhysical.Y + work.WorkPhysical.Height + 2);
    });

    [Fact]
    public void WriteBackActionsFollowEditorEvidenceAndSettingAcrossResults() => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        var source = new CapturedSelection("Earth", [], Selection.Anchor, CaptureMethod.UiAutomation,
            "editor", 1, [5, 6], true);
        var result = new TranslationResult("Earth", "地球", "en", "zh", "sample", 1, false);
        card.ShowResult(result, source);
        var window = VisibleWindow();
        Flush(window);
        var actions = Find<Button>(window).Where(b => b.Content is "插入译文" or "替换原文").ToArray();
        Assert.Equal(2, actions.Length);
        Assert.All(actions, button => Assert.True(button.IsVisible && button.IsEnabled));

        var pending = source with
        {
            IsWritable = false, IsUnverifiedEditor = true, Method = CaptureMethod.ClipboardFallback,
            SourceElementRuntimeId = null,
        };
        card.ShowResult(result, pending);
        Flush(window);
        Assert.All(actions, button =>
        {
            Assert.True(button.IsVisible);
            Assert.False(button.IsEnabled);
            Assert.True(ToolTipService.GetShowOnDisabled(button));
            Assert.Equal("未能定位原选区，请重新划选", button.ToolTip);
        });
        card.ShowResult(result, source, null, writeBackEnabled: false);
        Flush(window);
        Assert.All(actions, button => Assert.False(button.IsVisible));
        Assert.Contains("复制", Buttons(window));
        card.ShowResult(result, source);
        Flush(window);
        Assert.All(actions, button =>
        {
            Assert.True(button.IsVisible && button.IsEnabled);
            Assert.Null(button.ToolTip);
        });
        card.ShowResult(result, source with { IsWritable = false });
        Flush(window);
        Assert.All(actions, button => Assert.False(button.IsVisible));
    });

    [Fact]
    public void SystemCloseAllowsAnotherSelectionOnTheSameResultCard() => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        var closed = 0;
        card.Dismissed += () => closed++;
        var window = Show(card, "first");
        window.Close();
        Flush(window);
        Assert.False(window.IsVisible);
        Assert.Equal(1, closed);
        Assert.Same(window, Show(card, "second"));
        Assert.Equal("second", Source(window).Text);
    });

    [Theory]
    [InlineData(true, "已替换")]
    [InlineData(false, "已插入")]
    public void SuccessfulWriteShowsUndoHintAndRestoresActionsForNewResult(bool replaced, string label) => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        var window = Show(card, "Earth");
        card.Hide();
        card.ShowWriteBackSuccess(replaced);
        Flush(window);
        Assert.True(window.IsVisible);
        Assert.Contains(Find<TextBlock>(window), t => t.IsVisible && t.Text.StartsWith(label) && t.Text.Contains("Ctrl+Z"));
        Assert.DoesNotContain(Buttons(window), n => n is "插入译文" or "替换原文" or "复制");
        Assert.Same(window, Show(card, "next"));
        Assert.Equal("next", Source(window).Text);
        Assert.Contains("复制", Buttons(window));
    });

    [Fact]
    public void FailedWriteRetainsTranslationUntilExplicitCopyAndResetsForNewResult() => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        var source = new CapturedSelection("Earth", [], new ScreenPoint(140, 140), CaptureMethod.UiAutomation,
            "editor", 20, [2], true);
        var result = new TranslationResult("Earth", "地球", "English", "Chinese", "sample", 10, false);
        var copies = 0;
        card.CopyRequested += () => copies++;
        card.ShowResult(result, source);
        var window = VisibleWindow();
        card.Hide();
        card.ShowWriteBackFailure(result, source, "英语 → 中文", "原选区已变化，请重新划选或复制译文");
        Flush(window);
        Assert.Equal("Earth", Source(window).Text);
        Assert.Contains(Find<TextBlock>(window), t => t.IsVisible && t.Text == "地球");
        Assert.Contains(Find<TextBlock>(window), t => t.IsVisible && t.Text.Contains("原选区已变化"));
        Assert.DoesNotContain(Buttons(window), n => n is "插入译文" or "替换原文");
        Assert.Equal(0, copies);
        Invoke(window, "复制");
        Assert.Equal(1, copies);
        card.ShowResult(result, source);
        Flush(window);
        Assert.Contains("插入译文", Buttons(window));
        Assert.DoesNotContain(Find<TextBlock>(window), t => t.IsVisible && t.Text.Contains("原选区已变化"));
    });

    private static Window Show(ResultCardWindow card, string text)
    {
        card.ShowResult(new TranslationResult(text, "译文", "auto", "Chinese", "sample", 10, false),
            Selection, "英语 → 中文(简体)");
        var window = VisibleWindow();
        Flush(window);
        return window;
    }

    private static Window VisibleWindow() => Assert.Single(PresentationSource.CurrentSources.Cast<PresentationSource>()
        .Where(s => s.CheckAccess()).Select(s => s.RootVisual).OfType<Window>(), w => w.IsVisible);

    private static void Flush(Window window)
    {
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        window.UpdateLayout();
    }

    private static TextBox Source(Window window) =>
        Assert.Single(Find<TextBox>(window), box => AutomationProperties.GetName(box) == "原文");

    private static IEnumerable<string> Buttons(Window window) =>
        Find<Button>(window).Where(b => b.IsVisible).Select(b => AutomationProperties.GetName(b));

    private static void Invoke(Window window, string name)
    {
        var button = Assert.Single(Find<Button>(window), b => b.IsVisible && AutomationProperties.GetName(b) == name);
        ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();
        Flush(window);
    }

    private static IEnumerable<T> Find<T>(DependencyObject node) where T : DependencyObject
    {
        if (node is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            foreach (var item in Find<T>(VisualTreeHelper.GetChild(node, i))) yield return item;
    }
}
