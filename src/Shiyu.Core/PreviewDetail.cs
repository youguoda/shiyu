namespace Shiyu.Core;

/// <summary>Half-open rectangle in original image pixels.</summary>
public readonly record struct PixelRegion(int X, int Y, int Width, int Height)
{
    public bool Contains(PixelRegion other) => X <= other.X && Y <= other.Y
        && X + Width >= other.X + other.Width && Y + Height >= other.Y + other.Height;
}

/// <summary>
/// A moving preview uses an overview. At rest decode the visible source pixels
/// plus a small margin, never an unbounded full-resolution surface.
/// </summary>
public static class PreviewDetail
{
    private const int MaxSide = 8192;
    private const int MaxPixels = 8 * 1024 * 1024; // 32 MiB at BGRA32; includes 3840 x 2160
    private const int Margin = 128;

    public static bool NeedsRegion(int width, int height) => width > 0 && height > 0
        && (width > MaxSide || height > MaxSide || (long)width * height > MaxPixels);

    public static (int Width, int Height) Overview(int width, int height)
    {
        var scale = Math.Min(1, Math.Min(4096.0 / Math.Max(width, height),
            Math.Sqrt((MaxPixels / 4.0) / ((double)width * height))));
        return (Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
    }

    /// <summary>
    /// All geometry is in viewport DIPs after the image transform. Round edges
    /// outwards; a partial pixel at either edge must be included. Null means
    /// the overview suffices or a native crop would exceed the per-window cap.
    /// </summary>
    public static PixelRegion? Visible(int width, int height, double left, double top,
        double shownWidth, double shownHeight, double viewportWidth, double viewportHeight)
    {
        if (width <= 0 || height <= 0 || shownWidth <= 0 || shownHeight <= 0
            || viewportWidth <= 0 || viewportHeight <= 0
            || !double.IsFinite(left + top + shownWidth + shownHeight + viewportWidth + viewportHeight))
            return null;

        static (int Start, int Length) Axis(int pixels, double offset, double shown, double viewport)
        {
            var start = (int)Math.Floor(Math.Clamp(-offset / shown * pixels, 0, pixels));
            var end = (int)Math.Ceiling(Math.Clamp((viewport - offset) / shown * pixels, 0, pixels));
            return (start, end - start);
        }

        var (x, w) = Axis(width, left, shownWidth, viewportWidth);
        var (y, h) = Axis(height, top, shownHeight, viewportHeight);
        return w <= 0 || h <= 0 || NeedsRegion(w, h) ? null : new PixelRegion(x, y, w, h);
    }

    public static PixelRegion Expand(PixelRegion visible, int width, int height)
    {
        var x = Math.Max(0, visible.X - Margin);
        var y = Math.Max(0, visible.Y - Margin);
        var w = Math.Min(width - x, visible.X - x + visible.Width + Margin);
        var h = Math.Min(height - y, visible.Y - y + visible.Height + Margin);
        return NeedsRegion(w, h) ? visible : new PixelRegion(x, y, w, h);
    }
}
