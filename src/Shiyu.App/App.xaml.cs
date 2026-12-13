using System.Windows;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

/// <summary>
/// 生命周期宿主（O-40）：OnStartup 的装配、OnExit 的反向拆除、单实例、
/// 全局兜底的安装。一切功能住在功能模块里（翻译、取词、窄条、管理窗、
/// 设置与备份、更新、托盘、保留清理），经 <see cref="AppShell"/> 通信，
/// 设置生效走各模块自己的 Apply（票 07 的单一应用函数由此拆散）。
/// </summary>
public partial class App : Application
{
    private AppShell? _shell;
    private AppDiagnostics? _diagnostics;
    private AppModules? _modules;
    private SingleInstance? _singleInstance;

    static partial void NoteStartupPhase(string phase);

    protected override void OnStartup(StartupEventArgs e)
    {
        NoteStartupPhase("startup");
        base.OnStartup(e);

        // The staged copy of an update runs with this argument: it swaps the
        // install and restarts the real application, showing nothing. Before
        // anything else — a finalizer has no business owning a clipboard
        // listener or a tray icon for the seconds it lives. Environment.Exit
        // rather than Shutdown: OnExit tears down windows this path never
        // built, and by then the staging reset has removed the staged copy's
        // own DLLs, so even JITting that teardown method would crash.
        if (UpdateService.TryRunFinalizer(e.Args) is { } updateResult)
        {
            Environment.Exit(updateResult);
        }

        // 卸载程序的「同时删除数据」（ADR-0015）：同样不建窗口、不进托盘，删完即退。
        if (UserDataCommand.TryRun(e.Args) is { } removed)
        {
            Environment.Exit(removed);
        }

        // 先于一切业务接线（O-05）：处理器挂上之后，启动路径上的任何闪失
        // 才有日志与托盘兜底，而不是把进程直接带走——对一个托盘常驻的
        // 记录工具，崩溃就等于静默停止记录。
        _diagnostics = new AppDiagnostics();
        _diagnostics.Install();

        try
        {
            Start();
        }
        catch (Exception exception)
        {
            // Shiyu has no window. Without this, a failure to start is a
            // process that silently isn't there — nothing to look at, nothing
            // to read. The file is the only way in.
            Log.Event(LogEvent.StartupFailed, exception);
            AppDiagnostics.RecordStartupFailure(exception);
            throw;
        }
    }

