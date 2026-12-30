# 10WH · 划词热键取词挪出 UI 线程（R1）实现与验证

分支：`10wh/capture-offthread`（基于 `master e0c8ec2`，0.18.6 之后）  
改动文件：`src/Shiyu.App/SelectionModule.cs`、`tests/Shiyu.App.Tests/SelectionHotkeyTests.cs`、`CHANGELOG.md`、`docs/10wh/capture-offthread.md`。  
不改 `SelectionCapture.cs` 的等待时长/重试策略，不改 `ExclusionPolicy`，不改 `LatencyProbes.cs`（`capture-panel` 的同步接缝 `TranslateSelectionFrom` 原样保留），不动 `OnDragSelected`（拖选路径，见“残余风险”）。

## 根因

热键 `WM_HOTKEY` 在 UI 线程（`MessageWindow` 的窗口过程）经 `HotkeyRegistry.OnMessage` → `HotkeyModule.cs:67` `shell.TranslateSelection?.Invoke()` → `SelectionModule.TranslateSelection()` → `TranslateSelectionFrom` → **`SelectionModule.cs:226 var result = capture.Capture();` 同步跑在 UI 线程**。

`SelectionCapture.Capture()` 内的等待全是 `platform.Wait`（`WindowsCapturePlatform.Wait = Thread.Sleep`）：

| 等待 | 位置 | 上限 |
|---|---|---:|
| 等修饰键松开 | `SelectionCapture.cs:472-480` `AwaitModifiersReleased` | ≤ 1 s |
| 轮询剪贴板等答案 | `SelectionCapture.cs:412-433` `CopySelection`（15 ms × 最多 600 ms） | 600 ms |
| 答案读不到时 BusyRead 重试 | `SelectionCapture.cs:447-463` `ReadAnswer`（50+100+150 ms） | 300 ms |
| 还原撞 Busy 重试 | `SelectionCapture.cs:354-369` `RestoreRetrying`（100+250+500+1000 ms） | 1.85 s |

热键按下的那一刻手指还在修饰键上，所以每次按划词热键，UI 线程都被同步占住 0.1–1.7 s（典型 200 ms），**整个进程的所有窗口一起冻结**。

## 改法（低风险优先）

1. **`TranslateSelection()` 改为 `async void`**：UI 线程上先做闸口判定（`WarmFreeEngine()`、`ForegroundApplication.Current().Name`、`CaptureGate.BlocksForeground`、`ForegroundWindow.Current().RunsElevated`），然后 `await Task.Run(capture.Capture)`。`Capture()` 整段（含内部四处等待与还原重试）在线程池上跑完；`await` 经 WPF `SynchronizationContext` 回到 UI 线程，再走原有的 `RestoreFailure` / `switch (result.Outcome)` / `showPanel?.Invoke(...)` / 托盘提示。
   - `Capture()` 后台期间 UI 线程照常处理消息——这就是目的。
   - `Capture()` 内只调 `ICapturePlatform`（Win32 `OpenClipboard`/`SendInput`/`GetAsyncKeyState`/`Thread.Sleep`）；`WindowsReversePasteClipboard` 只碰 Win32 与剪贴板，没有 WPF/UI 线程依赖。`showPanel`（`TranslationModule.ShowPanel`，`async void`）与 `tray.ShowNotification` 都在 `await` 之后、UI 线程上调用。
2. **一次只跑一回（重入保护）**：`_capturing` 标志（UI 线程写、volatile 读）。取词在后台期间再按热键直接忽略（不再借一次剪贴板，也不会并发 `Capture()` 互相踩 `OpenClipboard`/剪贴板借还账本）；`OnDragSelected` 在 `_capturing` 时也不借剪贴板。取词结束（含异常）在 `finally` 里放开。
3. **异常不逃出 `async void`**：`Task.Run(capture.Capture)` 包一层 `try/catch (Exception)` → `Log.Event(LogEvent.TranslationFailed, failure, ("selection", 1))` + 托盘一句「取词时出了点问题，已记录到日志。」，不弹面板、不崩进程；闸口/提示/面板回调的意外另记 `LogEvent.TranslationFailed ... ("selection", 2)`。`no-silent-catch` 检查保持绿。
4. **保留可测的同步接缝**：`TranslateSelectionFrom(capture, sourceApp, elevated, showPanel)` 保留原签名与同步行为，只是内部改为调用共用的 `Admit(...)`（闸口）与 `Present(...)`（结果处理）。`LatencyProbes.ProbeCapturePanel`（`capture-panel` 探针）仍同步调用它，断言不变。
5. **可注入的测试接缝**：`SelectionModule` 增加 `internal` 构造 `SelectionModule(SelectionHotkeyDependencies)`，把取词平台、排除名单、前台名/管理员判定、托盘提示、面板回调与预热收进一个 record；生产路径仍由 `AppShell` 现取（`HotkeyFromShell()`），组件测试无需构造整台 `AppShell`/`TrayIcon`/WPF 窗口。

