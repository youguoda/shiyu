# 10WH · 定期备份的目录枚举移到后台线程（实现与验证）

分支：`10wh/auto-backup`（基于 `master 7e7cc6b`，0.18.7-rc.1）  
改动：

- `src/Shiyu.App/AutoBackupModule.cs`
  - 新增 `public static Task<string> DescribeAsync(AppSettings settings, CancellationToken cancel = default)`：`Task.Run` 里调用原有 `Describe`（`TryList` → `Directory.EnumerateFiles(folder, "*.shiyubk")`），结果文案与同步版逐字一致；枚举前/后各检查一次取消（系统枚举调用来不及中断，但取消后结果不再交付）。
  - 保留 `public static string Describe(AppSettings)` 原样，供测试/兼容调用。
  - `RunIfDue` 改为 `async void`：先同步读 `AutoBackupEnabled`/`AutoBackupFolder`（不碰 IO），再 `await IsDueAsync(folder, lastFailure, DateTime.Now)`；`IsDueAsync` 把 `TryList` + `AutoBackupSchedule.IsDue` 放在 `Task.Run` 里，`_lastFailure` 先快照到局部变量传入；到点仍 `_ = RunAsync(manual: false)`；`async void` 外层兜 `catch (Exception)` 记 `AutoBackupFailed`（`schedule=1`），不逃逸成进程级崩溃（O-05）。
  - 新增 `internal static Func<string, IEnumerable<string>> ListFolder` 测试接缝（默认直通 `Directory.EnumerateFiles`），由 `AsyncLocal<T>` 承载，随 `Task.Run` 上下文流进后台枚举，并行测试互不干扰。
  - `Backup` 内部原有的 `TryList` 仍在 `Task.Run` 的后台线程上，未动；`BackupArchive.Export`/加密/导入/修剪逻辑一字未改。
- `src/Shiyu.App/AutoBackupRow.cs`
  - `Refresh` 仍同步更新 `folderText`、`lockText`、`runNow.IsEnabled`（不碰 IO），不再同步调用 `Describe`；改为递增版本号、取消上一次枚举的 `CancellationTokenSource`，`await AutoBackupModule.DescribeAsync(...)` 回 UI 后按版本号/取消标记判断是否回填 `statusText`。
  - 有文件夹且统计未回填时，状态行显示「正在查看文件夹…」；没选文件夹仍是「还没选文件夹。」；`running` 时仍是「正在备份…」；`outcome` 仍拼在状态最前面。
  - `Loaded` 置 `attached = true` 并订阅 `module.Finished`（`OnFinished` 仍 `Dispatcher.BeginInvoke(Refresh)`）；`Unloaded` 置 `attached = false`、取消并作废当前枚举、退订；`Refresh` 在未上屏时直接返回，避免下屏后回写已卸载行。
  - 异常兜底：`DescribeAsync` 的意外记 `BackupOperationFailed`（`describe=1`），状态行按「现在读不了这个文件夹（移动硬盘没插？没有权限？）。」收尾，不会一直停在「正在查看文件夹…」。

## 问题

- `AutoBackupRow.Build` 里 `panel.Loaded += Refresh`（`AutoBackupRow.cs`）同步调 `AutoBackupModule.Describe` → `TryList` → `Directory.EnumerateFiles(folder, "*.shiyubk")`。`Describe` 只看 `folder.Length > 0`、不看 `AutoBackupEnabled`；该行即使被 `ApplyParentVisibility` 隐藏（Collapsed 仍在树里，`Loaded` 照发）也会执行。`Save`/`AfterFinished` 也调 `Refresh`。
- `AutoBackupModule.Start` 的 `DispatcherTimer`（2 分钟后每 1 小时）`Tick` → `RunIfDue()` 在 UI 线程 `TryList`；坏路径下每小时 UI 线程卡一次。
- `runNow.Click` 的 `await module.RunAsync(manual: true)` 回 UI 后 `Refresh()` 又会同步 `Describe` 一次。
- 本地空/小目录为亚毫秒；UNC / 断网盘 / OneDrive 占位 / 休眠盘上 `Directory.EnumerateFiles` 可等 SMB 超时数秒到数十秒（**潜在卡顿，未在真实 UNC 上实测**）。

## 改法要点

| 点 | 之前（UI 线程） | 之后 |
|---|---|---|
| 设置行 `Loaded`/`Refresh` 目录统计 | 同步 `Describe` | `DescribeAsync` 后台枚举；UI 先显示「正在查看文件夹…」，回填后显示「上次：… · 文件夹里有 N 份。」/「还没备份过。」/「现在读不了这个文件夹（移动硬盘没插？没有权限？）。」 |
| 每小时定时检查 `RunIfDue` | 同步 `TryList` + `IsDue` | `await IsDueAsync`（`Task.Run`）；到点照旧 `RunAsync(manual: false)` |
| 旧结果覆盖新状态 | — | 每次 `Refresh` 递增版本号并取消旧 CTS；回填前比对版本号与取消标记 |
| 卸载后回写 | — | `Unloaded` 置 `attached=false`、取消枚举并作废版本；`Refresh` 未上屏直接返回 |
| `Describe` 同步版本 | 唯一实现 | 原样保留，`DescribeAsync` 复用它 |
| `Finished` 事件 / `_running` 防重入 / `outcome` / 失败提示 | 原语义 | 原样保留 |

