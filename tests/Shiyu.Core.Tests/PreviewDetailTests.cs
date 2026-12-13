using Shiyu.Core;

namespace Shiyu.Core.Tests;

public class PreviewDetailTests
{
    [Theory]
    [InlineData(3840, 2160, false)]
    [InlineData(256, 16384, true)]
    [InlineData(16384, 256, true)]
    [InlineData(7000, 7000, true)]
    [InlineData(int.MaxValue, int.MaxValue, true)]
    [InlineData(0, 0, false)]
    public void The_budget_checks_area_and_each_side_without_overflow(int w, int h, bool expected)
        => Assert.Equal(expected, PreviewDetail.NeedsRegion(w, h));

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    [InlineData(2)]
    public void The_visible_source_rows_are_the_same_at_every_device_scale(double dpi)
    {
        // At 1:1 source row 7000 is half a pixel above the viewport.
        var visible = PreviewDetail.Visible(512, 16000, 20 / dpi, -7000.5 / dpi,
            512 / dpi, 16000 / dpi, 600 / dpi, 900 / dpi);
        Assert.Equal(new PixelRegion(0, 7000, 512, 901), visible);
        var tile = PreviewDetail.Expand(visible!.Value, 512, 16000);
        Assert.True(tile.Contains(visible.Value));
        Assert.True(tile.Contains(new PixelRegion(0, 7080, 512, 901)));
        Assert.False(tile.Contains(new PixelRegion(0, 9000, 512, 901)));
    }

    [Fact]
    public void Panning_to_a_horizontal_edge_never_requests_pixels_outside_the_file()
    {
        var end = PreviewDetail.Visible(24000, 800, -22000, -200, 24000, 800, 2400, 900);
        Assert.Equal(new PixelRegion(22000, 200, 2000, 600), end);
        var region = PreviewDetail.Expand(end!.Value, 24000, 800);
        Assert.Equal(24000, region.X + region.Width);
        Assert.Equal(800, region.Y + region.Height);
    }

    [Fact]
    public void Overscan_never_discards_visible_pixels_or_exceeds_the_limit()
    {
        var rect = new PixelRegion(1000, 5000, 3840, 2160);
        var tile = PreviewDetail.Expand(rect, 8000, 32000);
        Assert.True(tile.Contains(rect));
        Assert.True((long)tile.Width * tile.Height * 4 <= 32 * 1024 * 1024);
        Assert.Null(PreviewDetail.Visible(8000, 32000, 0, 0, 400, 1600, 400, 1000));
        Assert.Null(PreviewDetail.Visible(8000, 32000, 800, 0, 400, 1600, 400, 1000));
        Assert.Null(PreviewDetail.Visible(8000, 32000, 0, 0, 0, 0, 400, 1000));
    }

    [Theory]
    [InlineData(8000, 32000)]
    [InlineData(16000, 256)]
    [InlineData(32768, 32768)]
    [InlineData(1, 100000)]
    public void The_motion_image_is_bounded_even_for_extreme_aspect_ratios(int width, int height)
    {
        var (w, h) = PreviewDetail.Overview(width, height);
        Assert.InRange(w, 1, Math.Min(width, 4096));
        Assert.InRange(h, 1, Math.Min(height, 4096));
        Assert.True((long)w * h * 4 <= 8 * 1024 * 1024);
    }
}
