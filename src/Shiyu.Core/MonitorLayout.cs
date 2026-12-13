namespace Shiyu.Core;

/// <summary>Desktop coordinates stay in physical pixels. Only sizes and
/// relative offsets cross the boundary between WPF and the target display.</summary>
public readonly record struct MonitorLayout(ScreenRect Work, double ScaleX, double ScaleY)
{
    public double WidthDip => Work.Width / ScaleX;
    public double HeightDip => Work.Height / ScaleY;
    public double FitWidth(double width) => Math.Min(width, WidthDip);

    public int PixelsX(double width) => (int)Math.Ceiling(width * ScaleX - 0.001);
    public int PixelsY(double height) => (int)Math.Ceiling(height * ScaleY - 0.001);

    public (double Width, double Height) BarSize(double preferredWidth, double preferredHeight)
    {
        const double min = 320;
        var width = Math.Clamp(preferredWidth, min, Math.Max(min, Math.Floor(WidthDip / 2)));
        return (FitWidth(width), Math.Min(Math.Max(min, preferredHeight), Math.Floor(HeightDip)));
    }

    public ScreenPoint Clamp(ScreenPoint origin, int width, int height) => new(
        Math.Clamp(origin.X, Work.Left, Math.Max(Work.Left, Work.Right - width)),
        Math.Clamp(origin.Y, Work.Top, Math.Max(Work.Top, Work.Bottom - height)));

    public (double X, double Y) PopupDelta(double left, double top, double width, double height)
    {
        var x = Math.Clamp(left, Work.Left, Math.Max(Work.Left, Work.Right - width * ScaleX));
        var y = Math.Clamp(top, Work.Top, Math.Max(Work.Top, Work.Bottom - height * ScaleY));
        return ((x - left) / ScaleX, (y - top) / ScaleY);
    }

    // If the hidden part would show on a different display or behind a
    // top taskbar, keep only the strip on this display. Fail closed.
    public bool NeedsCompactStrip(int left, int width, int height, IReadOnlyList<ScreenRect> displays)
    {
        if (displays.Count == 0) return true;
        foreach (var bounds in displays)
        {
            if (left < bounds.Right && left + width > bounds.Left
                && Work.Top - height < bounds.Bottom && Work.Top > bounds.Top)
                return true;
        }
        return false;
    }
}
