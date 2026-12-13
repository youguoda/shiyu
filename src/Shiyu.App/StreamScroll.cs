using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Shiyu.App;

internal static class StreamScroll
{
    // Read before changing the document. A selection or a captured scroll
    // thumb is an explicit request to leave the viewport where it is.
    internal static bool ShouldFollow(ScrollViewer viewer, bool selecting)
        => !selecting && viewer.ScrollableHeight > 0
            && viewer.VerticalOffset >= viewer.ScrollableHeight - 24
            && !(Mouse.Captured is DependencyObject held && viewer.IsAncestorOf(held));
}
