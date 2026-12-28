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
    public void ShortSentenceStartsWithTranslationAndExpandsSelectableSource() => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        var window = Show(card, "a short sample");
        var box = Source(window);
        Assert.True(box.IsReadOnly);
        Assert.Equal("a short sample", box.Text);
        Assert.False(box.IsVisible);
        Assert.InRange(window.ActualWidth, 419, 421);
        Assert.InRange(window.ActualHeight, 140, 165);
        Assert.False(window.ShowActivated);
        Assert.Contains("展开原文", Buttons(window));
        Assert.DoesNotContain("展开阅读", Buttons(window));
        Invoke(window, "展开原文");
        Assert.True(box.IsVisible);
        box.Select(2, 5);
        Flush(window);
        Assert.Contains("复制选中", Buttons(window));
        Assert.Equal("short", box.SelectedText);
        Assert.Contains("复制", Buttons(window));
        Invoke(window, "收起原文");
        Assert.False(box.IsVisible);
        Assert.Equal(0, box.SelectionLength);
    });

    [Fact]
    public void EitherSideCanRequireLongLayoutIncludingExplicitLineBreaks() => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        var window = Show(card, "一\n二\n三\n四\n五");
        Assert.Contains("展开原文", Buttons(window));
        Show(card, "一\n二\n三\n四\n五\n六");
        Assert.Contains("展开阅读", Buttons(window));
        card.ShowResult(new TranslationResult("hello", new string('好', 180), "auto", "Chinese", "sample", 1, false), Selection);
        Flush(window);
        Assert.Contains("展开阅读", Buttons(window));
        Assert.DoesNotContain("对照", Buttons(window));
    });

    [Fact]
    public void LongTextHasOneScrollableBodyAndFixedActionsWithSelectableOriginal() => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        var window = Show(card, LongText);
        var box = Source(window);
        var scroll = ReadingArea(window);
        Assert.False(box.IsVisible);
        Assert.Equal(LongText, box.Text);
        Assert.InRange(window.ActualWidth, 543, 545);
        Assert.DoesNotContain("对照", Buttons(window));
        Invoke(window, "原文");
        Assert.True(box.IsVisible);
        Assert.True(scroll.ScrollableHeight > 0);
        Assert.Equal(ScrollBarVisibility.Disabled, box.VerticalScrollBarVisibility);
        var copy = Find<Button>(window).Single(b => AutomationProperties.GetName(b) == "复制译文");
        var origin = copy.TranslatePoint(default, window);
        scroll.ScrollToBottom();
        Flush(window);
        Assert.Equal(origin, copy.TranslatePoint(default, window));
        Assert.True(scroll.VerticalOffset > 0);
        var lastGlyph = box.GetRectFromCharacterIndex(box.Text.Length - 1, trailingEdge: true);
        Assert.False(lastGlyph.IsEmpty);
        Assert.InRange(box.TranslatePoint(lastGlyph.BottomRight, scroll).Y, 1, scroll.ActualHeight + 1);
        box.Select(box.Text.Length - 11, 11);
        Assert.Equal("Final stop.", box.SelectedText);
        Invoke(window, "展开阅读");
        Assert.Contains("收起阅读", Buttons(window));
        Assert.Equal("Final stop.", box.SelectedText);
        Invoke(window, "译文");
        Assert.Equal(0, box.SelectionLength);
        Show(card, "next");
        Assert.Equal("next", Source(window).Text);
        Assert.DoesNotContain("收起阅读", Buttons(window));
        card.ShowNotice("提示");
        Flush(window);
        Assert.False(box.IsVisible);
        Assert.Empty(box.Text);
    });

    [Fact]
    public void PairedViewUsesActualParagraphsAndPreservesReadingPosition() => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        var translated = string.Join("\n\n", Enumerable.Range(1, 35).Select(i => "译文段落 " + i));
        var original = string.Join("\r\n", Enumerable.Range(1, 35).Select(i => "Original paragraph " + i));
        var result = new TranslationResult(original, translated, "English", "Chinese", "sample", 1, false);
        card.ShowResult(result, Selection);
        var window = VisibleWindow();
        Flush(window);
        var scroll = ReadingArea(window);
        scroll.ScrollToVerticalOffset(scroll.ScrollableHeight / 2);
        Flush(window);
        var paragraph = Find<TextBlock>(scroll).Last(t => t.IsVisible && t.TranslatePoint(default, scroll).Y <= 0);
        Invoke(window, "对照");
        var block = Find<TextBlock>(scroll).Single(t => t.Text == paragraph.Text);
        Assert.InRange(block.TranslatePoint(default, scroll).Y, -66, 2);
        Assert.Contains(Find<TextBlock>(scroll), t => t.Text == "Original paragraph 35");
        Assert.True(scroll.ScrollableHeight > 0);
        card.ShowResult(result with { RequestText = "One paragraph" }, Selection);
        Flush(window);
        Assert.DoesNotContain("对照", Buttons(window));
        Assert.Equal(0, scroll.VerticalOffset);
        Invoke(window, "原文");
        Assert.Equal("One paragraph", Source(window).Text);
    });

    [Fact]
    public void LoadingAndHideCannotExposePreviousSelectionOrKeepExpandedState() => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        var window = Show(card, LongText);
        var box = Source(window);
        Invoke(window, "展开阅读");
        card.ShowLoading("new preview", Selection);
        Flush(window);
        Assert.Equal("new preview", box.Text);
        Assert.DoesNotContain("收起阅读", Buttons(window));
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
        Assert.Contains("展开阅读", Buttons(window));
        card.ShowResult(new TranslationResult(LongText, LongText, "auto", "Chinese", "sample", 21, false),
            edge, "英语 → 中文(简体)");
        Flush(window);
        Assert.InRange(window.ActualHeight, 100, work.Height * 0.6 + 1);
        Invoke(window, "展开阅读");
        Assert.InRange(window.ActualHeight, 100, work.Height * 0.78 + 1);
        Assert.True(card.OwnsWindow(new System.Windows.Interop.WindowInteropHelper(window).Handle.ToInt64()));
        Assert.False(card.OwnsWindow(0));
        Assert.Contains("复制", Buttons(window));
        Assert.DoesNotContain("替换原文", Buttons(window));
        Assert.DoesNotContain("插入译文", Buttons(window));
        var origin = Assert.IsType<ScreenPoint>(card.VisibleResultOrigin);
        Assert.True(origin.X + window.ActualWidth * work.ScaleX <= work.WorkPhysical.X + work.WorkPhysical.Width + 2);
        Assert.True(origin.Y + window.ActualHeight * work.ScaleY <= work.WorkPhysical.Y + work.WorkPhysical.Height + 2);
    });

    [Fact]
    public void HeaderActionsAndRetryBelongToTheCurrentResultOnly() => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        string? target = null;
        var saved = 0;
        var retries = 0;
        card.TargetLanguageRequested += code => target = code;
        card.SaveRequested += () => saved++;
        card.RetryRequested += () => retries++;
        card.CopyRequested += card.ShowCopied;
        var window = Show(card, "first");
        Invoke(window, "复制");
        Assert.Contains("已复制", Buttons(window));
        Invoke(window, "保存");
        Assert.Equal(1, saved);
        Invoke(window, "切换目标语言");
        var menu = PresentationSource.CurrentSources.Cast<PresentationSource>()
            .Where(s => s.CheckAccess() && s.RootVisual is not null && s.RootVisual != window)
            .SelectMany(s => Find<Button>(s.RootVisual));
        Assert.Contains(menu, b => b.IsVisible && AutomationProperties.GetName(b) == "简体中文");
        var japanese = Assert.Single(menu, b => b.IsVisible && AutomationProperties.GetName(b) == "日语");
        var center = japanese.PointToScreen(new Point(japanese.ActualWidth / 2, japanese.ActualHeight / 2));
        Assert.True(card.ContainsPhysical(new((int)center.X, (int)center.Y)));
        ((IInvokeProvider)new ButtonAutomationPeer(japanese)).Invoke();
        Flush(window);
        Assert.Equal("ja", target);
        var failure = new TranslationResult("first", "", "auto", "Japanese", "sample", 10, false)
            { Error = TranslationError.Network("连接失败") };
        card.ShowResult(failure, Selection with { Text = "first" });
        Flush(window);
        Assert.DoesNotContain(Buttons(window), n => n is "已复制" or "复制" or "保存" or "切换目标语言");
        Invoke(window, "重试");
        Assert.Equal(1, retries);
        Show(card, "second");
        Assert.DoesNotContain("重试", Buttons(window));
        Assert.Contains("复制", Buttons(window));
    });

    [Fact]
    public void ChangingTargetWhileLoadingKeepsOnlyActionsForTheCurrentRequest() => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        var targets = new List<string>();
        var selection = Selection with { Text = "hello" };
        card.TargetLanguageRequested += targets.Add;
        foreach (var next in new[] { "日语", "英语" })
        {
            card.ShowLoading(selection.Text, selection);
            var window = VisibleWindow();
            Flush(window);
            Assert.DoesNotContain(Buttons(window), name => name is "复制" or "保存" or "插入译文" or "替换原文" or "重试");
            Invoke(window, "切换目标语言");
            var item = Assert.Single(PresentationSource.CurrentSources.Cast<PresentationSource>()
                .Where(s => s.CheckAccess() && s.RootVisual is not null && s.RootVisual != window)
                .SelectMany(s => Find<Button>(s.RootVisual)), b => b.IsVisible && AutomationProperties.GetName(b) == next);
            ((IInvokeProvider)new ButtonAutomationPeer(item)).Invoke();
            Flush(window);
        }
        Assert.Equal(["ja", "en"], targets);
    });

    [Fact]
    public void RetryIsLimitedToTransientFailuresWithUsableInput() => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        card.RetryRequested += () => Assert.Fail("显示错误不应发起请求");
        var selection = Selection with { Text = "hello" };
        var result = new TranslationResult("hello", "", "English", "Chinese", "sample", 1, false);
        foreach (var code in Enum.GetValues<TranslationErrorCode>())
        {
            card.ShowResult(result with { Error = new TranslationError(code, "诊断信息") }, selection);
            var window = VisibleWindow();
            Flush(window);
            var retry = code is TranslationErrorCode.Network or TranslationErrorCode.ServerError or TranslationErrorCode.RateLimited;
            Assert.Equal(retry, Buttons(window).Contains("重试"));
            if (code == TranslationErrorCode.GatewayResultUnavailable)
                Assert.Contains(Find<TextBlock>(window), t => t.IsVisible && t.Text.Contains("再次消耗额度"));
        }
        card.ShowResult(result with { Error = TranslationError.Network("断开") }, Selection);
        Flush(VisibleWindow());
        Assert.DoesNotContain("重试", Buttons(VisibleWindow()));
    });

    [Fact]
    public void HeaderShortensAutoDetectionAndKeepsTheFullTargetLanguage() => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        var result = new TranslationResult("Hello", "你好", "auto", "Chinese", "sample", 10, false);
        card.ShowResult(result, Selection, "自动检测 → 中文(简体)");
        var window = VisibleWindow();
        Flush(window);
        var labels = Find<TextBlock>(window).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
        Assert.Contains("自动", labels);
        Assert.Contains("简体中文", labels);
        Assert.DoesNotContain("自动检测", labels);
        var button = Assert.Single(Find<Button>(window), b => AutomationProperties.GetName(b) == "切换目标语言");
        Assert.Equal("切换目标语言 · 自动检测 → 简体中文", button.ToolTip);
        Show(card, "a short sample");
        Assert.Contains(Find<TextBlock>(window), t => t.IsVisible && t.Text == "英语");
    });

    [Fact]
    public void LanguageButtonAcceptsDictionaryCodeOrApiName() => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        foreach (var target in new[] { "zh", "Chinese" })
        {
            var result = new TranslationResult("bank", "银行", "en", target, "sample", 1, false);
            card.ShowResult(result, Selection);
            var window = VisibleWindow();
            Flush(window);
            Assert.Contains(Find<TextBlock>(window), t => t.IsVisible && t.Text == "简体中文");
            Assert.DoesNotContain(Find<TextBlock>(window), t => t.IsVisible && t.Text == "zh");
        }
    });

    [Fact]
    public void HeaderSpeakersFollowTheirOwnLanguageAndReadBothSidesWithSourceCollapsed() => RunInSta(() =>
    {
        var spoken = new List<(string Text, string? Language)>();
        var voice = new WindowsReadAloud(() => false, _ => { }, (text, language, _) =>
        {
            spoken.Add((text, language));
            return Task.FromResult(true);
        });
        using var card = new ResultCardWindow(voice);
        card.TargetLanguageRequested += _ => Assert.Fail("朗读不应触发重新翻译");
        var result = new TranslationResult("先听一遍。", "Listen once.", "Chinese", "English", "sample", 10, false);
        card.ShowResult(result, Selection, "中文(简体) → 英语");
        var window = VisibleWindow();
        Flush(window);
        Assert.Empty(spoken);
        var speakers = Find<ReadAloudButton>(window).Where(b => b.IsVisible).ToArray();
        Assert.Equal(["朗读原文", "朗读译文"], speakers.Select(AutomationProperties.GetName));
        var labels = new[] { "简体中文", "英语" };
        for (var i = 0; i < speakers.Length; i++)
        {
            var label = Find<TextBlock>(window).Single(t => t.Text == labels[i]);
            var speaker = speakers[i];
            Assert.False(speaker.Focusable);
            Assert.InRange(speaker.TranslatePoint(default, label).X - label.ActualWidth, -0.5, 3);
            Assert.Same(speaker, HitButton(window, speaker));
        }
        var target = Find<TextBlock>(window).Single(t => t.Text == "英语");
        var direction = HitButton(window, target);
        Assert.Equal("切换目标语言", AutomationProperties.GetName(direction));
        var arrow = Assert.Single(Find<System.Windows.Shapes.Path>(VisualTreeHelper.GetParent(target)),
            path => path.IsVisible && path.TranslatePoint(default, speakers[1]).X >= speakers[1].ActualWidth);
        Assert.Same(direction, HitButton(window, arrow));
        Invoke(window, "朗读原文");
        Invoke(window, "朗读译文");
        Assert.Equal([(result.RequestText, null), (result.TranslatedText, "English")], spoken);
        Assert.False(Source(window).IsVisible);
        Invoke(window, "展开原文");
        Assert.All(speakers, speaker => Assert.True(speaker.IsVisible));
        Invoke(window, "收起原文");
        Show(card, "the next sentence");
        Invoke(window, "朗读原文");
        Invoke(window, "朗读译文");
        Assert.Equal(("the next sentence", null), spoken[2]);
        Assert.Equal(("译文", "Chinese"), spoken[3]);
    });

    [Fact]
    public void SelectingOriginalTextDoesNotHideOrStopTheTranslationSpeaker() => RunInSta(() =>
    {
        var playing = new TaskCompletionSource<bool>();
        var voice = new WindowsReadAloud(() => false, _ => { }, (_, _, token) =>
        {
            token.Register(() => playing.TrySetResult(true));
            return playing.Task;
        });
        using var card = new ResultCardWindow(voice);
        var window = Show(card, "a short sample");
        Invoke(window, "展开原文");
        Invoke(window, "朗读译文");
        var speaker = Assert.Single(Find<ReadAloudButton>(window), b => voice.IsPlaying(b));
        Source(window).Select(2, 5);
        Flush(window);
        Assert.True(voice.IsPlaying(speaker));
        Assert.Same(speaker, HitButton(window, speaker));
        var copy = Assert.Single(Find<Button>(window), b => b.IsVisible && AutomationProperties.GetName(b) == "复制选中");
        Assert.Same(copy, HitButton(window, copy));
        Assert.True(copy.TranslatePoint(default, speaker).X >= speaker.ActualWidth);
        Invoke(window, "收起原文");
        Assert.True(voice.IsPlaying(speaker));
        Invoke(window, "停止朗读");
        Assert.True(playing.Task.IsCompleted);
    });

    [Fact]
    public void ParagraphSpeakersSwitchWithoutOverlapAndKeepPlaybackAcrossViews() => RunInSta(() =>
    {
        var spoken = new List<string>();
        var stopped = 0;
        var voice = new WindowsReadAloud(() => false, _ => { }, (text, _, token) =>
        {
            spoken.Add(text);
            var playing = new TaskCompletionSource<bool>();
            token.Register(() => { stopped++; playing.TrySetResult(true); });
            return playing.Task;
        });
        using var card = new ResultCardWindow(voice);
        var translated = "改代码前，先用一个小例子复现问题。翻译还没完成时，试着在两个输入框之间切换，观察选区和光标的变化。\n\n下一段。";
        var source = LongText + "\n\nNext.";
        var result = new TranslationResult(source, translated, "English", "Chinese", "sample", 10, false)
            { Notice = "本次使用自己的 Key" };
        card.ShowResult(result, Selection);
        var window = VisibleWindow();
        Flush(window);
        Assert.Contains(Find<TextBlock>(window), t => t.IsVisible && t.Text == result.Notice);
        Assert.Empty(spoken);
        Invoke(window, "朗读原文");
        foreach (var action in new[] { "对照", "展开阅读", "译文", "原文" })
        {
            Invoke(window, action);
            Assert.Single(Buttons(window), n => n == "停止朗读");
            Assert.Contains("朗读译文", Buttons(window));
            Assert.Equal(0, stopped);
        }
        Assert.Equal([source], spoken);
        Assert.Contains("复制译文", Buttons(window));
        Assert.Equal(source, Source(window).Text);
        Invoke(window, "朗读译文");
        Assert.Equal([source, translated], spoken);
        Assert.Equal(1, stopped);
        Invoke(window, "对照");
        Assert.Contains("朗读原文", Buttons(window));
        Assert.Single(Buttons(window), n => n == "停止朗读");
        Invoke(window, "停止朗读");
        Assert.Equal(2, stopped);
        Invoke(window, "朗读译文");
        card.ShowLoading(source, Selection);
        Flush(window);
        Assert.Equal(3, stopped);
        Assert.DoesNotContain(Find<ReadAloudButton>(window), b => b.IsVisible);
        Show(card, "next");
        Invoke(window, "朗读译文");
        card.Hide();
        Assert.Equal(4, stopped);
        Assert.Equal([source, translated, translated, "译文"], spoken);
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
        var actions = Find<Button>(window).Where(b => AutomationProperties.GetName(b) is "插入译文" or "替换原文").ToArray();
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
    [InlineData(WriteBackOutcome.Replaced)]
    [InlineData(WriteBackOutcome.Inserted)]
    public void SuccessfulWriteStaysHiddenUntilAnotherResult(WriteBackOutcome outcome) => RunInSta(() =>
    {
        using var card = new ResultCardWindow();
        var window = Show(card, "Earth");
        card.Hide();
        card.CompleteWriteBack(outcome, new TranslationResult("Earth", "地球", "en", "zh", "sample", 1, false),
            Selection, "英语 → 中文");
        Flush(window);
        Assert.False(window.IsVisible);
        Assert.Empty(Source(window).Text);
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
        card.CompleteWriteBack(WriteBackOutcome.AbortedValidation, result, source, "英语 → 中文");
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

    private static ScrollViewer ReadingArea(Window window) =>
        Assert.Single(Find<ScrollViewer>(window), viewer => AutomationProperties.GetName(viewer) == "阅读区");

    private static TextBox Source(Window window) =>
        Assert.Single(Find<TextBox>(window), box => AutomationProperties.GetName(box) == "原文");

    private static IEnumerable<string> Buttons(Window window) =>
        Find<Button>(window).Where(b => b.IsVisible).Select(b => AutomationProperties.GetName(b));

    private static Button HitButton(Window window, FrameworkElement element)
    {
        var center = element.TranslatePoint(new Point(element.ActualWidth / 2, element.ActualHeight / 2), window);
        var hit = (DependencyObject)window.InputHitTest(center);
        while (hit is not Button && hit is not null) hit = VisualTreeHelper.GetParent(hit);
        return Assert.IsAssignableFrom<Button>(hit);
    }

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