    private void Start()
    {
        // The probe decision precedes the mutex: the name is the whole trick
        // that lets a probe instance run beside the user's real one (票 15).
        // Same data directory => same mutex, so probes of one directory still
        // reject each other; a different directory never collides with "Shiyu".
        var mutexName = "Shiyu";
#if DEBUG
        mutexName = PrepareProbe();
#endif

        _singleInstance = SingleInstance.Acquire(mutexName);
        if (!_singleInstance.IsOnlyInstance)
        {
            // Before anything else touches the clipboard or the history: a
            // rejected second instance must leave no trace behind it.
            _singleInstance.NotifyExistingInstance();
            Shutdown();
            return;
        }

        NoteStartupPhase("instance");
        var loaded = AppShell.LoadSettings();
        while (loaded.Store is null)
        {
            var reason = loaded.InvalidContent
                ? "设置内容不完整或格式不受支持，原文件已保留。请修复此文件，或用本机可用的 settings.json 副本替换。"
                : "暂时无法读取设置文件。请确认文件已放回原位、未被占用，且有读取权限。";
            if (DebugOverrides.IsProbe || MessageBox.Show(
                $"{reason}\n\n{AppPaths.SettingsFile}\n\n尚未打开历史库，未开始记录剪贴板。选择“确定”重新读取，或“取消”退出。",
                "拾语 · 无法读取设置", MessageBoxButton.OKCancel, MessageBoxImage.Warning,
                MessageBoxResult.Cancel) != MessageBoxResult.OK)
            {
                Shutdown(1);
                return;
            }
            loaded = AppShell.LoadSettings(requireExisting: true);
        }
        var settingsStore = loaded.Store;
        NoteStartupPhase("settings");

        // 渲染方式是进程级的，第一扇窗建起之前定下（之后再改只对新窗口部分生效，所以设置里写的是重启生效）。
        if (!settingsStore.Current.HardwareAcceleration)
        {
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        }

        // Only the theme and its native message window exist during recovery.
        // In particular no log, update cleanup, clipboard or retention job
        // may write into a directory just because settings named it.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var messageWindow = new MessageWindow();
        NoteStartupPhase("messages");
        var appearance = settingsStore.Current;
        var startup = new LibraryStartup(settingsStore, AppPaths.SettingsFile, LibraryFileId.Read);
        Func<LibraryOpenResult> open = startup.Open;
#if DEBUG
        // Never follow a data path override from the isolated settings.
        if (DebugOverrides.IsProbe) open = OpenProbeLibrary;
#endif
        ThemeManager? theme = null;
        LibraryOpenResult? result = null;
        try
        {
            var initial = LibraryRecoveryWindow.OpenInitial(open, () =>
            {
                NoteStartupPhase("prepare");
                theme = new ThemeManager(messageWindow);
                theme.Apply(appearance.Theme);
                theme.ApplyContentSize(appearance.ContentFontSize);
                NoteStartupPhase("theme");
            });
            result = LibraryRecoveryWindow.Resolve(startup, initial);
        }
        finally
        {
            if (result?.Store is null)
            {
                theme?.Dispose();
                messageWindow.Dispose();
            }
        }
        if (result?.Store is not { } store)
        {
            Shutdown(1);
            return;
        }
        AppPaths.UseDirectory(result.Directory);
        NoteStartupPhase("storeJoin");

        // 数据目录定下来这刻起，一切后续失败都有处可写（O-05）。同步 sink：
        // 致命异常的最后一行必须在进程倒下之前落盘。
        Log.Attach(new FileLogSink(AppPaths.DataDirectory));

#if DEBUG
        // 实机验收用的隐藏命令（票 06）：仅调试构建存在。
        InstallDebugTickCrash();
#endif

        // The relay's device identity（详见 AppShell.EnsureRelayClientId 的
        // 说明）：设备匿名 id，生成一次、机器终生稳定——壳建好后、Connect
        // 前落账（此时订阅尚未接线，启动期这笔写不触发变更广播）。
        var needsRelayId = settingsStore.Current.RelayClientId.Length == 0;

        // The finalizer's unfinished chore: it cannot delete the staged
        // directory it was running from. By now it has exited.
        UpdateStaging.CleanStagedIfIdle(AppPaths.DataDirectory);

        var shell = new AppShell
        {
            SettingsStore = settingsStore,
            MessageWindow = messageWindow,
            Store = store,
            Icons = new AppIconCache(store),
            FileIcons = new FileTypeIcons(),

            // Every renderer reads its verdicts from this one cache (O-36):
            // the bar's cards, the preview panel — a path probed for one is a
            // path the other never waits for.
            FileProbe = new FileExistenceCache(),
            Images = new ImageArchive(AppPaths.ImageDirectory),
            Theme = theme!,
            Exclusions = settingsStore.Current.BuildExclusionPolicy(),
            IsProbe = DebugOverrides.IsProbe,
        };
        _shell = shell;
        _diagnostics!.Tell = shell.TellUser;
        NoteStartupPhase("shell");

        if (needsRelayId)
        {
            shell.EnsureRelayClientId();
        }

        shell.AttachClipboardPipeline();
        NoteStartupPhase("pipeline");

        // 托盘先于热键与钩子：它们失败时要说的话，得有地方说。
        new TrayModule().Attach(shell);

        shell.AttachCapture();
        _modules = AppModules.Attach(shell);
        NoteStartupPhase("modules");

        // The probe keeps out of the real instance's wake-up channel: the
        // "another instance started" broadcast goes to every Shiyu process,
        // and a probe answering it would throw a settings window at the user.
        if (!shell.IsProbe)
        {
            _singleInstance.WatchForOtherInstances(messageWindow);

            // Starting Shiyu again — a pinned taskbar icon, the Start menu —
            // is how a user asks to see it, so bring settings up rather than
            // only saying "already running" and leaving them no further
            // along. Same destination as a click on the tray icon (用户需求
            // 2026-10-05: clicking the app's icon opens settings).
            _singleInstance.AnotherInstanceStarted += () => shell.ShowSettings?.Invoke();
        }

        _modules.Retention.Start(shell);
        _modules.AutoBackup.Start(shell);
        _modules.Ocr.Start(shell);
        _modules.Bar.RestoreDockedStrip();
        StartupPreference.Apply(shell.Settings);
        NoteStartupPhase("services");

#if !DEBUG
        // 安装版（ADR-0015）：应用内更新原地换了文件，「应用和功能」里那一行的版本号跟上；
        // 便携版没有那把卸载键，装在别处的那一份也不归这里管——都不动。
        InstallRegistration.SyncDisplayVersion(AppContext.BaseDirectory, UpdateService.CurrentDisplay);
#endif

        if (!shell.IsProbe)
        {
            _modules.Update.StartWatch(shell);
        }

#if DEBUG
        // 调试探针的启动便利（O-41）：Release 构建里整个文件为空。
        OpenDebugStartupWindows();
#endif

        // The guide uses a private in-memory exercise. Existing history still
        // means an upgrade, not a new user. Probes opt in separately.
        if (!shell.IsProbe && !shell.Settings.OnboardingCompleted && store.Count() == 0)
        {
            new OnboardingWindow(settingsStore, firstRun: true, shell).Show();
        }

#if DEBUG
        RunProbeCommand();
#endif
    }

