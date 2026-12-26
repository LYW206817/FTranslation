using System.Windows;
using Xunit;

namespace FastTranslation.Platform.Windows.Tests;

public sealed class PdfSelectionTextTests
{
    private const string First = "实验团队计划在第三台设备上部署计算平";
    private const string Second = "台并保留原有的 32 个任务。";
    private const string Note = "练习2 · 7 / 索引 31";
    private const string Other = "练习2 · 8 / 索引 42";

    private static PdfPageLayout Page(int number, params PdfTextBlock[] body) =>
        new(new Rect(0, 0, 600, 840),
        [
            new("实验记录 / 目录", new Rect(40, 24, 90, 10)),
            new("第二章 · 20 项", new Rect(480, 24, 80, 10)),
            .. body,
            new("实验记录 · 汇编", new Rect(40, 810, 90, 10)),
            new(number.ToString(System.Globalization.CultureInfo.InvariantCulture), new Rect(550, 810, 12, 10)),
        ]);

    private static PdfTextBlock Body(string text) => new(text, new Rect(60, 300, 400, 28));
    private static PdfTextBlock Margin(string text, int y) => new(text, new Rect(490, y, 72, 10));

    private const string Question = "57. 请说明对象存储的用途。";
    private const string Answer = "参考答案 适合存储多媒体、文档和备份。";
    private const string ShortNote = "练习2 · 7";
    private const string NextNote = "练习2 · 8";

    [Fact]
    public void ReverseTitleUsesVerifiedFullRowAndAccountsForBrowserZoom()
    {
        var page = Page(1, new PdfTextBlock("目录分布式存储与服务按需付费", new Rect(40, 90, 500, 230))
        {
            SelectedStart = new("分布式存储与服务", new Rect(60, 292, 100, 16), 0)
        });
        const string clipped = "布式存储与服务";
        var reverse = new PdfDrag(new(146, 330), new(36, 330));
        Assert.Equal("分" + clipped, PdfSelectionText.Prepare(clipped, [page], reverse));
        Assert.Equal(clipped, PdfSelectionText.Prepare(clipped, [page], new(reverse.End, reverse.Start)));
        Assert.Equal(clipped, PdfSelectionText.Prepare(clipped, [page], new(reverse.Start, new(48, 330))));
        Assert.Equal(clipped, PdfSelectionText.Prepare(clipped, [page], new(new(121, 330), reverse.End)));
        Assert.Equal(clipped, PdfSelectionText.Prepare(clipped, [page, page], reverse));
        Assert.Equal(clipped[1..], PdfSelectionText.Prepare(clipped[1..], [page], reverse));
        Assert.Equal(clipped, PdfSelectionText.Prepare(clipped, [page]));
    }

    [Fact]
    public void ReverseClippedQuestionNumberNeedsSameRowAndFullFollowingBody()
    {
        var page = Page(3, new PdfTextBlock("5.", new Rect(40, 100, 12, 16))
        {
            SelectedStart = new("5.", new Rect(40, 100, 12, 16), -1000)
        }, new(First + Second, new Rect(60, 100, 430, 34)));
        var raw = ". \r\n" + First + "\r\n" + Second;
        var reverse = new PdfDrag(new(422, 126), new(40, 108));
        Assert.Equal("5. \r\n" + First + Second, PdfSelectionText.Prepare(raw, [page], reverse));
        Assert.StartsWith(".", PdfSelectionText.Prepare(raw[..^3], [page], reverse));
        Assert.StartsWith(".", PdfSelectionText.Prepare(raw, [page], new(reverse.Start, new(49, 108))));
        Assert.Equal(".\n5\n48", PdfSelectionText.Prepare(".\n5\n48", [page], reverse));
    }

    [Fact]
    public void ReverseClippedChoiceNeedsFullOptionGroup()
    {
        const string options = "A. Train\nB. Bike\nC. Taxi\nD. Bus";
        var page = Page(8, new PdfTextBlock(options.Replace('\n', ' '), new Rect(50, 320, 80, 80))
        {
            SelectedStart = new("A. Train", new Rect(50, 320, 80, 16), -1000)
        });
        var reverse = new PdfDrag(new(130, 395), new(50, 328));
        Assert.Equal(options, PdfSelectionText.Prepare(options[1..], [page], reverse));
        Assert.Equal(options[1..18], PdfSelectionText.Prepare(options[1..18], [page], reverse));
    }

