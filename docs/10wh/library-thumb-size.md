# 10WH · 管理窗 Library 缩略图按 DPI 行框宽解码（240px → 96/128px）

分支：`10wh/library-thumb-size`（基于 `master 7e7cc6b`；`CHANGELOG` 条目并入 `0.18.7-rc.1` 的「修复」段。
已 rebase 到含 #6 文件存在性缓存 / #10 批量动作 / #11 索引 / #4 只遍历已实现行 的 master）
范围：`src/Shiyu.App/LibraryWindow.xaml.cs`（`EntryItem.From` 可选 `thumbnailWidth`、`Append` 传 DPI 宽、
`Loaded`/`OnDpiChanged` 校正并重建；保留 master 上的 `fileProbe`/`FileExistenceCache` 参数与 `EntryItemCollection`）、
`tests/Shiyu.App.Tests/LibraryThumbnailWidthTests.cs`（17 个测试）。
**不改** `AppIconCache.Decode` 语义（仍每次新建冻结 `BitmapImage`，不加缓存）；**不改** `Thumbnail is not null`
语义（行高 56/72、`CopySelection` 图片判断、`ThumbnailVisibility`、`LibraryDetail`、探针断言全部原样）；
**不改** `LibraryDetail` 后备 480；**不做**惰性解码（第二轮方案 C，留后续）。

Impact: **Medium**（150% 屏 1000 图行缩略图内存 149.6→24.5 MiB ≈ **6.1×**；首屏/每页解码 ~1.3–1.7×）· Risk: **Low**

## 根因

- `LibraryWindow.Append`（`LibraryWindow.xaml.cs`）每页 100 行（`HistoryBrowser.cs` `pageSize=100`）每行
  `EntryItem.From(...)`；`From` 里 `AppIconCache.Decode(payload?.ThumbnailPng, pixelWidth: 240)` 在 UI 线程
  同步解码，结果存 `EntryItem.Thumbnail` 并留在 `_items`。滚动追加页也全部解码并保留；窗口复用
  （`ShowFor` → `ReloadOnReturn` → `Reload` → `Rebuild` → `Append`）把首页 100 行再解一遍。
- 行框在 `LibraryWindow.xaml:48-55` 是 `Border Width="64" Height="48"`（DIP），`Image Stretch=UniformToFill`。
  150% 屏上显示尺寸只有 96×72 屏幕像素：固定 240px 是 2.5× 线性 / 6.25× 像素面积；200% 屏是 128×96，
  240px 仍 1.875× 线性 / 3.5× 面积。
- `AppIconCache.Decode` 每次新建 `BitmapImage` + `MemoryStream`（无缓存，冻结），解码成本与保留的像素
  缓冲区都按 `DecodePixelWidth` 线性/平方增长。

## 做法

1. **`LibraryWindow.ThumbnailPixelWidth(dpiScale)`**（纯函数）：
   `Math.Max(1, (int)Math.Ceiling(64 * dpiScale))` → 100%→64、125%→80、150%→96、200%→128。
2. **`EntryItem.From(..., FileExistenceCache? fileProbe = null, int thumbnailWidth = EntryItem.DefaultThumbnailWidth)`**，
   `thumbnailWidth` 默认 `240`：
   - `BarProbes.cs:183,186` 等既有调用点不传参数，行为与探针断言完全不变（默认 240）。
   - `LibraryWindow.Append` 显式传 `_fileProbe, thumbnailWidth: _thumbnailWidth`（`Append` 内先取本地副本）：
     master 上 #6 的 `fileProbe` 参数与 `CanDrag` 语义原样保留。
   - `Thumbnail is not null` 语义原样：只要 `payload?.ThumbnailPng` 非空就会解出一张非空 `BitmapImage`，
     只是像素宽变了。行高（`LibraryList.cs:123`）、`CopySelection`（`:875`）、`ThumbnailVisibility`、
     `LibraryDetail.cs:92,569` 与 `LibraryLayoutProbes.cs:82,115,128`、`LibraryProbes.cs:37` 全部照旧。
   - rebase 合入 master 的 #10（`EntryItemCollection`、`DeleteMany`/`BumpUseMany` 等）与 #6（`CanDrag` 预计算、
     `_fileProbe`）改动，未改动它们的行为。
