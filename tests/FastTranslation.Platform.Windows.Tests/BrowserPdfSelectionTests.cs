using Xunit;

namespace FastTranslation.Platform.Windows.Tests;

public sealed class BrowserPdfSelectionTests
{
    [Fact]
    public void ReaderPageNumberKeepsBothSidesOfTheBreakWhenZoomShiftsTheReportedBounds()
    {
        var pages = Enumerable.Range(17, 6).Select(i =>
            ($"第 {i} 页", new System.Windows.Rect(230, -500 + (i - 21) * 1136, 794, 1123))).ToArray();
        Assert.Equal([1, 2, 3], BrowserPdfLayout.NearbyIndexes(pages, new(823, 685), 19));
        Assert.Equal([1, 2, 3], BrowserPdfLayout.NearbyIndexes(pages, new(331, 340), 19));
        Assert.Equal([3, 4, 5], BrowserPdfLayout.NearbyIndexes(pages, new(331, 340), null));
    }

    [Fact]
    public void ReaderCurrentPageIsMatchedByLabelNotByTheOrderOfLoadedPages()
    {
        var pages = new[] { ("Page 9", new System.Windows.Rect(25, -800, 600, 800)),
            ("Page 10", new System.Windows.Rect(25, 0, 600, 800)),
            ("Page 11", new System.Windows.Rect(25, 800, 600, 800)) };
        Assert.Equal([0, 1], BrowserPdfLayout.NearbyIndexes(pages, new(286, 772), 9));
        Assert.Equal([0, 1, 2], BrowserPdfLayout.NearbyIndexes(pages, new(286, 772), 50));
    }

    // Chromium 内置 PDF 的正文 Document 在 RootWebArea 内层。Edge 的正文名称可能完全不含 PDF。
    [Theory]
    [InlineData("Chrome", "", "包含 3 页内容的 PDF 文档", "", true)]
    [InlineData("Chrome", "", "PDF document containing 2 pages", "", true)]
    [InlineData("Chrome", "", "这是 2 页未标记的文档，阅读体验可能不是最佳", "PDF Document", true)]
    [InlineData("Chrome", "RootWebArea", "PDF Document", "", false)]
    [InlineData("Chrome", "RootWebArea", "Example.pdf", "PDF Document", false)]
    [InlineData("Chrome", "", "普通文档", "如何编辑 PDF", false)]
    [InlineData("Chrome", "", "", "", false)]
    [InlineData("WPF", "", "PDF 文档", "PDF Document", false)]
    public void OnlyEmbeddedPdfBodyRequiresNativeCopy(
        string framework, string automationId, string name, string parentWebArea, bool expected)
    {
        Assert.Equal(expected, UiaSelectionReader.IsBrowserPdfDocument(framework, automationId, name, parentWebArea));
    }
}