    [Fact]
    public void CapitalAtStartOfWrappedTailRequiresVerifiedBreakAndExactText()
    {
        const string tail = "Nimbus。该服务按作业数量计算，每组支持 20 个节点。";
        var page = Page(4, new PdfTextBlock("另一个例子是" + tail, new Rect(40, 700, 520, 36))
        {
            SelectedStart = new(tail, new Rect(40, 700, 520, 36), -1000, IsBlockTail: true)
        });
        const string boundary = "\n实验记录 · 汇编 4\n实验记录 / 目录 第二章 · 20 项";
        const string body = "\n计算资源（续）\n58. 数据管理";
        var raw = tail[1..] + boundary + body;
        var drag = new PdfDrag(new(260, 980), new(91, 728));
        Assert.Equal(tail + body, PdfSelectionText.Prepare(raw, [page, Page(5)], drag));
        Assert.Equal(raw, PdfSelectionText.Prepare(raw, [page, Page(9)], drag));
        Assert.Equal(tail[1..] + body, PdfSelectionText.Prepare(raw, [page, Page(5)], new(drag.Start, new(280, 728))));
        Assert.Equal(tail[2..] + body, PdfSelectionText.Prepare(raw[1..], [page, Page(5)], drag));
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("\r\n")]
    public void RemovesRepeatedRightMarginNoteBetweenQuestionAndAnswer(string separator)
    {
        var page = Page(4, new(Question, new Rect(40, 300, 300, 15)), Margin(ShortNote, 300),
            new(Answer, new Rect(40, 325, 400, 20)), Margin(NextNote, 450));
        var raw = Question + separator + ShortNote + "\r\n" + Answer;
        Assert.Equal(Question + "\r\n" + Answer, PdfSelectionText.Prepare(raw, [page]));
    }

