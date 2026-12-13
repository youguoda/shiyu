using Shiyu.Core;

namespace Shiyu.Core.Tests;

/// <summary>
/// 图片预览的弹窗跟着图片走（用户需求 2026-10-28）：装得下时框就是图，装不下时框停在上限、多出的倍数进框内。
/// </summary>
public class PreviewImageZoomTests
{
    [Fact]
    public void While_it_fits_the_box_is_the_picture_itself()
    {
        // 800×500 的图在 150% 屏上一比一是 533.33×333.33 DIP，上限 1200×700 装得下。
        var (width, height, overflow) = PreviewImageZoom.Layout(533.333, 333.333, 1.0, 1200, 700, 1.5);

        Assert.Equal(800.0 / 1.5, width, precision: 3);
        Assert.Equal(500.0 / 1.5, height, precision: 3);
        Assert.Equal(1.0, overflow, precision: 3);
    }

    [Fact]
    public void Past_the_cap_the_box_stops_and_the_rest_zooms_inside()
    {
        // 4K 截图一比一（150% 屏）是 2560×1440 DIP；上限 1190×640：框按高度停在 640。
        var (width, height, overflow) = PreviewImageZoom.Layout(2560, 1440, 1.0, 1190, 640, 1.5);

        // 宽 1137.78 DIP × 1.5 = 1706.67 px，落到整像素 1707 px = 1138 DIP。
        Assert.Equal(640.0, height, precision: 3);
        Assert.Equal(1138.0, width, precision: 3);
        Assert.Equal(2560.0 / 1138, overflow, precision: 6);
    }

    [Fact]
    public void Box_sides_land_on_whole_screen_pixels()
    {
        var (width, height, _) = PreviewImageZoom.Layout(333.3, 222.2, 1.0, 2000, 2000, 1.5);

        Assert.Equal(Math.Round(width * 1.5), width * 1.5, precision: 9);
        Assert.Equal(Math.Round(height * 1.5), height * 1.5, precision: 9);
    }

    [Fact]
    public void Zoom_is_bounded_by_a_readable_minimum_and_eight_times_fit()
    {
        // 自然尺寸 2560 宽，适应档 0.25：下限让长边 64 DIP，上限 8 × 0.25 = 2。
        Assert.Equal(64.0 / 2560, PreviewImageZoom.Clamp(0.0001, 2560, 1440, fitZoom: 0.25), precision: 9);
        Assert.Equal(2.0, PreviewImageZoom.Clamp(50, 2560, 1440, fitZoom: 0.25), precision: 9);
        Assert.Equal(0.6, PreviewImageZoom.Clamp(0.6, 2560, 1440, fitZoom: 0.25), precision: 9);
    }

    [Fact]
    public void A_picture_smaller_than_the_minimum_is_never_magnified_to_reach_it()
        => Assert.Equal(1.0, PreviewImageZoom.Clamp(0.5, 40, 40, fitZoom: 1.0), precision: 9);

    [Theory]
    [InlineData(150, 7500)]
    [InlineData(7500, 150)]
    public void Long_screenshots_can_reach_one_to_one_even_when_fit_is_below_one_eighth(int width, int height)
    {
        const double dpi = 1.5;
        var zoom = PreviewImageZoom.Clamp(1, width / dpi, height / dpi, fitZoom: 0.08);
        var box = PreviewImageZoom.Layout(width / dpi, height / dpi, zoom, 915, 590, dpi);
        Assert.Equal(1, zoom);
        Assert.Equal(7500, Math.Max(box.BoxWidth, box.BoxHeight) * box.Overflow * dpi, precision: 5);
    }

    [Theory]
    [InlineData(16384, 256, 2250, 256)]
    [InlineData(256, 16384, 256, 1200)]
    [InlineData(10000, 10000, 2250, 1200)]
    [InlineData(1600, 790, 1600, 790)]
    public void Native_regions_only_crop_the_axes_that_overflow(int w, int h, int expectedW, int expectedH)
    {
        const double dpi = 1.5;
        var box = PreviewImageZoom.Layout(w / dpi, h / dpi, 1, 1500, 800, dpi, cropToViewport: true);
        Assert.Equal(expectedW, box.BoxWidth * dpi, precision: 6);
        Assert.Equal(expectedH, box.BoxHeight * dpi, precision: 6);
        Assert.Equal(Math.Max((double)w / expectedW, (double)h / expectedH), box.Overflow, precision: 6);
    }

    [Theory]
    [InlineData(-5000.0, 600, 2.25, -750.0)]   // 拖过头：停在图片右缘贴着框右缘
    [InlineData(80.0, 600, 2.25, 0.0)]          // 往回拖过头：停在左缘
    [InlineData(-300.0, 600, 2.25, -300.0)]
    [InlineData(-10.0, 600, 1.0, 0.0)]          // 框贴着图：没得拖
    public void Panning_keeps_the_box_covered(double origin, double box, double overflow, double expected)
        => Assert.Equal(expected, PreviewImageZoom.ClampOrigin(origin, box, overflow), precision: 9);

