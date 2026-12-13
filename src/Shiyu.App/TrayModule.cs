using System.Linq;
using System.Windows;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

/// <summary>
/// 托盘与托盘菜单（O-40 拆自 App.xaml.cs）：托盘的建造、菜单事件的转达，
/// 以及公共通道未上线的存量迁移提示。
///
/// 菜单结构按 UI 报告 §5.2 重排（票 25）：动作 + KeyMap 渲染的加速键列。
/// 曾经最显眼的 10 行灰显最近剪贴板内容整个退役——它点不了，在共享屏幕
/// 时还是一份意外的泄露清单。
/// </summary>
internal sealed partial class TrayModule
{
    partial void NoteTrayReady();

    /// <summary>菜单行的稳定标识（回传事件的 Key）。</summary>
    private const string QuickPasteKey = "quick-paste";
    private const string TranslateClipboardKey = "translate-clipboard";
    private const string ReverseInputKey = "reverse-input";
    private const string EditResultKey = "edit-result";
    private const string LibraryKey = "library";
    private const string SettingsKey = "settings";
    private const string KeymapKey = "keymap";
    private const string Pause15Key = "pause-15";
    private const string Pause60Key = "pause-60";
    private const string PauseKey = "pause";
    private const string ResumeKey = "resume";
    private const string UpdateKey = "update";
    private const string QuitKey = "quit";

    public void Attach(AppShell shell)
    {
        var tray = new TrayIcon(shell.MessageWindow, "拾语")
        {
            // 每次右键都重建：设置里改了键，下一次点开就是新的列；暂停与否也跟着现状走。
            Menu = () => MenuRows(shell.SettingsStore, shell.RecordingPause.IsPaused(DateTimeOffset.Now)),
        };

        NoteTrayReady();
        shell.Tray = tray;

        shell.Recording.Updated += state =>
            tray.ShowPaused(state is not null, state is null ? "拾语" : "拾语 · " + state.Description);
        shell.Recording.AutoResumed += () => tray.ShowNotification("拾语", "已恢复记录剪贴板。");

        // The menu is the manual entrance to everything the hotkeys also reach:
        // each item goes through the shell's relay slots, never at a module.
        tray.Command += key => Run(shell, key);

        // 点应用图标进设置（用户需求 2026-10-05，此前进管理窗）：拾语平时
        // 没有窗口，点它就是来调它。管理窗仍在右键菜单里，也是窄条品牌钮
        // 与自己的热键的去处。再次启动拾语（任务栏固定图标、开始菜单）走
        // 同一个去处，见 App 的 AnotherInstanceStarted。
        tray.Clicked += () => shell.ShowSettings?.Invoke();

        // 公共通道未上线的存量迁移（票 08/ADR-0009）：选中公共通道的用户
        // 只提示这一次——有自备密钥就切过去；没有就保留选择（设置里显示为
        // 「自备密钥」，评审 2026-10-16 F-05），翻译时由面板给配置引导卡。走 store 增量写。
        var settings = shell.Settings;
        if (settings.TranslationBackend == TranslationBackendKind.Relay
            && !settings.RelayUnavailableNoticed)
        {
            var hasOwnKey = settings.Backend.IsConfigured;
            if (shell.TryUpdateSettings(s => s with
            {
                TranslationBackend = hasOwnKey
                    ? TranslationBackendKind.OwnKey
                    : s.TranslationBackend,
                RelayUnavailableNoticed = true,
            }))
            {
                tray.ShowNotification("拾语", hasOwnKey
                    ? "公共翻译通道还未开放，已改用你自己的密钥翻译。"
                    : "公共翻译通道还未开放；可在 设置 → 翻译 改用免费引擎（无需账号），或配置自己的密钥（有免费的预设可选）。");
            }
        }
    }

