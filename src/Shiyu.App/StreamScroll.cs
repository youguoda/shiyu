using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Shiyu.App;

internal static class StreamScroll
{
    /// <summary>离底多少 DIP 以内仍算"在底部"，吸收排版取整的小抖动。</summary>
    internal const double BottomTolerance = 24;

    // Read before changing the document. A selection or a captured scroll
    // thumb is an explicit request to leave the viewport where it is. Content
    // that fits has no scrollable height and is at the bottom by definition:
    // keeping it attached lets a stream follow its first overflow leap too.
    internal static bool ShouldFollow(ScrollViewer viewer, bool selecting)
        => ShouldFollow(viewer.VerticalOffset, viewer.ScrollableHeight, selecting,
            Mouse.Captured is DependencyObject held && viewer.IsAncestorOf(held));

    /// <summary>纯判定：viewer 读到的滚动量交给这里，测试不依赖真实滚动条或鼠标捕获。</summary>
    internal static bool ShouldFollow(
        double verticalOffset, double scrollableHeight, bool selecting, bool capturedInside)
        => !selecting && !capturedInside
            && (scrollableHeight <= 0 || verticalOffset >= scrollableHeight - BottomTolerance);
}