    [Fact]
    public void A_wheel_step_is_a_quarter_in_and_a_fifth_out()
    {
        Assert.Equal(1.25, PreviewImageZoom.Step(1.0, +120), precision: 9);
        Assert.Equal(0.8, PreviewImageZoom.Step(1.0, -120), precision: 9);
    }

    [Theory]
    [InlineData(15, 8, 1.25)]
    [InlineData(-15, 8, 0.8)]
    [InlineData(1, 120, 1.25)]
    [InlineData(60, 2, 1.25)]
    [InlineData(240, 1, 1.5625)]
    [InlineData(-240, 1, 0.64)]
    [InlineData(0, 1, 1)]
    public void Wheel_distance_not_packet_count_controls_the_zoom(int delta, int packets, double expected)
    {
        var zoom = 1d;
        for (var i = 0; i < packets; i++) zoom = PreviewImageZoom.Step(zoom, delta);
        Assert.Equal(expected, zoom, precision: 9);
    }

    [Fact]
    public void Partial_reversals_cancel_and_overscroll_does_not_build_up_at_the_limit()
    {
        double Apply(double zoom, int delta) =>
            PreviewImageZoom.Clamp(PreviewImageZoom.Step(zoom, delta), 900, 300, 1);
        Assert.Equal(1, Apply(Apply(Apply(1, 35), 15), -50), precision: 9);
        var max = Apply(1, 3000);
        Assert.Equal(8, max);
        Assert.Equal(max, Apply(max, 15));
        Assert.InRange(Apply(max, -15), 7.7, 7.9);
        var min = Apply(max, -5000);
        Assert.Equal(64d / 900, min, precision: 9);
        Assert.True(Apply(min, 1) > min);
    }

    [Theory]
    [InlineData(426, 452, 64, 240, 26, -75)]   // Shrink through the minimum width.
    [InlineData(64, 240, 156, 240, 26, 46)]   // The image grows inside an unchanged window.
    [InlineData(156, 240, 256, 282, 26, 29)]
    [InlineData(21, 96, 96, 154, 58, 8.5)]    // Unpinned image without teaching text.
    [InlineData(640, 666, 800, 826, 26, 0)]
    [InlineData(640, 666, 640, 666, 26, 0)]
    public void Extra_centering_space_is_part_of_the_image_anchor(
        double oldImage, double oldWindow, double image, double window, double chrome, double expected)
    {
        var shift = PreviewImageZoom.CenteringShift(oldImage, oldWindow, image, window, chrome);
        Assert.Equal(expected, shift, precision: 6);
        Assert.Equal(-shift, PreviewImageZoom.CenteringShift(image, window, oldImage, oldWindow, chrome), precision: 6);
    }

    [Theory]
    [InlineData(800, 1000, -130, 0, 800, 870)]  // Left wall, 65% pointer.
    [InlineData(800, 1000, -70, 800, 0, 870)]   // Right wall, 35% pointer.
    [InlineData(800, 1000, -70, 800, 800, 1000)]
    [InlineData(800, 2000, -1050, 20, 30, 850)]
    [InlineData(800, 1000, -130, 50, 0, 850)]
    [InlineData(800, 1000, -200, 0, 100, 800)]
    public void A_growing_viewport_only_uses_space_reachable_around_the_fixed_pointer(
        double box, double shown, double shift, double before, double after, double expected)
        => Assert.Equal(expected, PreviewImageZoom.AnchoredExtent(box, shown, shift, before, after), precision: 6);

    [Fact]
    public void Remaining_anchor_shift_can_be_shared_between_window_motion_and_pan()
    {
        // Independent feasibility check: moving the window must keep it in
        // the work area; panning must leave no empty strip inside the window.
        var random = new Random(121313);
        for (int i = 0; i < 2000; i++)
        {
            double oldBox = random.Next(100, 2000);
            double growth = random.Next(1, 2500);
            var target = oldBox + growth;
            var shift = -random.NextDouble() * growth;
            double left = random.Next(1000), right = random.Next(1000);
            var box = PreviewImageZoom.AnchoredExtent(oldBox, target, shift, left, right);
            Assert.InRange(box, oldBox, Math.Min(target, oldBox + left + right) + 1e-9);
            var pan = PreviewImageZoom.ClampOrigin(shift, box, target / box);
            var moved = Math.Clamp(shift - pan, -left, oldBox + right - box);
            Assert.Equal(shift, moved + PreviewImageZoom.ClampOrigin(shift - moved, box, target / box), 6);
        }
    }
}
