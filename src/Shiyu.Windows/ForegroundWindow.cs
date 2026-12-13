using Shiyu.Core;

namespace Shiyu.Windows;

/// <summary>
/// Remembers which window the user was in, so something that has to take focus
/// can give it back.
///
/// The quick bar's focus rule is the opposite of the badge's: it needs the
/// keyboard, so it must be activated — which means the window the user was
/// typing in has to be noted beforehand and restored before anything is
/// pasted, or the paste lands in the quick bar itself.
/// </summary>
public readonly record struct ForegroundWindow(IntPtr Handle) : IPasteTarget
{
    // An HWND may outlive the user's intended destination in our history.
    // Reject a handle that was recycled onto another process or UI thread.
    private readonly (uint Process, uint Thread) _owner = OwnerOf(Handle);

    private static (uint, uint) OwnerOf(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return default;
        var thread = NativeMethods.GetWindowThreadProcessId(handle, out var process);
        return (process, thread);
    }

    private bool SameExternalOwner => _owner.Process != 0 && _owner.Thread != 0
        && _owner.Process != (uint)Environment.ProcessId && _owner == OwnerOf(Handle);

    public PasteDestination PrepareForPaste()
    {
        if (!SameExternalOwner) return PasteDestination.Unavailable;
        var current = Current();
        if (current != this && !current.BelongsToThisProcess) return PasteDestination.Changed;
        var level = ProcessIntegrity.OfWindow(Handle);
        if (level is null) return PasteDestination.Unavailable;
        if (InputReach.Blocked(level, ProcessIntegrity.Self)) return PasteDestination.Elevated;
        return (IsForeground || (Current().BelongsToThisProcess && Restore())) && CanReceivePaste
            ? PasteDestination.Ready : PasteDestination.Changed;
    }

    public bool CanReceivePaste => SameExternalOwner && IsForeground;

    public static ForegroundWindow Current() => new(NativeMethods.GetForegroundWindow());

    public bool IsSomething => Handle != IntPtr.Zero;

    /// <summary>
    /// 这个窗口此刻是不是前台窗口。
    /// </summary>
    public bool IsForeground => IsSomething && NativeMethods.GetForegroundWindow() == Handle;

    /// <summary>只在原窗口没有编辑光标、菜单或移动循环时，非激活面板才可借用 Esc。读不到时让位。</summary>
    public bool CanLendEscape()
    {
        const int menuOrMove = 0x02 | 0x04 | 0x08 | 0x10;
        var info = new NativeMethods.GuiThreadInfo
        {
            cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.GuiThreadInfo>(),
        };
        return IsSomething && NativeMethods.GetGUIThreadInfo(0, ref info) && info.hWndActive == Handle
            && (info.flags & menuOrMove) == 0 && info.hWndMenuOwner == IntPtr.Zero
            && info.hWndCaret == IntPtr.Zero;
    }

    /// <summary>
    /// 这个窗口是不是拾语自己的进程里的。托盘菜单刚收起的那一刻，前台可能还是拾语的消息窗口：
    /// 把它当成"用户原来所在的窗口"记下来，回贴时就是往自己身上贴。
    /// </summary>
    public bool BelongsToThisProcess
        => IsSomething
            && NativeMethods.GetWindowThreadProcessId(Handle, out var process) != 0
            && process == (uint)Environment.ProcessId;

    /// <summary>
    /// 这扇窗以更高的权限运行（多半是"以管理员身份运行"）：拾语发给它的 Ctrl+C / Ctrl+V 会被 Windows
    /// 静默吞掉（v3 票 30 / 评审 F-03）。判定见 <see cref="ProcessIntegrity.BlocksInput"/>。
    /// </summary>
    public bool RunsElevated => IsSomething && ProcessIntegrity.BlocksInput(Handle);

    /// <summary>
    /// Brings the remembered window back to the front. Windows only allows
    /// this from a process that currently owns the foreground — which, having
    /// just shown the quick bar, Shiyu does.
    ///
    /// 票 43：普通的 SetForegroundWindow 之后前台仍不是目标窗口时，才走强制序列——
    /// AllowSetForegroundWindow → AttachThreadInput → 一次 F24 → SetForegroundWindow →
    /// 逆序解挂（取自 Xtranslate，时序在 Core 的 <see cref="ForegroundReclaim"/> 里有测试）。
    /// 前台已经是目标窗口时什么都不发；绝不发 Alt：单按 Alt 会激活记事本、Office 的菜单栏，
    /// 吞掉随后的 Ctrl+V。窄条的粘贴模式顺带受益。
    /// </summary>
    /// <returns>回来之后目标窗口是否在前台——贴之前据此决定敢不敢发 Ctrl+V。</returns>
    public bool Restore() => IsSomething && ForegroundReclaim.Run(WindowsForegroundPlatform.Instance, Handle);

    /// <summary>
    /// 把拾语自己的窗口摆到用户眼前：最小化的先还原，再走 <see cref="Restore"/> 的同一条序列
    /// （<see cref="ForegroundReclaim.BringToFront"/>）。用户实录 2026-10-13：点托盘图标，设置窗有时
    /// 不在最前——那一下点击落在任务栏上，单靠 Activate 会被前台锁挡下。
    /// </summary>
    /// <returns>此刻这扇窗是否在前台。</returns>
    public bool BringToFront()
        => IsSomething && ForegroundReclaim.BringToFront(WindowsForegroundPlatform.Instance, Handle);
}