    /// <summary>子窗口经 App 拿到的一句话通道（转发 shell）。</summary>
    internal void TellUser(string message) => _shell?.TellUser(message);

    /// <summary>设置深链的对外入口（转发设置模块）。</summary>
    internal void OpenSettingsAt(string itemId) => _modules?.Settings.ShowAt(itemId);

    /// <summary>结果独立打开，原窗口收起、切换条目或重新生成都不改动已打开的副本。</summary>
    internal static ResultEditorWindow? EditResult(string text, params string?[] sourceApps)
    {
        if (Current is not App { _shell.EditorActions: { } actions })
        {
            return null;
        }

        var window = new ResultEditorWindow(text, sourceApps, actions);
        window.Show();
        return window;
    }

    // Application.Shutdown 不理会单窗的 Closing 取消；退出或交给更新进程之前统一询问。
    internal static int ModifiedWindowCount() => Current.Windows.OfType<Window>().Count(window =>
        window is ResultEditorWindow { HasUnsavedDraft: true } or PreviewWindow { HasEditedText: true }
            or ExpressionEditorWindow { HasUnsavedDraft: true });

    internal static bool ConfirmDiscardForExit(bool updating)
    {
        var count = ModifiedWindowCount();
        if (count == 0) return true;
        var action = updating ? "重启安装更新" : "退出拾语";
        return MessageBox.Show(
            $"有 {count} 个窗口含未保存的修改。放弃这些修改并{action}吗？\n选择“否”可返回窗口，先复制或保存需要的内容。",
            $"拾语 · {action}", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            == MessageBoxResult.Yes;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 第一件事就是还债（O-05 修正）：划词借走的剪贴板必须在任何可能
        // 抛出的清理之前归还——原次序里它排在几何保存之后，Save 一抛，
        // 用户就带着我们借走的内容走了。账本把在册的债一次结清（新债
        // 先还、旧债压轴，最终留在剪贴板里的是用户取词前的原文）。
        _modules?.Selection.SettleOnExit();

        // Reverse order of construction: the tray and the clipboard listener
        // both hold the message window.
        _modules?.Ocr.Shutdown();
        _modules?.AutoBackup.Shutdown();
        _modules?.Retention.Shutdown();
        _shell?.Theme.Dispose();
        _modules?.Settings.Shutdown();
        _modules?.Update.Shutdown();
        _modules?.Bar.Shutdown();
        _modules?.ReverseInput.Shutdown();
        _modules?.Translation.Shutdown();
        _modules?.Selection.Shutdown();
        _shell?.Dispose();
        _modules?.Hotkeys.Shutdown();
        _singleInstance?.Dispose();

        base.OnExit(e);
    }
}