## 前后 / 验证

- 用 `AutoBackupModule.ListFolder` 接缝模拟**慢目录**（`ListFolder` 在 `ManualResetEventSlim` 上阻塞，最长 10 s）：
  - `DescribeAsync` 在调用线程立即返回（测试断言 <500 ms，实测 ~0–1 ms），枚举发生在另一线程，`DescribeAsync` 任务在放行前保持未完成；放行后返回正确文案。
  - `AutoBackupRow` 的 `Loaded` 回调立即返回（断言 <500 ms，实测约 0–1 ms；整个测试用例含断言约 12 ms，而 `ListFolder` 若在 UI 线程阻塞会卡满 10 s）；状态行先为「正在查看文件夹…」，放行后回填「上次：1月1日 12:00 · 文件夹里有 1 份。」；UI 线程在等待期间可正常处理 Dispatcher（`PumpUntil` 持续调度定时器）。
  - `Unloaded` 后迟到的第一次结果不回写（状态保持「正在查看文件夹…」）；另一行看另一个文件夹时，迟到的旧结果不会盖掉新结果（版本号 + 取消）。
  - 取消：`DescribeAsync` 传 `CancellationToken`，取消后以 `OperationCanceledException` 收场、不交付结果。
  - `IsDueAsync` 在另一线程枚举；新备份 7 天内不到期、超过 7 天到期；文件夹读不了按「一份都没有」处理；`lastFailure` 2 小时内不到期、24 小时后到期。
  - 同步 `Describe` 对本地空目录/有备份目录/不存在目录/`ListFolder` 抛 `UnauthorizedAccessException` 的文案与之前逐字一致，不抛异常。
- 普通本地目录的 `DescribeAsync` 额外只有一次 `Task.Run` 调度（亚毫秒级），设置行状态文案稍后（通常 <1 ms）出现。
- **未在真实 UNC / 断网盘 / OneDrive 占位 / 休眠盘上实测**；慢目录是用 `ListFolder` 接缝模拟的阻塞，证明调用方不在 UI 线程枚举，不替代真实 SMB 超时复测。

## 测试

新增 `tests/Shiyu.App.Tests/AutoBackupOffThreadTests.cs`（7 个用例，全部在 `StaHost` 的 STA 线程上跑，不启动桌面、不碰真实 UNC）：

1. `DescribeAsync_returns_folder_state_or_could_not_read_without_throwing`
2. `DescribeAsync_runs_the_enumeration_off_the_calling_thread_and_returns_before_it_finishes`
3. `DescribeAsync_stops_reporting_after_cancellation`
4. `IsDueAsync_checks_the_folder_off_the_calling_thread`
5. `Refresh_updates_folder_password_and_button_without_reading_the_folder`
6. `Loaded_does_not_block_on_a_slow_folder_and_backfills_the_status_text`
7. `An_unloaded_row_drops_a_late_folder_result_and_a_newer_refresh_wins`

原有 `tests/Shiyu.Core.Tests/AutoBackupScheduleTests.cs` 9 项与 `tests/Shiyu.Core.Tests/BackupTests`、`SettingsBindingsTests` 等保持通过。

## 边界与残余风险

- `AutoBackupRow` 的目录统计文案现在**异步稍后到达**（先显示「正在查看文件夹…」）；`folderText`/`lockText`/`runNow.IsEnabled` 仍在 `Refresh` 里同步更新。
- 真实 SMB/UNC 调用本身不可取消：`Unloaded`/换文件夹时取消只是不交付结果，后台线程仍会等系统调用返回（一次性短任务，不占 UI 线程）。
- `AutoBackupEnabled=false` 时状态行仍会读文件夹（与之前一致），只是改到后台。
- `Backup` 内部 `TryList` 本就在 `Task.Run` 里，未动；`AutoBackupSchedule` 逻辑未动；`BackupArchive`/加密/导出未动；设置窗其它行未动。
- 未在真实 UNC/断网盘/同步盘/休眠盘上实测，慢目录卡顿数字为模拟阻塞下的调用方线程隔离验证。
- `ListFolder` 是 `internal` 测试接缝（`AsyncLocal`），产品 Release 中默认直通 `Directory.EnumerateFiles`；`no-silent-catch`、`no-release-probes`、`scan-release-overrides` 静态检查保持 clean。
