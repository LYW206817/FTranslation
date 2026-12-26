using System.Windows;
using FastTranslation.Core;
using Xunit;

namespace FastTranslation.Platform.Windows.Tests;

public sealed class PdfOptionSelectionTests
{
    private const string A = "12. A) Reuse the existing service.";
    private const string B = "B) Build a separate test environment.";
    private const string C = "C) Create a new service.";
    private const string D = "D) Postpone the change.";
    private const string Merged = A + " " + C + "\r\n " + B + " " + D;
    private const string All = A + "\r\n" + B + "\r\n" + C + "\r\n" + D;
    private const string Extra = "13.\r\n14.\r\nA) Table 4.\r\nB) Section 5.";
    private const string Split = A + "\r\n" + B + "\r\n" + Extra + "\r\n" + C + "\r\n" + D;
    private static readonly ScreenPoint Start = new(98, 207);
    private static readonly ScreenPoint Left = new(353, 229);
    private static readonly ScreenPoint Right = new(640, 229);
    private static readonly Rect Bounds = new(0, 0, 800, 1040);
    private static readonly PdfTextBlock First = new(A, new Rect(100, 200, 240, 14));
    private static readonly PdfTextBlock Second = new(B, new Rect(120, 222, 230, 14));
    private static readonly PdfTextBlock Third = new(C, new Rect(430, 200, 214, 14));
    private static readonly PdfTextBlock Fourth = new(D, new Rect(430, 222, 205, 14));

    private static PdfPageLayout Chrome() => new(Bounds, [new(Merged, new Rect(100, 200, 544, 36))])
    {
        InlineChoices = [new(First, Second, Third, Fourth, Merged)],
    };

    private static PdfPageLayout Edge() => new(Bounds,
    [
        First, Second, new("13.", new Rect(100, 244, 15, 14)), new("14.", new Rect(100, 288, 15, 14)),
        new("A) Table 4.", new Rect(120, 244, 150, 14)), new("B) Section 5.", new Rect(120, 266, 150, 14)),
        Third, Fourth,
    ]);

    [Fact]
    public void Chrome_TwoRowsUseOnlyTheDraggedColumnInEitherDirection()
    {
        var raw = A + " " + C + "\r\n " + B[..20];
        Assert.Equal(A + "\r\n" + B, PdfSelectionText.Prepare(raw, [Chrome()], new(Start, Left)));
        Assert.Equal(A + "\r\n" + B, PdfSelectionText.Prepare(Merged[12..^D.Length], [Chrome()], new(Left, Start)));
        Assert.Equal(C + "\r\n" + D, PdfSelectionText.Prepare(Merged[A.Length..], [Chrome()], new(new(429, 207), Right)));
    }

    [Fact]
    public void Chrome_WholeGridRecoversMissingFirstCellAndUsesOptionOrder()
    {
        Assert.Equal(All, PdfSelectionText.Prepare(Merged, [Chrome()], new(Start, Right)));
        Assert.Equal(All, PdfSelectionText.Prepare(Merged[(A.Length + 1)..], [Chrome()], new(Right, Start)));
    }

    [Fact]
    public void Edge_ExcludeInterleavedNextQuestionOnlyForCompleteGrid()
    {
        Assert.Equal(All, PdfSelectionText.Prepare(Split, [Edge()], new(Start, Right)));
        Assert.Equal(All, PdfSelectionText.Prepare(Split[1..], [Edge()], new(Right, Start)));
        Assert.Equal(All, PdfSelectionText.Prepare(Split, [Edge()], new(new(68, 228), new(660, 252))));
    }

