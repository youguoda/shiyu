using System.ComponentModel;
using System.Diagnostics;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

/// <summary>
/// 热键与两个全局钩子（O-40 拆自 App.xaml.cs）：热键方案来自 Core 的
/// <see cref="HotkeyPlan"/>（O-27），常驻键随设置提交增量切换，注册表和
/// 面板的作用域 Esc 留在原处。Win+V 接管与拖选徽标的鼠标
/// 钩子同属"全局的、用户点过头的才装"这一族，随设置即时装卸。
/// </summary>
internal sealed class HotkeyModule
{
    private AppShell? _shell;
    private HotkeyRegistry? _registry;
    private WinVHook? _winV;
    private MouseDragHook? _mouseDrag;

    /// <summary>当前注册表——面板经 shell 的取用口拿它（O-43）。</summary>
    public HotkeyRegistry Current => _registry!;

    public void Attach(AppShell shell)
    {
        _shell = shell;

        _registry = new HotkeyRegistry(shell.MessageWindow);
        shell.Hotkeys = () => Current;
        RegisterHotkeys();
        ApplyWinVTakeover();
        ApplySelectionBadge();

        // 常驻键在广播前已经切换，注册表没有更换，无需让面板放掉再抢回 Esc。
        shell.SettingsChanged += _ =>
        {
            ApplyWinVTakeover();
            ApplySelectionBadge();
        };
    }

    private void RegisterHotkeys()
    {
        var shell = _shell!;

        // A probe owns no global keys (票 15): they belong to the user's real
        // instance, and the guard also covers the re-registration that a
        // settings save would otherwise trigger.
        if (shell.IsProbe)
        {
            Trace.WriteLine("probe mode: hotkeys/hooks off (RegisterHotkeys skipped)");
            return;
        }

        // The plan (parsing, pairwise collisions, unreadable settings) comes
        // from Core (O-27): the same verdict the settings window and the
        // onboarding guide show the user, applied here at registration.
        // Actions go through the shell's relay slots — by the time a key can
        // physically fire, the host has wired them.
        var actions = new Dictionary<HotkeyAction, Action>
        {
            // Win+Alt+Z by default (Ctrl+Shift+Z before 评审 2026-10-16 F-04):
            // either way a combination whose modifiers the user is still
            // holding when it fires, so the released-modifier handling in the
            // capture platform is exercised every single time rather than
            // only in some configurations.
            [HotkeyAction.CaptureSelection] = () => shell.TranslateSelection?.Invoke(),

            // Win+Alt+V by default — Win+V is the clipboard the user already
            // knows; Ctrl+Shift+V (the old default) is "paste as plain text"
            // in browsers and chat apps. 用户需求 2026-10-10 起它是窄条唯一的
            // 入口：在插入符旁呼出，贴完走还是留下看「常驻钉住」（ADR-0012 #8 修订）。
            [HotkeyAction.QuickBar] = () => shell.ShowQuickPaste?.Invoke(),

            // The escape hatch. Without it the user cannot tell a filter that
            // judged wrongly from a tool that broke, and has no way to insist.
            [HotkeyAction.ClipboardTranslate] = () => shell.TranslateClipboard?.Invoke(),

            // 打开管理窗（§5.1 新增，默认不设）：键盘重度用户不必绕托盘。
            [HotkeyAction.Library] = () => shell.ShowLibrary?.Invoke(),

            // 反向输入框（票 43，新安装默认 Win+Alt+Q，0.16.1 及以前是 Alt+Q）：在当前输入框旁呼出，
            // 打中文出英文，Enter 贴回。Microsoft 365 里 Alt+Q 是应用内的"跳到搜索框"——RegisterHotKey
            // 不会报冲突，注册后会悄悄把它盖掉；录键处会就地提醒（HotkeyConflicts）。
            [HotkeyAction.ReverseInput] = () => shell.ShowReverseInput?.Invoke(),
        };

        var warnings = shell.SettingsStore.AttachHotkeys(Current.TryRegisterBinding, actions);
        if (warnings.Count > 0)
        {
            shell.TellUser(string.Join("\n", warnings));
        }
    }

    /// <summary>
    /// Installs or removes the Win+V takeover to match the setting, on the
    /// spot — no restart, and the unhook is immediate. The hook lives in this
    /// process, so if the process dies the key returns to Windows by itself.
    /// </summary>
    private void ApplyWinVTakeover()
    {
        var shell = _shell!;

        if (shell.IsProbe)
        {
            return;
        }

        if (shell.Settings.TakeOverWinV)
        {
            if (_winV is null)
            {
                try
                {
                    _winV = new WinVHook();

                    // Win+V 的心智是"选一条、粘贴"（ADR-0012 #8）——接管后
                    // 唤起的就是快速粘贴的同一扇窄条；贴完走不走，照样看
                    // 「常驻钉住」（2026-10-10 修订）。
                    _winV.Triggered += () => shell.ShowQuickPaste?.Invoke();
                }
                catch (Win32Exception failure)
                {
                    // 装钩失败回告（O-16）：字段保持 null——null 就是"未接管"
                    // 的唯一事实，下次进设置或重启会再试。装不上的钩子若装作
                    // 在管，用户要按下 Win+V 看到系统面板弹出那一刻才知道。
                    shell.TellUser($"未能接管 Win+V：{failure.Message}。本次运行不接管。");
                }
            }
        }
        else if (_winV is not null)
        {
            _winV.Dispose();
            _winV = null;
        }
    }

    /// <summary>
    /// 装上/摘掉划词的鼠标钩子，随设置即时生效——与 Win+V 接管同一个模式。
    /// 默认不装（票 37 的硬约束）：全局低级鼠标钩子让每一次鼠标事件都多绕
    /// 一段本进程，这笔开销只有用户自己点头才花。钩子活在本进程里，关闭
    /// 即刻摘钩，进程退出或被强杀时系统自动还原。「翻译徽标」总开关关着时
    /// 拖选开关再开也不装（用户需求 2026-10-13）：没有徽标要弹，钩子白花。
    /// </summary>
    private void ApplySelectionBadge()
    {
        var shell = _shell!;

        // 同热键：探针不装全局鼠标钩子（票 15）。
        if (shell.IsProbe)
        {
            return;
        }

        if (shell.Settings.DragSelectBadge)
        {
            if (_mouseDrag is null)
            {
                try
                {
                    _mouseDrag = new MouseDragHook();

                    // 拖选的裁决在取词模块：钩子只转达（模块间经 shell）。
                    _mouseDrag.DragCompleted += () => shell.DragSelected?.Invoke();
                }
                catch (Win32Exception failure)
                {
                    // 同 Win+V：字段保持 null，徽标本次不生效，失败要说出来。
                    shell.TellUser($"未能开启拖选翻译徽标：{failure.Message}。本次运行不开启。");
                }
            }
        }
        else if (_mouseDrag is not null)
        {
            _mouseDrag.Dispose();
            _mouseDrag = null;
        }
    }

    /// <summary>退役次序即原 OnExit：注册表，随后两个各自住在专用线程上的钩子。</summary>
    public void Shutdown()
    {
        _registry?.Dispose();

        // 两个低级钩子各自住在专用线程上（O-16）：Dispose 投 WM_QUIT、在钩子
        // 线程上卸钩后 Join（带超时），退出路径不会因它们挂住。
        _winV?.Dispose();
        _mouseDrag?.Dispose();
    }
}
