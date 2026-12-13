using static Shiyu.Core.DesignTokens;

namespace Shiyu.Core;

/// <summary>Windows contrast themes are user-defined pairs, not a third
/// saved app theme. Colours are opaque #AARRGGBB, like the normal palettes.</summary>
public sealed record ContrastColors(string Window, string WindowText, string Highlight, string HighlightText)
{
    public ThemePalette Palette()
    {
        var colors = Slots.ToDictionary(slot => slot, slot => slot switch
        {
            Background or Surface or SurfaceInput or SurfaceSubtle or SurfaceMaterial or LayerFlyout
                or FocusInner or TextOnDanger or SwitchThumb => Window,
            AccentFill or AccentHover or AccentPressed or AccentFloating => Highlight,
            TextOnAccent => HighlightText,
            // These are drawn under mixed content (including secondary text)
            // and paired with a separate solid indicator, not a foreground swap.
            StateHover or DangerSubtle or AccentSubtle => "#14" + WindowText[3..],
            StatePressed or Selected => "#28" + WindowText[3..],
            Text or TextSecondary or TextTertiary or Accent or Danger or Success or Caution
                or Border or CardStroke or StrokeStrong or Divider or FocusOuter or Brand => WindowText,
            _ => throw new ArgumentOutOfRangeException(nameof(slot), slot, "Missing contrast role"),
        });
        return new ThemePalette("HighContrast", colors);
    }
}