3. **DPI 时机**（PerMonitorV2，`app.manifest`）：
   - `_thumbnailWidth` 字段初值 240；构造函数里先用 `VisualTreeHelper.GetDpi(this).DpiScaleX` 校正一次
     （此时窗口未显示，PerMonitorV2 下 WPF 已按系统/主屏 DPI 返回，如 150%→1.5→96）。
   - `Loaded` 中再取一次实际 DPI 调 `UpdateThumbnailWidth`：宽度一致时不重建（本机 150% 屏构造时已是 96，
     不会二次解码）；若落在不同缩放的屏上则**按新宽度重建一次**（`RebuildPreservingSelection`，
     100 行可接受）。
   - `OnDpiChanged(oldDpi, newDpi)` override：窗口被拖到另一块缩放不同的屏时按 `newDpi.DpiScaleX` 校正，
     宽度变了且已有行就重建（选中尽量保留）。
   - 未显示窗口的测试/探针（如 `LibraryLayoutProbes` 先 `new` 再 `Show`）：构造时即按系统 DPI 解，
     `Show()` 后 `Loaded` 再校正；宽度相同不重复解。

未改 `AppIconCache.Decode`：仍每次新建 `BitmapImage` + `MemoryStream`、`DecodePixelWidth = pixelWidth`、
`Freeze()`；`pixelWidth=0` 保持原尺寸；空/坏 PNG 仍返回 null。

## 基准（Release，独立进程，`%TEMP%\10wh-libthumb-bench`；每进程只测一个宽度，避免前一轮私有内存残留）

方法：`EntryItem.From` 合成 1000 行图片条目（320×200 PNG 缩略图，与 memgc-2 同款），构造前/后
`GC.Collect(2, Forced, true, true)` + `WaitForPendingFinalizers` 再读 `Process.PrivateMemorySize64`；
私有内存为差值（含 WPF `BitmapImage` 包装、进程堆未立即归还；绝对差受进程布局影响，约 ±5%）。
`GC.GetTotalMemory(true)` 托管差恒为 ~0.95 MiB（WPF 位图是原生内存，不在托管堆）。

| 解码宽 | 场景 | 私有内存增量（1000 行） | 每行 | `GC.GetTotalMemory` | 1000 行 `From` 耗时 | 每行解码 |
|---|---|---:|---:|---:|---:|---:|
| **240px（改前）** | 当前固定值；150% 屏显示 96px | **149.6–151.8 MiB** | 153–155 KiB | 0.95 MiB | 391–393 ms | 0.35–0.39 ms |
| **96px（改后 150%）** | 本机 150% 屏实际值 | **24.5–26.1 MiB** | 25–27 KiB | 0.95 MiB | 289–309 ms | 0.25–0.31 ms |
| **128px（200% 屏）** | 200% 屏实际值 | **40.3–41.1 MiB** | 41–42 KiB | 0.95 MiB | 269–298 ms | 0.27–0.30 ms |
| **64px（100% 屏）** | 100% 屏实际值 | **12.6 MiB** | 12.9 KiB | 0.95 MiB | 241 ms | 0.24 ms |

- **150% 屏（本机）：149.6–151.8 → 24.5–26.1 MiB ≈ 5.8–6.2×（约 6.1×）**；与 memgc-2 的 155.5→20.05 MiB = 7.75× 同量级
  （差异来自进程布局/缩略图内容；本轮以独立进程实测为准，下表同）。
- **200% 屏：149.6–151.8 → 40.3–41.1 MiB ≈ 3.7×**；100% 屏：→12.6 MiB ≈ 11.9×。
- 首屏/每页 100 行：`EntryItem.From` 100 行中位 31.4 ms（240px）→ 24.0 ms（96px）= **1.3×**；
  `AppIconCache.Decode` 单张 0.35→0.25 ms。**诚实说明：这是内存 6× 级（不是 10×），解码时间只有 1.3× 级**——
  解码成本的大头是 PNG 解压/源解码 + WPF 位图包装，不是缩放像素数；取消 240→96 省的是保留的像素缓冲与一部分
  缩放/拷贝。
- 15 张可见行（150% 屏 96px）约 0.4 MiB；另 1000 行里 `_items` 的 `EntryItem`/字符串本身约 0.95 MiB。
- `items.Clear()` + 全 GC 后私有内存回落 +1.2 MiB（240px 进程）——说明增量确实是这些冻结位图，丢弃即回收。

## 测试

新增 `tests/Shiyu.App.Tests/LibraryThumbnailWidthTests.cs`（17 个用例）：

- `ThumbnailPixelWidth` 纯函数：100%→64、110%→71、125%→80、150%→96、175%→112、200%→128、250%→160，
  以及 0/负缩放仍 ≥1px。
- `EntryItem.From(..., thumbnailWidth: 96/128/64)`：得到 `PixelWidth == width`、`PixelHeight` 按比例、
  `IsFrozen`，`ThumbnailVisibility == Visible`、`Kind == Image && Thumbnail is not null`（行高 72 判据）仍成立；
  `DesignTokens.ListRowHeightImage > ListRowHeight`。
