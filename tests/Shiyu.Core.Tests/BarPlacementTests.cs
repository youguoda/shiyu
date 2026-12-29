using Shiyu.Core;

namespace Shiyu.Core.Tests;

/// <summary>
/// 贴边隐藏（用户需求 2026-10-20）只对停在顶缘的窄条起作用：
/// 收起或滑到一半（顶边在工作区顶之上）的、贴着顶的算，拖到别处的不算。
/// </summary>
public class BarPlacementTests
{
    [Theory]
    [InlineData(40, true)]      // 贴着工作区顶
    [InlineData(52, true)]      // 抓取范围的边上
    [InlineData(-580, true)]    // 收起或滑到一半：顶边在工作区顶之上
    [InlineData(53, false)]
    [InlineData(300, false)]    // 拖到屏幕中间放下
    public void Only_a_bar_at_the_top_edge_rests_there(int windowTop, bool rests)
        => Assert.Equal(rests, BarPlacement.RestsAtTopEdge(windowTop, workTop: 40));
}
