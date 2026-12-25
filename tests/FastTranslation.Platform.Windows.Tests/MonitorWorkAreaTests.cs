using FastTranslation.Core;
using FastTranslation.Platform.Windows;
using Xunit;

namespace FastTranslation.Platform.Windows.Tests;

public sealed class MonitorWorkAreaTests
{
    [Fact]
    public void Placement_converts_a_negative_origin_work_area_to_dip()
    {
        // 副屏在主屏左侧时物理原点为负；换算成 DIP 后必须保留负号，不能夹到 0。
        var placement = new MonitorWorkArea.Placement(new ScreenRect(-1920, 0, 1920, 1040), 1.25, 1.25);

        Assert.Equal(-1536, placement.Left);
        Assert.Equal(0, placement.Top);
        Assert.Equal(1536, placement.Width);
        Assert.Equal(832, placement.Height);
        Assert.Equal(0, placement.Right);
        Assert.Equal(832, placement.Bottom);
    }

    [Fact]
    public void Placement_keeps_separate_horizontal_and_vertical_scales()
    {
        var placement = new MonitorWorkArea.Placement(new ScreenRect(0, 0, 1920, 1080), 1.0, 1.5);

        Assert.Equal(1920, placement.Width);
        Assert.Equal(720, placement.Height);
    }

    [Theory]
    [InlineData(0, 0, 2520, 1596, 1.75, 105, 45, 2310, 1505)]
    [InlineData(2520, 0, 1920, 1032, 1.0, 2820, 86, 1320, 860)]
    [InlineData(-1920, 40, 1920, 1008, 1.5, -1902, 58, 1884, 972)]
    [InlineData(0, 0, 1920, 1000, 2.0, 0, 0, 1920, 1000)]
    [InlineData(-1366, 13, 1366, 720, 1.25, -1351, 13, 1336, 720)]
    public void Startup_uses_the_target_screen_for_both_size_and_origin(
        int x, int y, int width, int height, double scale, int left, int top, int expectedWidth, int expectedHeight)
    {
        var screen = new MonitorWorkArea.Placement(new ScreenRect(x, y, width, height), scale, scale);
        var actual = screen.CenteredBounds(new(1320, 860), new(1000, 620), 12);

        Assert.Equal(new ScreenRect(left, top, expectedWidth, expectedHeight), actual);
    }
}