    /// <summary>
    /// §5.2 的菜单结构：三个有键的动作（票 43 起含反向输入；用户需求 2026-10-10 撤掉
    /// 「打开窄条」，窄条只从快速粘贴进）/ 分隔 / 历史（设了键才带列）、
    /// 设置、键位速查 / 分隔 / 暂停记录（评审 2026-10-16 F-06：暂停着就只剩「恢复记录」）/
    /// 分隔 / 检查更新、退出。组合键只认已注册项。划词翻译依赖原窗口的选区，
    /// 不在打开菜单后模拟取词；可主动复制后从这里翻译剪贴板。
    /// </summary>
    internal static IReadOnlyList<TrayMenuRow> MenuRows(SettingsStore store, bool paused = false)
    {
        var active = store.RegisteredHotkeys();
        TrayMenuRow Command(string id, HotkeyAction action)
            => new(id, KeyMap.TrayLabel(action), active.GetValueOrDefault(action));
        return
        [
            Command(QuickPasteKey, HotkeyAction.QuickBar),
            Command(TranslateClipboardKey, HotkeyAction.ClipboardTranslate),
            Command(ReverseInputKey, HotkeyAction.ReverseInput),
            new(EditResultKey, "编辑与解释…", null),
            new(string.Empty, null, null),
            Command(LibraryKey, HotkeyAction.Library),
            new(SettingsKey, "设置…", null),
            new(KeymapKey, "键位速查…", null),
            new(string.Empty, null, null),
            .. PauseRows(paused),
            new(string.Empty, null, null),
            new(UpdateKey, "检查更新…", null),
            new(QuitKey, "退出拾语", null),
        ];
    }

    private static IReadOnlyList<TrayMenuRow> PauseRows(bool paused)
        => paused
            ? [new(ResumeKey, "恢复记录", null)]
            :
            [
                new(Pause15Key, "暂停记录 15 分钟", null),
                new(Pause60Key, "暂停记录 1 小时", null),
                new(PauseKey, "暂停记录，直到恢复", null),
            ];

    private static void Run(AppShell shell, string key)
    {
        switch (key)
        {
            case QuickPasteKey:
                // 同反向输入：窄条要记下"贴回哪扇窗"，菜单收起的那一拍里前台还是拾语的
                // 消息窗口。托盘成了窄条唯一的手动入口（用户需求 2026-10-10），这一拍不能省。
                RunAfterMenuSettles(() => shell.ShowQuickPaste?.Invoke());
                break;
            case TranslateClipboardKey:
                shell.TranslateClipboard?.Invoke();
                break;
            case EditResultKey:
                // 不主动读取剪贴板。用户自己粘贴、选中，再决定是否调用模型。
                RunAfterMenuSettles(() => App.EditResult(string.Empty));
                break;
            case ReverseInputKey:
                // 托盘菜单刚收起，前台还在回到用户原来所在应用的路上：等一拍再呼出，否则框记下的
                // "原来的窗口"会是拾语自己的消息窗口，回贴就没有地方可回。
                RunAfterMenuSettles(() => shell.ShowReverseInput?.Invoke());
                break;
            case LibraryKey:
                // 同上等一拍（评审 2026-10-16 F-12）：历史窗口要记下「粘贴全部」贴回哪扇窗。
                RunAfterMenuSettles(() => shell.ShowLibrary?.Invoke());
                break;
            case SettingsKey:
                shell.ShowSettings?.Invoke();
                break;
            case KeymapKey:
                // 深链进快捷键页的速查区：托盘问"键怎么按"，直接落到答案上。
                shell.OpenSettingsAt?.Invoke("hotkeys.cheatsheet");
                break;
            case Pause15Key:
                Pause(shell, TimeSpan.FromMinutes(15));
                break;
            case Pause60Key:
                Pause(shell, TimeSpan.FromHours(1));
                break;
            case PauseKey:
                Pause(shell, duration: null);
                break;
            case ResumeKey:
                shell.RecordingPause.Resume();
                shell.TellUser("已恢复记录剪贴板。");
                break;
            case UpdateKey:
                shell.ShowUpdateWindow?.Invoke();
                break;
            case QuitKey:
                if (App.ConfirmDiscardForExit(updating: false))
                {
                    Application.Current.Shutdown();
                }
                break;
        }
    }

    /// <summary>暂停记录，并把"到几点、暂停时不做什么"说清楚。</summary>
    private static void Pause(AppShell shell, TimeSpan? duration)
    {
        var now = DateTimeOffset.Now;
        if (duration is { } span)
        {
            shell.RecordingPause.PauseFor(span, now);
        }
        else
        {
            shell.RecordingPause.PauseUntilResumed();
        }

        shell.TellUser($"{shell.RecordingPause.Describe(now)}。暂停期间的复制不入库、不弹徽标，已有历史仍可使用。");
    }

    /// <summary>单发地等一拍再执行（托盘菜单收起后，前台回到原应用需要一两帧）。</summary>
    private static void RunAfterMenuSettles(Action action)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            action();
        };
        timer.Start();
    }
}