## 测试

`tests/Shiyu.App.Tests/SelectionHotkeyTests.cs`（3 个测试，`[Collection(nameof(StaHost))]`，在真实 STA Dispatcher 线程上驱动 `SelectionModule.TranslateSelection()`；真实 `SelectionCapture` + 假 `ICapturePlatform`，其 `Wait` 用真实 `Thread.Sleep`）：

1. **`Hotkey_capture_runs_off_the_ui_thread_and_keeps_the_dispatcher_responsive`**：修饰键按住 150 ms + 目标 30 ms 应答（取词整段 ~180 ms）。断言：
   - 调用立即返回（< 80 ms，实测 ~0 ms；修复前为 ~180 ms 同步阻塞）；
   - 取词期间 20 ms 的 `DispatcherTimer` 在 UI 线程上照常响，且明显早于取词完成（修复前取词会把它一直压到结束）；
   - `SendCopyKeystroke()`（`Capture()` 的执行线程）不是 UI 线程；而闸口（前台名、管理员判定）与预热仍在 UI 线程；
   - `showPanel` 回调在 UI 线程、文字/来源正确、剪贴板已还原（`before`）、只发一次 Ctrl+C、只还原一次、没有托盘提示。
2. **`A_second_hotkey_while_a_capture_is_in_flight_is_ignored`**：连续两次热键只跑一次取词与一次面板回调（`Copies = 1`）。
3. **`A_throwing_capture_is_logged_and_does_not_crash_or_wedge_the_next_hotkey`**：`SendCopyKeystroke` 抛异常 → 一条 `LogEvent.TranslationFailed ... selection=1` 日志、托盘一声、无面板、进程不崩；`_capturing` 在 `finally` 放开，第二次热键照常取词弹面板。

`dotnet test Shiyu.sln -c Release --no-build`：Core **2819**、Windows **93**、App **214** 全绿。`dotnet build Shiyu.sln -c Release` 0 警告 0 错误；`dotnet build src/Shiyu.App -c Debug` 0 警告 0 错误。

## 探针

- `capture-panel`（`LatencyProbes.ProbeCapturePanel`）仍走同步 `TranslateSelectionFrom`，探针口径不变；构建 Debug 后由 `tools/probes/measure-capture-to-panel.ps1` 驱动（不在 `run-all` 白名单）。
- `run-all.ps1 -SkipCoexistence -Strict -Name "panel,panel-templates,interactions,recording"`：见 PR 正文的实测结果。

## 残余风险

1. **还原仍在后台完成后才弹面板**：取词到面板出现比原来晚 ~0–200 ms（还原重试最坏 1.85 s 时面板也相应晚出），但窗口不再冻结；用户输入不被阻塞。未拆分 `Capture()`（拆 Restore 风险高，不做）。
2. **拖选路径 `OnDragSelected` 未改**：`capture.CaptureDeferRestore` 仍在 UI 线程同步（正常 ~35 ms，无应答 ~631 ms、按住 1 s ~1095 ms）。它只在 `_capturing` 时被额外挡下；异步化涉及 `SelectionDebt`/徽标顺序，留后续 PR。
3. **取词期间并发第二次热键被忽略**（不排队）：最安全；用户需要连按两下时第二下要等第一回结束再按。
4. **`Capture()` 在后台对前台/剪贴板的时序**：等待修饰键、发 Ctrl+C、轮询剪贴板都仍在同一个后台线程上按原顺序执行；已确认 `Capture()` 不依赖 UI 线程（仅 Win32/Thread.Sleep）。UI 线程在取词期间仍处理消息，理论上别的窗口/热键/剪贴板写入可穿插；`ForegroundApplication.Current()`/`RunsElevated` 保留在按热键那一刻的 UI 线程上判定（与修复前同一时刻），`showPanel` 的 sourceApp 仍用当时的判定。
5. **`LatencyProbes` 同步口径**：`capture-panel` 测的是同步 `TranslateSelectionFrom` 的取词→面板时序，不覆盖 `Task.Run` 的线程池调度开销（实测调用返回 < 1 ms；面板出现受线程池调度影响 ±数 ms）。
