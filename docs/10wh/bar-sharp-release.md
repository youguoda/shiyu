# 10WH · 窄条图片卡离屏释放 sharp 位图（B2）

分支：`10wh/bar-sharp-release`（基于 `master 7e7cc6b`，PR #14）。
改动：`src/Shiyu.App/BarCard.cs`（代次与释放状态）、`src/Shiyu.App/BarCards.cs`（`CardFor`/`RequestSharpImage`/兜底缩略图）、`src/Shiyu.App/BarCardViews.cs`（`ClearContainerForItemOverride` 回收时释放）、`tests/Shiyu.App.Tests/BarSharpReleaseTests.cs`（11 个回归测试）。

Impact: **High** · Risk: **Low**。不改显示语义、数据库结构、默认设置与 UI；只改离屏卡位图的持有时机与在途回调校验。

## 根因

- 窄条图片卡上屏时 `BarWindow.RequestSharpImage`（`BarCards.cs:213-250`）按屏幕像素解码原图后直接写 `card.IsSharp = true; card.Thumbnail = sharp;`（旧版 `:244-245`），而 `BarCard` 对象常驻 `_cards`/`_pinned`，直到列表重建才丢。
- 容器回收 `BarCardsList.ClearContainerForItemOverride`（`BarCardViews.cs:263-271`）只 `DetachCard()`（解除卡片属性订阅 + 分离 `ActionTray`），从不碰位图。一个会话把 44 张图各滚上屏一次后，44 张按屏幕像素解码的原图全部留在离屏的 `BarCard` 上。
- 实测（hunt3-mem，真实 `BarWindow` + 用户配置 edge-dock、71 条含 44 张真实尺寸图、240px 缩略图，`mem-3.md` §1.3）：
  - 开场：realized=6 / sharp=6 / **13.3 MiB** / privateDelta 87.3 MiB；
  - 滚过全部 44 张（663 ms）：**sharp=44/44、68.5 MiB、privateDelta 261.9 MiB**、realized=10；
  - 滚回顶部：realized=7，**sharpHeld 仍 44、68.5 MiB**、privateDelta 262.1 MiB；
  - 贴边收起（`DockCollapse`）后：仍 44/44、68.5 MiB（B3 未修，见下）；
  - 对照：只手工释放非 realized 64 张的 `Thumbnail/IsSharp/SharpRequested` + GC → **9.6 MiB（回收 60.9 MiB，7.1×）**。

## 改法

1. **`BarCard.cs`：代次 + 显式释放**
   - `SharpRequested` / `IsSharp` 改为 `private set`，只能经方法改状态。
   - `_sharpEpoch`：`BeginSharp()` 置 `SharpRequested=true`、`_sharpEpoch++` 并返回代次；`ReleaseSharp()` 也 `_sharpEpoch++` 且清 `SharpRequested=false`。后台结果只有 `AwaitsSharp(epoch)`（`SharpRequested && SharpEpoch == epoch`）才允许落进 `Thumbnail`（`LandSharp`/`LandThumbnail`）。
   - `ReleaseSharp()`：`IsSharp` 时清 `IsSharp=false; Thumbnail=null; SharpRequested=false` 并记 `_sharpReleased=true`，同时作废在途请求（迟到结果落不回来）。若 `IsSharp` 但没有存储缩略图可退回（`StoredThumbnailPng` 为空），**不释放**——宁可多占一点，也不让卡片重上屏时空着。
   - `StoredThumbnailPng`：建卡时带上存储的 240px 压缩 PNG 字节（44 张真实图合计约 1 MB，不是解码后的位图）。释放后重上屏先用它同步补回缩略图占位（`RestoreThumbnail`），再等 sharp 顶掉；sharp 解码失败（离屏期间原图过期/损坏）也退回它（`LandThumbnail`）。
   - 兼容 master 的 #6 改动：`HasOriginal` 保持可写带通知；`ReleaseSharp` 不动它。
2. **`BarCards.cs`：请求与回调防护**
   - `CardFor` 建卡时 `StoredThumbnailPng = thumbnailPng`（`entry_blobs` 已取到的那份字节）。
   - `RequestSharpImage(card)`：
     1. `card.SharpRequested || card.Kind != EntryKind.Image` → 返回。
     2. `card.NeedsThumbnailPlaceholder` → 同步补存储缩略图（一次 240px 解码，冻结位图）。
     3. `card.OriginalPath is not { } path || !card.HasOriginal` → 不排队（原图不在，缩略图就是最终画面）。
     4. `var epoch = card.BeginSharp();` 捕获 `_cardBackfills.Epoch` 与 `ImageBox()`，入 `_sharpening` 串行链。
   - 串行链任务：解码前检查 `!_cardBackfills.IsCurrent(generation) || card.SharpEpoch != epoch` → 跳过（列表已换 / 卡已滚出释放，省解码）。`DecodeToFit` 失败时在后台线程读一次存储缩略图（`AppIconCache.Decode` 结果冻结，跨线程安全），不新增 UI 线程读库。
   - `Dispatcher.BeginInvoke` 回调：先查 `_cardBackfills.IsCurrent(generation)`；`sharp` 非空走 `LandSharp(epoch, sharp)`（代次不再对就丢弃），否则 `LandThumbnail(epoch, fallback)`（只在仍等待、尚未 sharp 时落兜底缩略图）。
   - `DecodeToFit` 与文件预览（`RunBackfills`）路径**未改**，仍按宽度解码。
