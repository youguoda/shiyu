# 10WH (10x Win Hunt) · 图片原图存在性走缓存（O-36 补漏）

## 一句话

O-36 的 `FileExistenceCache` + `FileStatusBatch` 只修了 `EntryKind.Files` 与预览解码；
**图片原图 `Entry.HasOriginal` 仍是裸 `File.Exists`**，在窄条呼出、悬停动作、预览标题、
历史列表拖拽这些 UI 热路径上逐条触盘。本 PR 把这些热路径改读共享缓存（未知按「在」渲染，
后台批量探测回填并原地修正卡片/标题/拖拽标志），用户显式的一次性动作仍保留真实检查。

- 评审出处：`.scratch/10wh/static-2.md` S2；SMB 实测日志 `%TEMP%\10wh-static2-smbtest`
- 分支：`10wh/image-existence`（基于 `e0c8ec2`）

## 根因

`Entry.HasOriginal`（`src/Shiyu.Core/Entry.cs:121`）是 `File.Exists(path)` 的直接封装，
调用点全在 UI 线程或后台任务之前：

| 位置 | 触发频率 | 之前 |
| --- | --- | --- |
| `BarCards.cs` `CardFor`（原 `:112`） | 每张图片卡、每次呼出 / 翻页 | UI 线程 `File.Exists` |
| `PreviewWindow.xaml.cs` `Fill`（原 `:1367`） | 每次悬停 / 换卡 | UI 线程 `File.Exists` |
| `LibraryDetail.cs` `FillDetailImage`（原 `:251`） | 每次选中 / 换卡、`Task.Run` 之前 | UI 线程 `File.Exists` |
| `LibraryWindow.xaml.cs` `EntryItem.CanDrag`（原 `:1341`） | `OnListMouseMove` **每次鼠标移动** | UI 线程 `File.Exists` |

本机实测（不可达 SMB 主机 `\\10.255.255.1\share\a.png`）：`File.Exists` 阻塞 **> 6 s**
（Windows SMB 超时）；`\\127.0.0.1\不存在共享` 6 ms 快速失败；`FileExistenceCache.Lookup`
命中约 **0.23 µs**。一页 20 张图卡在离线 UNC 上一次呼出 = 20 × 数秒（分钟级），
缓存命中后是毫秒级。

**触发条件（诚实口径）**：用户把数据目录/原图放在 NAS、映射盘、休眠移动硬盘、或
OneDrive 占位目录。普通本机 NVMe 上 `File.Exists` 约 0.1–0.5 ms/次，20 张图 ~几 ms，
**不构成 10×**；O-36 明确的离线 UNC / 慢盘场景下单点 10⁴×、整窗 10–100×+。

## 改法

保持 `Entry.HasOriginal` 的公开语义与 `FileEntries.Alive` 不变（显式动作仍用真实检查），
只改 UI 热路径：

1. **窄条卡片**（`BarCards.cs` / `BarCard.cs` / `BarCardViews.cs`）
   - `CardFor` 不再调用 `entry.HasOriginal`；图片条目的 `OriginalPath` 交给
     `FileStatusBatch.Read(path)`：命中缓存用 verdict，未命中登记后台探测并**按「在」渲染**
     （`HasOriginal = path 非空 && verdict?.Exists != false`）。
   - `BarCard.HasOriginal` 从 `init` 改为带 `PropertyChanged` 的可写属性；
     `PatchExistence` 在后台 verdict 回来后把图片卡的 `HasOriginal` 原地改成
     `verdict.Exists`（不再只处理 `EntryKind.Files`）。
   - `BarCardContainer.OnCardChanged` 收到 `HasOriginal` 变化时重配托盘（`PrepareTray`），
     动作可用性（`ActionsFor` 的 open/locate 等）与鼠标拖出（`RequestSharpImage`）随之更新。