- 无 payload（文本行/无缩略图）：`Thumbnail == null`、`ThumbnailVisibility == Collapsed`。
- 默认参数（不传）：仍解 240px，`EntryItem.DefaultThumbnailWidth == 240`（`BarProbes` 等兼容）。
- `AppIconCache.Decode`：96/128/240 的 `PixelWidth`、冻结、null/空输入返回 null（语义未变）。
- 真实 `LibraryWindow`（STA，`StaHost`）：`Append` 用窗口 DPI 宽解码（本机 150% → 96）、
  `UpdateThumbnailWidth(2.0/1.5/1.0)` 分别重解为 128/96/64、同宽度不重建（同一 `EntryItem` 实例）、
  每行 `ThumbnailVisibility == Visible`。

## 验证

- rebase 前（基线 `e0c8ec2`）：`dotnet build Shiyu.sln -c Release` 0 警告 0 错误；`dotnet test Shiyu.sln -c Release --no-build`
  Core 2819 / Windows 93 / App 228 全绿；探针 `library-layout,library,library-ai,interactions,recording` PASS 116 / FAIL 0 / SKIP 0。
- rebase 后（基线 `origin/master 7e7cc6b`，含 #6/#10/#11/#4）：
  - `dotnet build Shiyu.sln -c Release`：**0 错误**；1 个警告为 master 既有 `tests/Shiyu.Core.Tests/ImageEntryTests.cs(418)`
    CS0649（`FailingPrepare.EncodeCalls` 字段未赋值，非本 PR 引入）。
  - `dotnet test Shiyu.sln -c Release --no-build`：Core **2971**、Windows **109**、App **247** 全绿（App 230 → 247 含本 PR 17 个）。
  - `dotnet build Shiyu.sln -c Debug`：0 错误（同上 1 个 master 既有警告）。
  - Debug 探针（Windows PowerShell 5.1，`tools\probes\run-all.ps1 -SkipCoexistence -Strict -Name "library-layout,library,interactions"`）：
    **PASS 52 / FAIL 0 / SKIP 0**（48s）。
- `MainWindow`/`LibraryProbes` 未改断言：`LibraryLayoutProbes.cs:82,115,128` 与 `LibraryProbes.cs:37` 只查
  `Thumbnail is not null`，96px 解码仍非空，探针未改动即通过。
- 静态检查（rebase 前跑）：`no-silent-catch.ps1`、`no-hardcoded-tokens.ps1`、`no-release-probes.ps1`、
  `scan-release-overrides.ps1` 全 clean。
- 静态检查：`no-silent-catch.ps1`、`no-hardcoded-tokens.ps1`、`no-release-probes.ps1`、`scan-release-overrides.ps1`。

## 残余风险 / 未做

1. **惰性解码未做**（第二轮方案 C，中风险）：每页 100 行仍然全量立即解码并留在 `_items`，滚动追加的所有页
   也都保留；本 PR 只把每张的像素/内存降到显示所需（~6×），极端 10000 图行仍是 ~250 MiB（96px）而不是
   ~2–3 MiB。彻底方案要 `HasThumbnail` 布尔 + 容器准备时解码 + 探针适配，留后续 PR。
2. **200% 屏宽 128px**：比 150% 的 96px 多（正确，避免糊），内存收益 3.7× 而非 6×；未实测 4K 屏/多屏混合
   缩放/拖动窗口跨屏切换（`OnDpiChanged` 路径只有单测 `UpdateThumbnailWidth` 覆盖，真机多屏未跑）。
3. **`EntryItem.From` 默认 240**：`BarProbes.cs:183,186` 等其它调用点/探针不传 `thumbnailWidth`，行为完全不变；
   `LibraryLayoutProbes`/`LibraryProbes` 只断言 `Thumbnail is not null`，不检查具体像素宽（已核对）。
4. **`LibraryDetail` 后备 480 未动**：详情原图缺失时仍用 480px 后备缩略图（独立路径，与行宽无关）。
5. **缩略图源仍为 240px 存储**（`WindowsClipboardImage.ThumbnailWidth = 240`，`EntryStore` 存 240 宽 PNG）：
   本 PR 只改列表显示解码宽；`LibraryDetail` 后备 480 仍从该 240px 源放大（现状，未改）。
6. **窗口复用/每次 `Reload` 仍重解首页 100 行**（现状）：现在每张 ~0.25 ms、100 行 ~24 ms（150% 屏 96px），
   比改前 ~31 ms 略快但没有消除重复解码；`ShowFor → ReloadOnReturn` 的重复解码留待惰性/缓存方案。
7. 私有内存数字受进程布局/缩略图内容影响（memgc-2 155.5 MiB vs 本轮 149.6–151.8 MiB）；`GC.GetTotalMemory`
   不含 WPF 原生位图内存，故以 `PrivateMemorySize64` 为主口径。