3. **`BarCardViews.cs`：回收时释放**
   - `BarCardsList.ClearContainerForItemOverride` 在 `DetachCard()` 之后：`if (item is BarCard released) released.ReleaseSharp();`。
   - `DetachCard()` 的订阅/托盘分离、`ActionTray`/`RowKeyBadge`/`HandoverText` 数据变更流程、master 的 `RebuildsTray(HasOriginal)` 均不变。

**未做（后续 PR）**：
- **B1 按框裁切**：`DecodeToFit` 仍只按宽度解码（`CardImageFit.DecodeWidth`），没有加独立 `SharpImage` 字段/`ImageCardBody` 绑定改动。真实 44 张图是与框裁切的 2.7× 差异（单张手机图 10×、长图 28.9×）留待 B1。
- **B3 贴边收起绕过轻量**：`Dismiss` 的 Docked 分支仍直接 `DockCollapse(); return;`，不进 `EnterLightweight`；但本 PR 后已回收卡的 sharp 位图早已释放，收起后 `sharpHeld` 只剩当前 realized 的 ~7 张（~9.6 MiB），不再是 68.5 MiB。`_cards` 对象本身与页面仍常驻；修 `DockExpand` 重载的 B3 留后续。

## 基准（Release，真实 `BarWindow`，与 `mem-3.md` 同场景）

环境：**本机交互桌面**、Release 构建；独立基准工程 `%TEMP%\10wh-bar-sharp-bench`（`AssemblyName=Shiyu.App.Tests`，引用当前工作树的 `Shiyu.Core/Windows/App`，`Program.cs` 沿用 hunt3-mem 的 `bar` / `bar-release` 场景：71 条含 44 张真实用户尺寸图、240px 缩略图、edge-dock 用户配置 `BarPinned=true, BarEdgeDock=true, BarTop=0, BarWidth=554, BarHeight=800, BarImageHeight=120, LightweightWhenHidden=true`）。原始日志：`run-bar-after.log`、`run-bar-after2.log`、`run-bar-release-after.log`（before 日志见 `%TEMP%\10wh-r3-mem-bench\run-bar.log`）。

| 阶段 | before（`e0c8ec2`） | after（本 PR） |
|---|---|---|
| show+settle（realized=6） | sharp=6、13.3 MiB、privateDelta 87.3 MiB | sharp=6、13.3 MiB、privateDelta 83.7–83.9 MiB |
| 滚完 44 张图 | **sharp=44/44、68.5 MiB**、privateDelta 261.9 MiB | **sharp=0/44、0.0 MiB**（滚过的卡离屏即释放；此刻视口外无 sharp 常驻）、privateDelta 152–154 MiB |
| 滚回顶部（realized=7） | **sharpHeld=44、68.5 MiB**、privateDelta 262.1 MiB | **sharpHeld=7、9.6 MiB**、privateDelta 148.8–161.9 MiB |
| 贴边收起后（B3 未修） | sharpHeld=44、68.5 MiB、privateDelta 262.0 MiB | **sharpHeld=7、9.6 MiB**、privateDelta 149.1–162.0 MiB |
| 再手工释放非 realized 64 张 + GC（模拟旧方案） | 9.6 MiB（回收 60.9 MiB） | 9.6 MiB（回收 0.0 MiB——已无可回收） |

- **回顶常驻：68.5 → 9.6 MiB = 7.1×**（回收 58.9 MiB）；privateDelta 262.1 → 148.8–161.9 MiB（约 −100 MiB，含部分堆未立即归还）。
- 对照 `bar-release`（pinned 不贴边、`Dismiss` 进轻量）：before 与 after 均 0 卡 0 MiB，未改其语义。
- 滚过 44 张耗时：before 663 ms、after 868–1054 ms（多出的 ~200–400 ms 是 44 张卡离屏释放 + 重上屏重解的开销与检查；相对滚动总时长属后台串行解码，UI 不阻塞）。
- 说明：after 的「滚完 44 张」一行 sharp 计数不是 0 是因为每个 `ScrollIntoView` 只让当前卡/邻居在视口，前一张容器已回收；真实屏幕上同时 realized 的 6–10 张仍是 sharp（14–35 MiB 量级，见回顶 7 张 9.6 MiB），离屏全部释放。