2. **预览窗**（`PreviewWindow.xaml.cs`）
   - `Fill` 不再同步 `File.Exists`，标题「原图已不在，这是缩略图」改由 `card.HasOriginal`
     （来自缓存/回填）决定，未知按「在」显示。
   - `LoadOriginalBehind` 本就是后台 `File.Exists` 并 `_fileProbe.Record`；现在 verdict
     回到 UI 后写入 `card.HasOriginal` 并刷新标题；缓存已有新鲜 `Exists:false` 时直接跳过
     重复探测并显示说明。
3. **历史详情**（`LibraryDetail.cs`）
   - `FillDetailImage` 的 `entry.HasOriginal` 挪进 `Task.Run`：后台 `File.Exists` 后
     `probe.Record(path, ...)` 并决定是否解码原图；UI 线程零触盘。
     `LibraryWindow` 新增可选构造参数 `FileExistenceCache? fileProbe = null`，
     `LibraryModule` 传入 `shell.FileProbe` 共享实例（现有构造调用/探针兼容）。
4. **历史列表拖出**（`LibraryWindow.xaml.cs`）
   - `EntryItem.CanDrag` 从 computed property 改为 `init` 布尔：`EntryItem.From` 按
     `fileProbe?.Lookup(path)?.Exists != false` 赋值（未知按「在」，允许拖）。
   - `OnListMouseMove` 读 `item.CanDrag` 并在内存里复查 `_fileProbe.Lookup`：
     命中 `Exists:false` 时直接不拖（不触盘）；缓存**未知**时（首次拖拽）做**一次**
     真实 `File.Exists`、`Record` 写回缓存——文件在才 `DoDragDrop`，文件已丢失则
     提示「原图已不在，无法拖出。」而不是发起一次空拖放。每次鼠标移动仍不触盘：
     只有真正开始拖拽（左键按下+移动）才会走到那一次检查。
5. **保留真实检查的显式一次性动作**（取舍）
   - `BarInteractions.PasteEntryTo` 贴图前、`WriteCard` 复制图片、`OnCardMouseMove`
     拖出原图、`RunWorkbenchAction` copy-image、打开/定位：仍保留真实
     `File.Exists` / `FileEntries.Alive`，因为它们是用户明确的一次性动作，需要准确结果
     （UNC 上最多一次数秒，用户已主动触发，不是每卡/每帧）。
   - `OcrModule` 在后台线程，保留；`Entry.HasOriginal` 保留，仅加注释提醒热路径走缓存。
6. **测试**：`tests/Shiyu.App.Tests/FileProbeWiringTests.cs`（9 项，StaHost + 纯逻辑）覆盖：
   - `EntryItem.CanDrag` 三态：缓存未知→true、`Exists:true`→true、`Exists:false`→false、
     `Invalidate` 后回到 true；无路径/文本条目→false。
   - `BarCard.HasOriginal` 变更通知：true→false 发一次 `HasOriginal`，重复赋值静默。
   - `BarCardContainer.RebuildsTray`：`HasOriginal`/`ProtectionVisibility` 触发、其余不触发；
     并驱动真实 `ActionTray.Configure`+`Open` 验证原图在时托盘含「打开/定位」、翻成
     `HasOriginal=false` 重配后不再含而仍有「复制」。
   - `BarWindow.ActionsFor`：`HasOriginal` true→false 后 `open`/`locate` 消失、`copy` 保留。
   - `PreviewWindow.KindHeader` 与 `ApplyOriginalVerdict`：`Exists:false` 标题变
     「… · 原图已不在，这是缩略图」，`Exists:true` 还原；非图片条目永不带该注记。
   - `FileExistenceCache` 既有语义测试不动。

## 缓存回填语义

- **未知按「在」**：首次渲染不等盘；`FileStatusBatch.Read` 把 miss 加入 `_missing`，
  `Resolve` 用 `Task.Run` 批量 `File.Exists`/`Directory.Exists` → `cache.Record` →
  `Dispatcher.BeginInvoke` 且 `gate.IsCurrent` 才 `PatchExistence`。列表重建/换页会
  `_cardBackfills.Invalidate()`，迟到结果不会落到新列表。