    [Fact]
    public void EmbeddedNotesAreRemovedEvenWhenTheNextLineIsNotASoftWrap()
    {
        var raw = Question + " " + ShortNote + "\r\n" + Answer;
        var page = Page(4, new(raw, new Rect(40, 300, 520, 42), true),
            new("58. 含有序号的说明。 " + NextNote, new Rect(40, 400, 520, 42), true));
        Assert.Equal(Question + "\r\n" + Answer, PdfSelectionText.Prepare(raw, [page]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoteBeforeAWrappedAnswerHasItsOwnContextAfterJoining(bool embedded)
    {
        var raw = Question + (embedded ? " " : "\r\n") + ShortNote + "\r\n" + First + "\r\n" + Second;
        var page = embedded
            ? Page(4, new(raw, new Rect(40, 300, 520, 60), true), Margin(NextNote, 450))
            : Page(4, new(Question, new Rect(40, 300, 300, 15)), Margin(ShortNote, 300),
                new(First + Second, new Rect(40, 330, 420, 30)), Margin(NextNote, 450));
        Assert.Equal(Question + "\r\n" + First + Second, PdfSelectionText.Prepare(raw, [page]));
    }

    [Theory]
    [InlineData("表头\n练习2 · 7\n4\n9–20\n2026")]
    [InlineData("2. 请保留 练习2 · 7\n参考答案 数据 16")]
    [InlineData("57. 请说明对象存储的用途。\n练习2 · 7")]
    [InlineData("练习2 · 7\n参考答案 适合存储多媒体、文档和备份。")]
    [InlineData("57. 请说明对象存储的用途。 练习2 · 7\n4 17 18 19")]
    [InlineData("57. 请说明对象存储的用途。 练习2 · 7\n完全不同的正文")]
    public void DoesNotDropSelectedAnnotationsOrNumbersWithoutTheSurroundingBody(string raw)
    {
        var page = Page(4, new(Question, new Rect(40, 300, 300, 15)), Margin(ShortNote, 300),
            new(Answer, new Rect(40, 325, 400, 20)), Margin(NextNote, 450));
        Assert.Equal(raw, PdfSelectionText.Prepare(raw, [page]));
    }

    [Fact]
    public void SingleOrNonMarginReferencesAreNotEnoughToRemoveANote()
    {
        var raw = Question + " " + ShortNote + "\n" + Answer;
        var page = Page(4, Body(Question), Margin(ShortNote, 300), Body(Answer), Body(NextNote));
        Assert.Equal(raw, PdfSelectionText.Prepare(raw, [page]));
    }

    private const string FooterTitle = "· 2026 年 6 月练习（上册）·";
    private const string LastLine = "The last 10 orders will be";
    private const string NextLine = "ready tomorrow.\r\n36. A new question.";

    private static PdfPageLayout AlternatingPage(int number, bool split)
    {
        var title = new Rect(number % 2 == 1 ? 400 : 62, 767, 140, 12);
        PdfTextBlock[] footer = split
            ? [new(FooterTitle, title), new(number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                new Rect(295, 767, 10, 12))]
            : [new(number % 2 == 1 ? $"{number} {FooterTitle}" : $"{FooterTitle} {number}",
                new Rect(number % 2 == 1 ? 295 : 62, 767, 243, 12))];
        return new(new Rect(0, 0, 600, 840),
            [new(NextLine, new Rect(60, 75, 470, 32)), new(LastLine, new Rect(60, 737, 470, 16)), .. footer]);
    }

    [Theory]
    [InlineData(false, 5, "·2026 年 6 月练习（上册）· 6")]
    [InlineData(false, 6, "7 ·2026 年 6 月练习（上册）·")]
    [InlineData(true, 5, "·2026年6月练习（上册）·\r\n5")]
    [InlineData(true, 6, "·2026年6月练习（上册）·\r\n6")]
    public void FooterWithoutHeaderUsesBothAdjacentBodyEdges(bool split, int number, string footer)
    {
        var raw = LastLine + "\r\n" + footer + "\r\n" + NextLine;
        var pages = new[] { AlternatingPage(number, split), AlternatingPage(number + 1, split) };
        Assert.Equal(LastLine + "\r\n" + NextLine, PdfSelectionText.Prepare(raw, pages));
        Assert.Equal(raw, PdfSelectionText.Prepare(raw, [pages[0], AlternatingPage(number + 3, split)]));
    }

    [Theory]
    [InlineData("Inventory 2026", "5", "ready tomorrow.")]
    [InlineData(LastLine, "5", "Columns 4 and 7")]
    [InlineData(LastLine, "55", "ready tomorrow.")]
    [InlineData("", "5", "ready tomorrow.")]
    public void NumberedLinesInsideBodyOrIsolatedFooterStayIntact(string before, string number, string after)
    {
        var raw = $"{before}\n{FooterTitle}\n{number}\n{after}";
        Assert.Equal(raw, PdfSelectionText.Prepare(raw, [AlternatingPage(5, true), AlternatingPage(6, true)]));
    }

    [Fact]
    public void ReverseAcrossPagesRepairRequiresLeftMarginAndExactBodySuffix()
    {
        const string line = "to finish the order in 10 minutes.";
        var first = AlternatingPage(5, true);
        var blocks = first.Blocks.ToArray();
        blocks[1] = blocks[1] with
        {
            Text = "Other words " + line, Bounds = new Rect(43, 695, 487, 58),
            LastLineBounds = new Rect(60, 737, 470, 16),
        };
        var pages = new[] { first with { Blocks = blocks }, AlternatingPage(6, true) };
        var raw = line[1..] + "\r\n" + FooterTitle + "\r\n5\r\n" + NextLine;
        var expected = line + "\r\n" + NextLine;
        var reverse = new PdfDrag(new(330, 938), new(55, 742));
        Assert.Equal(expected, PdfSelectionText.Prepare(raw, pages, reverse));
        Assert.Equal(expected[1..], PdfSelectionText.Prepare(raw, pages, new(new(330, 938), new(83, 742))));
        Assert.Equal(expected[1..], PdfSelectionText.Prepare(raw, pages, new(new(330, 938), new(55, 720))));
        Assert.Equal(expected[1..], PdfSelectionText.Prepare(raw, pages));
        Assert.Equal(expected[1..].Replace("finish", "verify", StringComparison.Ordinal),
            PdfSelectionText.Prepare(raw.Replace("finish", "verify", StringComparison.Ordinal), pages, reverse));
        blocks[1] = blocks[1] with { LastLineBounds = null };
        Assert.Equal(expected[1..], PdfSelectionText.Prepare(raw, pages, new(new(330, 938), new(40, 742))));
    }

    [Fact]
    public void JoinsChineseWrapOnlyWithinTheSameBodyBlock()
    {
        var raw = First + "\r\n" + Second;
        Assert.Equal(First + Second, PdfSelectionText.Prepare(raw, [Page(4, Body(First + " " + Second))]));
        Assert.Equal(raw, PdfSelectionText.Prepare(raw, [Page(4, Body(First), Body(Second))]));
    }

    [Fact]
    public void Chrome_RepeatedSideReferencesInsideWrappedText()
    {
        var raw = First + " " + Note + "\r\n" + Second;
        var page = Page(4, new(raw, new Rect(48, 210, 510, 26), true),
            new("另一段说明 " + Other, new Rect(48, 320, 510, 20), true));
        Assert.Equal(First + Second, PdfSelectionText.Prepare(raw, [page]));
    }

    [Theory]
    [InlineData("实验记录 · 汇编 4\r\n实验记录 / 目录 第二章 · 20 项")]
    [InlineData("练习2 · 7 / 索引 31\r\n练习2 · 8 / 索引 42\r\n实验记录 · 汇编\r\n4\r\n实验记录 / 目录\r\n第二章 · 20 项")]
    public void RemovesOnlyVerifiedPageBoundaryAndAdjacentSideNotes(string boundary)
    {
        var pages = new[] { Page(4, Margin(Note, 300), Margin(Other, 450)), Page(5) };
        var raw = "选项 99\r\n4\r\n" + boundary + "\r\n8. 新章节 2026";
        Assert.Equal("选项 99\r\n4\r\n8. 新章节 2026", PdfSelectionText.Prepare(raw, pages));
    }

    [Theory]
    [InlineData("数据服务\r\n系统资源\r\n8\r\n1–8\r\n4\r\n91–94\r\n200.50")]
    [InlineData("版本 2.5\r\n4\r\n2026 年 12 月 26 日\r\n第 2 页\r\n8. 正文")]
    [InlineData("实验记录 · 汇编\r\n4\r\n其他正文\r\n第二章 · 20 项")]
    [InlineData("参考 1 / 2\r\n3.14\r\n8.2%\r\nCPU-\r\n32")]
    [InlineData("练习2 · 7 / 索引 31\r\n练习2 · 8 / 索引 42")]
    [InlineData("实验记录 · 汇编 4\r\n实验记录 / 目录 第二章 · 20 项")]
    public void KeepsTablesNumbersAndUncertainOrExplicitlySelectedLabels(string raw)
    {
        Assert.Equal(raw, PdfSelectionText.Prepare(raw, [Page(4, Margin(Note, 300), Margin(Other, 450)), Page(5)]));
    }

    [Fact]
    public void NoPageEvidenceOrNonConsecutivePages_PreserveAllDigits()
    {
        const string raw = "产品 77\n实验记录 · 汇编 4\n实验记录 / 目录 第二章 · 20 项\n数量 6";
        Assert.Equal(raw, PdfSelectionText.Prepare(raw, []));
        Assert.Equal(raw, PdfSelectionText.Prepare(raw, [Page(4), Page(6)]));
    }

    [Fact]
    public void TwoTableValuesCannotBeConcatenatedIntoOnePageNumber()
    {
        const string raw = "数据表\n实验记录 · 汇编\n1\n4\n实验记录 / 目录 第二章 · 20 项\n数据 2026";
        Assert.Equal(raw, PdfSelectionText.Prepare(raw, [Page(14), Page(15)]));
    }

    [Fact]
    public void LastCellBeforeThePageBreakCanCoincideWithAShortReference()
    {
        const string lastRow = "数据表 101\n4\n1–8\n练习2 · 7";
        const string raw = lastRow + "\n实验记录 · 汇编 4\n实验记录 / 目录 第二章 · 20 项\n下一表 12";
        var page = Page(4, Margin(ShortNote, 300), Margin(NextNote, 460), Body(lastRow));
        Assert.Equal(lastRow + "\n下一表 12", PdfSelectionText.Prepare(raw, [page, Page(5)]));
    }

    [Fact]
    public void RepeatedReferencesElsewhereCannotDeleteBodyText()
    {
        var raw = First + " " + Note + "\r\n" + Second;
        var page = Page(4, Body(raw), Margin(Note, 300), Margin(Other, 400));
        Assert.Equal(raw, PdfSelectionText.Prepare(raw, [page]));
    }

    [Fact]
    public void AnnotationShapedBodyTextWithoutMarginEvidenceIsNotDeleted()
    {
        var raw = First + " " + Note + "\r\n" + Second;
        Assert.Equal(raw, PdfSelectionText.Prepare(raw, [Page(4, Body(raw), Body(Other))]));
        Assert.Equal(raw, PdfSelectionText.Prepare(raw, [Page(4, Margin(Note, 300))]));
    }
}