## 回归测试（`tests/Shiyu.App.Tests/BarSharpReleaseTests.cs`，11 个）

- `Releasing_a_card_drops_its_sharp_bitmap_and_a_new_request_gets_a_new_epoch`
- `Releasing_a_card_with_only_its_thumbnail_keeps_the_thumbnail`
- `A_card_without_a_stored_thumbnail_keeps_its_sharp_bitmap_on_release`
- `A_failed_original_decode_falls_back_to_the_stored_thumbnail_without_marking_sharp`
- `Recycling_a_container_releases_the_card_sharp_bitmap`（反射调用 `BarCardsList.ClearContainerForItemOverride`，验证释放被回收卡、其余卡不受影响、非图片卡与重复回收幂等）
- `Requesting_a_sharp_image_decodes_at_screen_pixels_and_re_requesting_after_release_decodes_again`（真实 `BarWindow.RequestSharpImage`：解码宽度=`CardImageFit.DecodeWidth`、释放后重入视口先补 320px 缩略图再重解）
- `A_released_card_never_receives_the_in_flight_decode_that_was_already_queued`
- `A_failed_sharp_decode_restores_the_stored_thumbnail_instead_of_a_blank_card`
- `A_released_card_whose_original_expired_restores_the_thumbnail_when_it_returns_to_view`
- `Requesting_a_sharp_image_for_a_card_without_a_stored_thumbnail_simply_queues`
- `Skipping_the_sharp_request_leaves_the_card_untouched`

测试用 `BarCardLayoutTests` 同款 `StaHost` + `NoInput`（不碰剪贴板/输入、不开窗口）。

## 验证

- `dotnet build Shiyu.sln -c Release`：0 错误；唯一 1 警告是 master 既有 `tests/Shiyu.Core.Tests/ImageEntryTests.cs:418` CS0649（`FailingPrepare.EncodeCalls` 只读不写），与本 PR 无关；`src/Shiyu.App` 0 警告 0 错误。
- `dotnet test Shiyu.sln -c Release --no-build`：Core **2971** / Windows **109** / App **241** 全绿（App 含新增 11）。
- Debug：`dotnet build src/Shiyu.App/Shiyu.App.csproj -c Debug` 0 警告 0 错误。
- Windows PowerShell 5.1：`powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools\probes\run-all.ps1 -SkipCoexistence -Strict -Name "bar-sharp,bar-newest,preview-image,preview-decode-cost,preview-churn,preview-workbench-local,interactions,recording"` → **TOTAL: PASS 134 / FAIL 0 / SKIP 0**（93 s）。
  - `flow:bar-sharp-originals` PASS（640×640、900×300 解码 576 px，asked=576，box=507 px，sharp=True）
  - `flow:bar-sharp-fills-screen` PASS（576 px decoded for a 507 px box）
  - `flow:bar-sharp-expired` PASS（800×500 原图被删，decoded=320 缩略图，sharp=False）
  - `bar-newest` 全部 5 个检查 PASS、`preview-image` 4 个 PASS、`preview-decode-cost` 3 个 PASS、`preview-churn` 4 个 PASS、`preview-workbench-local` 与 `interactions`、`recording` 全部 PASS。

## 残余风险

- **重复解码**：同一张卡反复滚出/滚入会重复解一次 sharp（后台 2–30 ms、串行链）；不做 LRU/缓存，内存优先。
- **离屏卡 `Thumbnail=null`**：卡片上屏时容器 realized → `PrepareTray` → `RequestSharpImage` 先同步补存储缩略图（320px PNG 解一次）再排 sharp；预览 `PreviewWindow.Fill`（`PreviewWindow.xaml.cs:1419`）用 `card.Thumbnail` 做占位，若卡片恰好被离屏释放且预览就在这时打开（键盘选中或 `VisibleRows` 中的卡），占位可能短暂为空，直到 `LoadOriginalBehind` 解码原图（原图在时 50–200 ms；原图不在时为空占位）。已验证 `Fill` 在 `Thumbnail=null` 时仍走 `LoadOriginalBehind` 路径。触发窗口极短（预览悬停/选中都要求卡在视口内，容器 realized 的卡不会被释放；只有刚滚出又立刻被键盘选中/预览的瞬时情形）。
- **B3 未修**：贴边 `Dismiss` 仍不进轻量，`_cards` 对象与 `_browser` 页常驻（sharp 位图因 B2 已释放，回顶仅 ~9.6 MiB）。后续 PR 给 `DockExpand` 补 `LoadForShow` 并让贴边收起走 `EnterLightweight`。
- **B1 未做**：按宽度解码仍浪费高图/长图（单张 10–29×），44 张聚合 2.7× 差异留给后续 PR；需独立 `SharpImage` 字段以保 `PreviewWindow.Fill` 与拖出用整图 `Thumbnail`。
- 未测 8 小时长驻；未在 200% 混合缩放多屏实机复测。
