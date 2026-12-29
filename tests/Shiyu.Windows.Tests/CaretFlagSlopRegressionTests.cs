using Shiyu.Windows;

namespace Shiyu.Windows.Tests;

/// <summary>
/// 插入符锚点读的是 GUITHREADINFO.flags 的可见位（slop 审计 win01-F001）。
/// 原来的 CaretBounds 把 0x0002 当成「光标可见」——那其实是 GUI_INMOVESIZE；
/// 真实的可见位是 GUI_CARETBLINKING（0x0001）。于是普通文本框里按粘贴热键，
/// 插入符恒为 null，浮层退回鼠标锚点。这里钉住判定位，不需要抢真实前台窗口。
/// </summary>
public sealed class CaretFlagSlopRegressionTests
{
    private static readonly IntPtr CaretWindow = new(0x1234);

    private static NativeMethods.GuiThreadInfo Info(int flags, IntPtr hWndCaret)
        => new() { flags = flags, hWndCaret = hWndCaret };

    [Fact]
    public void The_visible_caret_bit_is_GUI_CARETBLINKING_0x0001_not_GUI_INMOVESIZE_0x0002()
    {
        Assert.Equal(0x0001, ScreenGeometry.GuiCaretBlinking);
    }

    [Fact]
    public void A_focused_text_field_with_GUI_CARETBLINKING_set_has_a_visible_caret()
    {
        Assert.True(ScreenGeometry.HasVisibleCaret(Info(0x0001, CaretWindow)));
    }

    [Fact]
    public void GUI_INMOVESIZE_alone_is_not_a_visible_caret()
    {
        // 回归点：修复前 0x0002 会被当成可见位放过；现在只有 0x0001 才算。
        Assert.False(ScreenGeometry.HasVisibleCaret(Info(0x0002, CaretWindow)));
    }

    [Theory]
    [InlineData(0x0000)]
    [InlineData(0x0002 | 0x0004)]
    [InlineData(0x0002 | 0x0004 | 0x0008 | 0x0010)]
    public void Flag_combinations_without_GUI_CARETBLINKING_have_no_visible_caret(int flags)
    {
        Assert.False(ScreenGeometry.HasVisibleCaret(Info(flags, CaretWindow)));
    }

    [Fact]
    public void GUI_CARETBLINKING_combined_with_other_flags_still_has_a_visible_caret()
    {
        Assert.True(ScreenGeometry.HasVisibleCaret(Info(0x0001 | 0x0002, CaretWindow)));
    }

    [Fact]
    public void A_blinking_flag_without_a_caret_window_is_not_enough()
    {
        Assert.False(ScreenGeometry.HasVisibleCaret(Info(0x0001, IntPtr.Zero)));
    }
}