    [Fact]
    public void Edge_NumberInSeparateBlockIsMatchedByRowRatherThanNodeOrder()
    {
        var page = Edge() with
        {
            Blocks =
            [
                new("12.", new Rect(100, 200, 16, 14)), new("13.", new Rect(100, 244, 16, 14)),
                new(A[4..], new Rect(120, 200, 220, 14)), Second,
                new("C) Prior C.", new Rect(430, 156, 190, 14)), new("D) Prior D.", new Rect(430, 178, 190, 14)),
                Third, Fourth,
            ],
        };
        var raw = string.Join("\r\n", page.Blocks.Select(block => block.Text));
        Assert.Equal(All, PdfSelectionText.Prepare(raw, [page], new(Start, Right)));
        var left = string.Join("\r\n", page.Blocks.Take(4).Select(block => block.Text));
        Assert.Equal(A + "\r\n" + B, PdfSelectionText.Prepare(left, [page], new(Start, Left)));
    }

    [Fact]
    public void ReverseDragAtCellBoundaryRepairsOneClippedNumberButNotAPartialWord()
    {
        var full = A + "\r\n" + B;
        Assert.Equal(full, PdfSelectionText.Prepare(full[1..], [Edge()], new(Left, Start)));
        Assert.Equal(full[8..], PdfSelectionText.Prepare(full[8..], [Edge()], new(Left, Start)));
        Assert.Equal(full[1..], PdfSelectionText.Prepare(full[1..], [Edge()], new(Left, new(170, 207))));
        Assert.Equal(All, PdfSelectionText.Prepare(Merged[(A.Length + 1)..^1], [Chrome()], new(Right, Start)));
    }

    [Fact]
    public void DoNotExpandPartialSelectionOrUnverifiedContents()
    {
        var clipped = Merged[(A.Length + 1)..];
        Assert.Equal(clipped, PdfSelectionText.Prepare(clipped, [Chrome()]));
        Assert.Equal(clipped, PdfSelectionText.Prepare(clipped, [Chrome()], new(Right, new(175, 207))));
        Assert.Equal(clipped, PdfSelectionText.Prepare(clipped, [Chrome()], new(new(580, 229), Start)));
        Assert.Equal(clipped, PdfSelectionText.Prepare(clipped, [Chrome()], new(new(640, 500), new(98, 478))));
        Assert.Equal(clipped, PdfSelectionText.Prepare(clipped, [Chrome(), Chrome()], new(Right, Start)));
        Assert.Equal(Split, PdfSelectionText.Prepare(Split, [Edge()], new(Start, new(638, 277))));
        var other = Split.Replace("Table 4.", "Table 6.", StringComparison.Ordinal);
        Assert.Equal(other, PdfSelectionText.Prepare(other, [Edge()], new(Start, Right)));
        Assert.Equal(Merged, PdfSelectionText.Prepare(Merged, [Chrome() with { InlineChoices = [] }], new(Start, Right)));
    }

    [Fact]
    public void InlineLayoutNeedsSeparateMeasuredRangesForAllFourLabels()
    {
        var text = "Which option?\r\n" + Merged;
        var sample = PdfSelectionText.Compact(Merged[A.Length..]);
        var cells = new[] { First, Second, Third, Fourth }.ToDictionary(c => c.Text, c => c.Bounds);
        var grids = PdfOptionSelection.InlineGrids(text, sample, label => cells[label]).ToArray();
        Assert.Single(grids);
        Assert.Equal(All, PdfSelectionText.Prepare(Merged[A.Length..],
            [Chrome() with { InlineChoices = grids }], new(Right, Start)));
        Assert.Empty(PdfOptionSelection.InlineGrids(text, sample, label => label == B ? null : cells[label]));
    }

    [Theory]
    [InlineData("2026", 243)]
    [InlineData("4.2%", 243)]
    [InlineData("This paragraph must remain.", 263)]
    [InlineData("13.", 222)]
    public void MixedInBodyOrTableCellIsNotDiscardedEvenIfCopiedInNodeOrder(string extra, int y)
    {
        var page = Edge() with { Blocks = [First, Second, new(extra, new Rect(365, y, 42, 14)), Third, Fourth] };
        var raw = string.Join("\r\n", page.Blocks.Select(b => b.Text));
        Assert.Equal(raw, PdfSelectionText.Prepare(raw, [page], new(Start, Right)));
    }
}
