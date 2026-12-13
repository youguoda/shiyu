namespace Shiyu.Core.Tests;

public sealed class MonitorLayoutTests
{
    private static readonly ScreenRect Left = new(-1920, -180, 0, 900);
    private static readonly ScreenRect Work = new(-1860, -152, 0, 860);

    [Theory]
    [InlineData(1, 930, 1012)]
    [InlineData(1.5, 620, 674)]
    [InlineData(2, 465, 506)]
    public void Limits_are_in_target_screen_dips_and_do_not_reduce_the_preference(double scale, int width, int height)
    {
        var small = new MonitorLayout(Work, scale, scale);
        Assert.Equal(((double)width, (double)height), small.BarSize(1080, 1500));
        var large = new MonitorLayout(new ScreenRect(0, 0, 3840, 2160), 1, 1);
        Assert.Equal((1080d, 1500d), large.BarSize(1080, 1500));
        Assert.Equal((320d, 320d), small.BarSize(1, 1));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    [InlineData(2)]
    public void All_four_edges_and_a_taskbar_are_respected_for_every_anchor(double scale)
    {
        var monitor = new MonitorLayout(Work, scale, scale);
        foreach (int x in new[] { -1920, -1859, -1000, -2, 8 })
        foreach (int y in new[] { -176, -151, 350, 859, 886 })
        {
            var anchor = new ScreenPoint(x, y);
            var (width, height) = monitor.BarSize(650, 800);
            var w = monitor.PixelsX(width);
            var h = monitor.PixelsY(height);
            Check(BarPlacement.Place(BarPlacement.Pointer(anchor), w, h, Work));
            Check(BadgePlacement.Place(anchor, w, h, Work));
            Check(monitor.Clamp(anchor, w, h));
            Check(ReverseInputPlacement.Dragged(anchor).PositionFor(w, h, Work));
            void Check(ScreenPoint placed)
            {
                Assert.InRange(placed.X, Work.Left, Work.Right - w);
                Assert.InRange(placed.Y, Work.Top, Work.Bottom - h);
            }
        }
    }

    [Fact]
    public void Popup_adjustments_can_go_both_ways_and_convert_only_the_delta()
    {
        var monitor = new MonitorLayout(Work, 1.5, 2);
        Assert.Equal((20d, 15d), monitor.PopupDelta(-1890, -182, 100, 100));
        Assert.Equal((-10d, -15d), monitor.PopupDelta(-135, 690, 100, 100));
        Assert.Equal((0d, 0d), monitor.PopupDelta(-500, 200, 100, 100));
        Assert.Equal((0d, 0d), monitor.PopupDelta(Work.Left, Work.Top, 2000, 2000));
    }

    [Fact]
    public void A_stacked_monitor_or_top_taskbar_must_not_receive_the_hidden_history()
    {
        var work = new ScreenRect(0, 0, 1920, 1040);
        var monitor = new MonitorLayout(work, 1.5, 1.5);
        var upper = new ScreenRect(500, -1080, 2420, 0);
        Assert.False(monitor.NeedsCompactStrip(0, 500, 900, [work, upper, Left]));
        Assert.True(monitor.NeedsCompactStrip(1, 500, 900, [work, upper, Left]));
        Assert.True(new MonitorLayout(Work, 1, 1).NeedsCompactStrip(-1750, 400, 620, [Left]));
        Assert.True(monitor.NeedsCompactStrip(400, 500, 900, []));
    }

    [Fact]
    public void A_tiny_work_area_never_inverts_the_size_limits()
    {
        var monitor = new MonitorLayout(new ScreenRect(-400, 50, 50, 620), 2, 2);
        Assert.Equal((225d, 285d), monitor.BarSize(380, 620));
        Assert.Equal(225d, monitor.FitWidth(1000));
        Assert.Equal(new ScreenPoint(-400, 50), monitor.Clamp(new ScreenPoint(1, 1), 900, 800));
    }
}
