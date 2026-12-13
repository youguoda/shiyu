namespace Shiyu.Core;

/// <summary>
/// 图片预览「弹窗跟着图片走」的算术（用户需求 2026-10-28）。缩放状态是 <c>zoom</c>：显示尺寸 ÷ 原图一比一的
/// 尺寸（一个图像像素占一个屏幕像素，DIP 里就是 像素 ÷ 屏幕缩放）。屏幕装得下时图片框就是图片本身，弹窗贴着
/// 图片变大变小；装不下时图片框停在上限，多出来的倍数交给框内的缩放（<c>overflow</c> ≥ 1），可拖动平移。
/// 纯算术，可单测。
/// </summary>
public static class PreviewImageZoom
{
    /// <summary>最大放大：适应框那一档的 8 倍（同 <see cref="PreviewImageTransform.MaxScale"/>）。</summary>
    public const double MaxOverFit = PreviewImageTransform.MaxScale;

    /// <summary>缩到最小时图片长边（DIP）：再小就看不出是什么了。</summary>
    public const double MinSide = 64;

    /// <summary>双击缩成的小方块：整扇窗的边长（DIP）。</summary>
    public const double SquareSide = 112;

    /// <summary>
    /// Windows 每格 120 单位。精细滚轮可能分多次发送，也可能合并几格；
    /// 按距离乘倍率，不按收到的消息条数乘。每次仍由调用者立即钳制，反向时不积压。
    /// </summary>
    public static double Step(double zoom, int delta) => delta switch
    {
        0 => zoom,
        120 => zoom * 1.25,
        -120 => zoom * 0.8,
        _ => zoom * Math.Pow(1.25, delta / 120.0),
    };

    /// <summary>长边不小于 MinSide（小原图不强放大）；超长图即使要放大 8 倍以上，也应允许恢复到 1:1。</summary>
    public static double Clamp(double zoom, double naturalWidth, double naturalHeight, double fitZoom)
    {
        var longest = Math.Max(naturalWidth, naturalHeight);
        var min = longest > 0 ? Math.Min(fitZoom, MinSide / longest) : fitZoom;
        return Math.Clamp(zoom, min, Math.Max(1.0, fitZoom * MaxOverFit));
    }

    /// <summary>
    /// 这一档缩放下的图片框（DIP）与框内还要放大的倍数。框不超过 <paramref name="maxWidth"/>×<paramref name="maxHeight"/>，
    /// 默认与图片等比；<paramref name="cropToViewport"/> 时两轴各自收在工作区内，短边不随长边一起裁掉。
    /// 两边都落在整屏幕像素上（<paramref name="deviceScale"/>），避免位图被半个像素抹糊。
    /// </summary>
    public static (double BoxWidth, double BoxHeight, double Overflow) Layout(
        double naturalWidth, double naturalHeight, double zoom, double maxWidth, double maxHeight, double deviceScale,
        bool cropToViewport = false)
    {
        var device = Math.Max(1.0, deviceScale);
        var width = Math.Max(1.0 / device, naturalWidth * zoom);
        var height = Math.Max(1.0 / device, naturalHeight * zoom);
        var fit = Math.Min(1.0, Math.Min(maxWidth / width, maxHeight / height));
        if (cropToViewport && fit < 1)
        {
            var w = Math.Max(1, Math.Round(Math.Min(width, maxWidth) * device)) / device;
            var h = Math.Max(1, Math.Round(Math.Min(height, maxHeight) * device)) / device;
            // Only a signal that panning is possible. Actual scales are per-axis.
            return (w, h, Math.Max(1, Math.Max(width / w, height / h)));
        }
        var boxWidth = Math.Max(1, Math.Round(width * fit * device)) / device;
        var boxHeight = Math.Max(1, Math.Round(height * fit * device)) / device;
        // 少量像素取整不是框内平移；长图以较长的那条边算实际缩放，避免一像素的窄边放大误差。
        var overflow = width >= height ? width / boxWidth : height / boxHeight;
        return (boxWidth, boxHeight, fit == 1 ? 1 : Math.Max(1, overflow));
    }

    /// <summary>
    /// 窗口有最小尺寸，图片在剩余空间内居中。锚点从旧图框换到新图框时，
    /// 旧的留白要加回、新的留白要扣除；这里用布局尺寸，不是变换后的显示尺寸。
    /// </summary>
    public static double CenteringShift(double oldImage, double oldWindow, double image, double window, double chrome)
        => (Math.Max(0, oldWindow - chrome - oldImage) - Math.Max(0, window - chrome - image)) / 2;

    /// <summary>
    /// 以旧图框起点为零：要保持鼠标下的点，放大后图片应落在 [shift, shift + shown]。
    /// 扣去窗口外框，可见范围是 [-before, box + after]。交集才是这次能扩到的宽或高；
    /// 再大就只能让图跳走或露底。鼠标越出图框时不让放大反倒缩窗。
    /// </summary>
    public static double AnchoredExtent(double box, double shown, double shift, double before, double after)
        => Math.Max(box, Math.Min(shift + shown, box + after) - Math.Max(shift, -before));

    /// <summary>
    /// 平移量收在「图片仍盖满框」的范围里（框内放大时）：拖到底就停，不会把图拖出框露出底色。
    /// <paramref name="overflow"/> 为 1（框贴着图）时只有 0。
    /// </summary>
    public static double ClampOrigin(double origin, double box, double overflow)
        => Math.Clamp(origin, Math.Min(0, box - box * overflow), 0);
}