- **同一路径共享**：`shell.FileProbe` 由 `BarWindow`、`PreviewWindow`、`LibraryWindow`
  共用；一个视图探过的 verdict，另一个视图直接命中。
- **TTL 15s 不变**；过期后重新走后台探测，UI 仍不会等待。

## 验证

| 项 | 结果 |
| --- | --- |
| `dotnet build Shiyu.sln -c Release` | 0 警告 0 错误 |
| `dotnet test Shiyu.sln -c Release --no-build` | Core 2819 / App 220 / Windows 93 全绿 |
| `dotnet build src/Shiyu.App -c Debug` + App 测试 | 0 警告 0 错误；App 224 全绿（含新 9 项） |
| 静态检查 `no-silent-catch` / `no-hardcoded-tokens` / `scan-release-overrides` | 全 clean |
| 探针（收窄集）`-Name "library-layout,library,library-ai,interactions,recording,bar-sharp,bar-newest,preview-decode-cost,preview-churn"` | **PASS 150 / FAIL 0 / SKIP 0**（96s） |
| 探针（硬化后广集）`-Name "bar-sharp,bar-newest,preview-image,preview-decode-cost,preview-churn,library-layout,library,library-ai,interactions,recording,shortcuts"` | **PASS 184 / FAIL 0 / SKIP 0**（109s）；含 `preview-image`（原图锐化/无退回缩略图/0 seam）与 `shortcuts` |

探针命令（Debug 构建，隔离数据目录由探针脚本自建在 `%TEMP%\shiyu-probe-run`）：

```powershell
dotnet build src\Shiyu.App\Shiyu.App.csproj -c Debug
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools\probes\run-all.ps1 `
  -SkipCoexistence -Strict -Name "library-layout,library,library-ai,interactions,recording,bar-sharp,bar-newest,preview-decode-cost,preview-churn"
```

SMB 阻塞复现命令（引用 `.scratch/10wh/static-2.md` §3，项目在 `%TEMP%\10wh-static2-smbtest`）：

```powershell
dotnet run --project "$env:TEMP\10wh-static2-smbtest" -c Release
# \\10.255.255.1\share\a.png -> BLOCKED >6000ms
# \\127.0.0.1\nonexistent-share\a.png -> False in 6ms
```

**本机 NVMe 不构成 10×**；本 PR 的证据是代码路径 + SMB 阻塞实测 + 缓存命中 0.23 µs，
不是本机端到端倍数。

## 残余风险

- **未知按「在」的短暂窗口**：缓存无 verdict 时，图片卡/预览/详情先按「在」渲染，
  后台探测到 `Exists:false` 后才改写 `HasOriginal`、托盘的 open/locate、预览标题。
  窗口通常是一次后台探测（毫秒级本地盘；慢盘上到探测落地为止）；不阻塞 UI。
- **显式动作仍真实检查**：`PasteEntryTo` / `WriteCard` / 拖出原图 / copy-image 在
  离线 UNC 上仍可能各阻塞一次 SMB 超时（用户主动触发、一次性，非热路径）。
- **历史列表拖出**：`CanDrag` 在缓存未知时为 true（列表构建不触盘）；真正开始拖拽
  时缓存未知会做一次真实 `File.Exists` 并写回缓存——丢失则提示「原图已不在，无法
  拖出。」。慢盘上这一次（且仅首次）可能等一次 SMB 超时，但不再每鼠标移动都查。
- **托盘/标题回填**：`HasOriginal` 变化经 `BarCardContainer.OnCardChanged`（已测
  `RebuildsTray`）触发 `PrepareTray` 重建按钮；预览标题经 `ApplyOriginalVerdict`
  同步更新（均已由 `FileProbeWiringTests` 钉住）。
- **未覆盖**：`OcrModule`（后台线程）、`BackupArchive`/导出（后台/一次性）、
  探针自身的 `File.Exists` 断言；`FileExistenceCache` 的 TTL/容量策略未改（另案）。
- `LibraryWindow` 探针构造不传 `fileProbe` 时自建独立缓存（与现状一致，测试/探针兼容）。
