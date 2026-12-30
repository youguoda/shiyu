# 10WH · 窄条图片缩略图只在卡片上屏时解码（B-IMG，stacked on #14）

分支：`10wh/bar-lazy-thumbs`（基于 `origin/10wh/bar-sharp-release` 782dbe7，即 **PR #14**；stacked on #14，不基于 master 单独合并）。
改动：`src/Shiyu.Core/EntryStore.cs`（新增 `ThumbnailIds` 轻量查询）、`src/Shiyu.App/BarCard.cs`（`HasStoredThumbnail` / 可写 `StoredThumbnailPng` / 释放语义）、`src/Shiyu.App/BarCards.cs`（`BindPage`/`CardFor`/`RunBackfills`/`EnsureThumbnail`/`RequestSharpImage`）、`src/Shiyu.App/BarPreview.cs`（预览前补占位）、`src/Shiyu.App/BarProbes.cs`（`preview-image` 先滚入视口、`bar-newest` 的 `CardFor` 调用点）、`tests/Shiyu.App.Tests/BarSharpReleaseTests.cs`（2 条因语义变化更新）、`tests/Shiyu.App.Tests/BarLazyThumbnailTests.cs`（新增 5 条）。

Impact: **Medium/High** · Risk: **Low**。不改显示语义、数据库结构、默认设置与 UI；只改 240px 缩略图的解码时机与位图/压缩字节的持有时机。本 PR 与 #14 的关系：**#14 已把「sharp 原图」改成 realized 时解码、离屏回收时释放；本 PR 把剩下的「整页 240px 缩略图」这一层也改成 realized 时按需解码、离屏回收时释放**，两者叠加后窄条图片卡任何一层位图都不再整页常驻。

## 根因

- `BarCards.BindPage`（`BarCards.cs:382-410`）对一页 `HistoryBrowser` 默认 100 条全部 `CardFor`；`CardFor` 把每个图片条目的 `ThumbnailPng`（来自 `_store.BlobsOf` 整页读出的 `entry_blobs.thumbnail`）放进 `_pendingBackfills`。
- `RunBackfills`（`BarCards.cs:428-472`）在 `Task.Run` 里把整页 100 张 240px 缩略图全部 `AppIconCache.Decode(png, 0)` 解码，并逐张 `Dispatcher.BeginInvoke` 写 `card.Thumbnail`，**不管该行是否 realized**。
- 实测（hunt4-lazy-thumbs `eager-decode-4.md` §1，100 图片页 554×800，realized=6）：整页 100 次解码 **44.9 ms / 14.54 MiB 逻辑位图 / 100 次 Dispatcher 回调**；本页位图合计 17.04 MiB 落在 100 张卡上。只解 realized 6 张：**1.9 ms / 0.94 MiB / 6 次回调**（~18–22×）。
- `#14`（PR #14）已为 sharp 原图做了「realized 解码 + 容器回收释放 + 代次校验 + 迟到不复活 + 失败退存储缩略图」，但 240px 缩略图这一层仍在绑定整页时急切解码，且 100 张缩略图位图常驻 `BarCard.Thumbnail`，压缩字节也整页读入。

## 改法

1. **`EntryStore.ThumbnailIds(IReadOnlyCollection<long> ids)`**：一次 SQL `SELECT entry_id FROM entry_blobs WHERE entry_id IN (...) AND thumbnail IS NOT NULL AND length(thumbnail) > 0`，参数化 `$id0..`；空集合直接返回空集；在 `_gate` 下执行。`length()` 读记录头，不碰存 PNG 的溢出页；空 blob 视为无缩略图（与 `AppIconCache.Decode` 对空数组返回 null 一致）。`BindPage` 只查该页图片 id 的「有没有缩略图」（一次主键级查询、不读 blob 字节）。
2. **`BarCard.cs`**：
   - 新增 `internal bool HasStoredThumbnail { get; set; }`（建卡时由 `ThumbnailIds` 结果设置；`StoredThumbnailPng` 被赋非空值时也自动置真，兼容旧测试/手工卡）。
   - `StoredThumbnailPng` 改为可写 `get; set;`：作为卡片 realized（或打开预览）期间的压缩字节缓存，sharp 落地（`LandSharp`）或离屏回收（`ReleaseSharp`）时置 null，不再让未上屏的卡常驻压缩字节。
   - `ReleaseSharp()`（保留名字，语义扩展）：有存储缩略图的卡——无论当前是 sharp 还是 240px 占位——释放位图（`Thumbnail = null`）、压缩字节（`StoredThumbnailPng = null`）、`IsSharp = false`、`SharpRequested = false`、`SharpEpoch++`，并保留 `HasStoredThumbnail = true`（回到视口可恢复）。没有存储缩略图的卡保持 #14 旧行为：sharp 位图保留（不清空卡片），非 sharp 时只清请求/代次。
   - `NeedsThumbnailPlaceholder => Thumbnail is null && HasStoredThumbnail`；`RestoreThumbnail` 仍只补空位、不顶替；`LandThumbnail` 仍只在 `AwaitsSharp && !IsSharp` 时落兜底缩略图，不标记 sharp（PR #14 测试 `A_failed_original_decode_falls_back_to_the_stored_thumbnail_without_marking_sharp` 期望保留，因该新卡 `HasStoredThumbnail=false`，回收只清请求、不丢兜底位图）。
3. **`BarCards.cs`**：
   - `CardBackfill` 从 `(Card, ThumbnailPng, PreviewPath)` 简化为 `(Card, PreviewPath)`；`CardFor(entry, thumbnailIds, query, paths)` 去掉 `blobs` 与 `thumbnailPng`，设置 `HasStoredThumbnail = thumbnailIds.Contains(entry.Id)`、`StoredThumbnailPng = null`；图片不再进 `_pendingBackfills`，文件预览仍进。
   - `RunBackfills` 只保留文件预览路径（`DecodeToFit` + `FilePreviewSource` 回填）；移除缩略图解码分支；`paths.Resolve(...)` 不变。
   - 新增 `internal ImageSource? EnsureThumbnail(BarCard card)`：非图片返回 null；`Thumbnail` 已有直接返回；`!HasStoredThumbnail` 返回 null；`StoredThumbnailPng ??= _store.BlobsOf([card.Id]).GetValueOrDefault(card.Id)?.ThumbnailPng`（一次主键查找），为空或解码失败时把 `HasStoredThumbnail` 改回 false（建卡时的轻量结论被实证推翻，不空等、回收不为此保留位图）；否则 `AppIconCache.Decode(png, 0)` 冻结位图经 `RestoreThumbnail` 落位并返回。只在 UI 线程（realized / 预览）调用。
   - `RequestSharpImage(card)` 重写：非图片直接返回；`card.Thumbnail is null` 时先 `EnsureThumbnail(card)`（即使 `SharpRequested` 已为真、占位还空着也补）；再 `if (card.SharpRequested) return;`；原图不在（`HasOriginal=false` / 无 `OriginalPath`）补完占位即返回，不排队、不 `BeginSharp`；原图在则照旧 `BeginSharp` + 串行链 + 代次/`_cardBackfills` 校验 + `LandSharp`/`LandThumbnail`。sharp 失败兜底 `DecodeStoredThumbnail(card)` 优先用 `StoredThumbnailPng`，已置空且 `HasStoredThumbnail` 为真时按 id 从数据库取一次再解。
4. **`BarPreview.cs`**：`ShowFor` 的三个入口（`RunPreviewCommand` 的 Open/Retarget、`PinPreviewFromKey`）前调 `EnsurePreviewThumbnail(card)`——图片卡 `Thumbnail is null` 时同步 `EnsureThumbnail`，预览立即有 240px 缩略图占位，原图仍由 `LoadOriginalBehind` 升级（补回 #14 残余风险里「预览恰逢未 realized/刚回收卡时短暂空白」的窗口）。不改 `PreviewWindow` 本体。
5. **`BarProbes.cs`**（仅 DEBUG）：`ProbePreviewImage` 先 `Cards.ScrollIntoView(firstImage)` + 泵 `ContextIdle` 触发 realized（`PrepareTray → RequestSharpImage` 补占位），再进入原等待循环；`ProbeStartsAtNewest` 里 `CardFor(entry, new HashSet<long>(), null, paths)` 传空集（长行分配量断言 `bytes < 65536` 仍通过，实测 2680）。
6. **`BarCardViews.cs`**：仅更新回收注释（实际释放仍由 `BarCardsList.ClearContainerForItemOverride` 调 `released.ReleaseSharp()`）。

**未做（同前）**：文件预览仍整页后台解码（B-FILE，不在本 PR）；sharp 仍按宽度解码（B1 按框裁切未做）；B3 贴边收起绕过轻量未修。

## 基准（Release，真实 `BarWindow`，100 图片页，554×800，150% 屏）

环境：本机交互桌面、Release 构建；基准工程 `%TEMP%\10wh-r4-lazy-bench`（before：源码副本 `%TEMP%\10wh-r4-lazy-src`，master 基线）与 `%TEMP%\10wh-r4-lazy-bench-after`（after：引用本 worktree）。两边的 `bar` 模式都造 100 个图片条目（自造截图、240px 缩略图均值 24.9 KiB、最大 42 KiB、共 2491 KiB），`BarSettings{BarPinned=true,BarEdgeDock=false,BarWidth=554,BarHeight=800,BarImageHeight=120,BarTextLines=4}`，真实 `BarWindow.SummonForPaste()`。原始日志：before `%TEMP%\10wh-r4-lazy-bench\run-bar-fresh.log`，after `%TEMP%\10wh-r4-lazy-bench-after\run-bar-after.log`。

| 项目 | before（master 副本） | after（本 PR） |
|---|---|---|
| 页面缩略图解码次数（绑定后 settle） | **100/100**（含 94 张未上屏） | **6/100**（只 realized 6 张；未 realized 94 张 `Thumbnail=null`、未读字节） |
| 整页解码耗时（孤立 100× `Decode(thumb,0)`） | 37.1 ms（首轮记录 44.9 ms） | 31.1 ms 参照；实际只解 6 张：**1.9 ms**（同机对照 2.1 ms） |
| 逻辑位图（100 卡合计，settle 后） | **19.91 MiB**（100×240px 14.54 + 6 sharp） | **9.13 MiB**（仅 6 张 realized sharp，0 张缩略图） |
| 离屏卡位图 | 94 张未 realized 卡各持 240px 缩略图（~9.8 MiB 逻辑） | **0**（`offscreen=0`；离屏回收释放 sharp，未 realized 从未解码） |
| 卡片持有压缩字节（settle 后） | 建卡时整页 `BlobsOf` 读出 2491 KiB 进 `_pendingBackfills`，回填后释放 | **0 张 / 0 KiB**（只对 realized 卡按 id 读一次，sharp 落地即置空） |
| `SummonForPaste` 同步（UI 线程） | 373.2 ms（首轮 429.4） | 333.5 ms（含首次 WPF 初始化；非 10× 项） |
| `pendingBackfills` 绑定后 | 0（回填已排空） | 0（图片不进队列） |
| realized 卡 sharp | 6 | 6（`sharp=6 requested=6`；`hasStoredThumbnail=100`） |
| alloc 合计（summon+回填） | 6.0 MiB（UI 同步 4944 KiB） | 3.7 MiB（UI 同步 2217 KiB） |
| 孤立 lazy 对照（realized 6 张，240px） | 2.1 ms / 0.94 MiB | 1.9 ms / 0.94 MiB |

- **口径说明**：`after` 的 `thumbLogical=9.13 MiB` 全部是 6 张 realized 卡的 sharp 位图（`Thumbnail` 此时是 sharp，不是缩略图）；`before` 的 19.91 MiB = 100 张 240px 缩略图 14.54 MiB + 6 张 sharp。**240px 缩略图这一层的常驻逻辑位图在没有 realized 的 94 张卡上从 94 张（~13.7 MiB 逻辑，按 100 张 14.54 折算）降到 0**；页面解码次数 100 → 6（~16.7×），且不再整页读 2491 KiB 缩略图 blob。
- 首轮（hunt4 `eager-decode-4.md`）的 44.9 ms / 17.04 MiB / 100 回调与本机同日复测 37.1 ms / 19.91 MiB 略有差异（机器负载、是否含 sharp 记法不同）；上表用同日同机 before/after 两次实测，未挑选数字。
- 滚动场景：现在位图与压缩字节都只跟 realized 走——滚过 100 张后离屏卡在回收时释放，回顶只剩视口内 ~6 张；#14 的「滚完 44 张 sharp=0/44、回顶 sharpHeld=7、9.6 MiB」语义完全保留，且 240px 缩略图不再随 100 张卡常驻。

## 回归测试（Release `dotnet test`）

- `tests/Shiyu.App.Tests/BarLazyThumbnailTests.cs`（新增 5 条，`[Collection(nameof(StaHost))]`，真实 `EntryStore` + 不显示窗口的 `BarWindow`，不激活/不碰剪贴板）：
  - `ThumbnailIds_reports_only_ids_with_a_non_empty_stored_thumbnail`（空集合、只返回有非空缩略图的 id、空 blob/文本/不存在 id 不返回、HTML 文本行不误报）。
  - `Binding_a_page_leaves_every_image_thumbnail_unread_and_undecoded_until_the_card_comes_on_screen`（40 张带缩略图图片 + 1 文本：`BindPage/Rebuild` 后 40 张 `Thumbnail=null`、`StoredThumbnailPng=null`、`HasStoredThumbnail=true`、`_pendingBackfills` 空；只对 6 张调 `RequestSharpImage` → 6 张先 320px 占位后 sharp，其余 34 张仍无位图/无字节）。
  - `Requesting_a_sharp_image_lazily_decodes_the_stored_placeholder_even_without_an_original`（`HasOriginal=false`：不排队 sharp，但同步得到 320px 占位且不标记 sharp；文本卡与无存储缩略图的卡不长出占位）。
  - `Recycling_a_card_releases_the_thumbnail_bitmap_and_bytes_and_returning_restores_them_from_the_store`（`LandSharp` 后 `StoredThumbnailPng=null`；`ReleaseSharp` → 位图/字节 null、`SharpRequested=false`、`IsSharp=false`、`HasStoredThumbnail=true`；再 `RequestSharpImage` 从 DB 重取字节同步 320px 占位并重解 sharp）。
  - `A_card_whose_stored_thumbnail_is_empty_has_no_placeholder_and_keeps_its_sharp_bitmap`（空缩略图条目：`HasStoredThumbnail=false`、无占位、回收保留 sharp——#14 旧行为）。
- `tests/Shiyu.App.Tests/BarSharpReleaseTests.cs`（11 条，其中 2 条按新语义更新，其余原样通过）：
  - `Releasing_a_card_with_only_its_thumbnail_drops_the_bitmap_but_keeps_it_restorable`（原 `..._keeps_the_thumbnail`：有存储缩略图的卡回收释放位图 + 字节，`HasStoredThumbnail` 保留、可恢复）。
  - `Skipping_the_sharp_request_still_lazily_restores_the_placeholder`（原 `..._leaves_the_card_untouched`：`HasOriginal=false` 仍不排队/不标记 sharp，但 320px 占位应落下；文本卡不变）。
  - 未削弱 #14 核心断言：离屏释放 sharp、旧代次迟到不复活、无存储缩略图保留 sharp、`LandThumbnail` 失败兜底、容器回收钩子、真实 `RequestSharpImage` 解码宽度 = `CardImageFit.DecodeWidth`、重上屏先 320px 占位再 sharp。

## 验证

- `dotnet build Shiyu.sln -c Release`：0 错误；唯一 1 警告是 master 既有 `tests/Shiyu.Core.Tests/ImageEntryTests.cs:418` CS0649（`FailingPrepare.EncodeCalls` 只读不写），与本 PR 无关。
- `dotnet test Shiyu.sln -c Release --no-build`：Core **2971** / Windows **109** / App **246**（+5）全绿，失败 0、跳过 0。
- 静态门禁：`no-silent-catch.ps1` clean（327 files）、`no-hardcoded-tokens.ps1` clean（148 files）、`no-release-probes.ps1 -Bin <Release bin>` clean、`scan-release-overrides.ps1 -Exe <Release Shiyu.App.dll>` clean。
- Debug：`dotnet build src\Shiyu.App\Shiyu.App.csproj -c Debug` 0 警告 0 错误。
- Windows PowerShell 5.1：`powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools\probes\run-all.ps1 -SkipCoexistence -Strict -Name "bar-sharp,bar-newest,preview-image,preview-decode-cost,preview-churn,interactions"` → **TOTAL: PASS 72 / FAIL 0 / SKIP 0**（58 s，探针锁串行）。
  - `bar-sharp` 3 项 PASS：640×640 / 900×300 原图 `decoded=576`（asked 576，box 507，sharp=True）；800×500 原图被删，`decoded=320`（缩略图）、sharp=False。
  - `bar-newest` 全部 PASS，含 `data:bar-long-rows long|original=True|clipped=True|bytes=2680`、`flow:bar-long-row-allocation`（< 65536）。
  - `preview-image` 4 项 PASS：`flow:preview-image-steady` **1 change(s), 0 fall-back(s)**，ends on original（original@183）；sharp 解码 800×500；尺寸 533.33×333.33 DIP；屏幕无黑缝。
  - `preview-decode-cost` 3 项 PASS（coldMs=93、warmMs=5、inputMaxMs=90）；`preview-churn` 4 项 PASS（30 轮、originals=1、ws +0 MB、handles +0）；`interactions` 33 项 PASS（含 imageUndo/ocrCache/ocrHidden/cardBodies/fileIcons）。

## 残余风险

- **未 realized 卡没有缩略图位图是预期**：虚拟化列表里离屏卡 `Thumbnail=null`，滚入时在 UI 线程同步补 240px 占位（`EnsureThumbnail`，一次主键读 + 一次 PNG 解，~0.2–0.4 ms/张）；快速滚动时每张新 realized 卡多这一次同步解码（仍比整页 45 ms 小两个量级）。
- **重复解码**：同卡反复滚出/滚入会重读一次压缩字节、重解一次 240px 占位（sharp 也照 #14 重解）；不做 LRU/缓存，内存优先。
- **预览兜底**：`BarPreview` 在三个 `ShowFor` 入口前同步 `EnsureThumbnail`，覆盖未 realized/刚回收的图片卡；若未来新增绕过 `BarPreview` 直接 `PreviewWindow.ShowFor` 的入口（如部分 DEBUG 探针），`Fill` 仍会在 `Thumbnail=null` 时直接走 `LoadOriginalBehind`（原图在 50–200 ms 或缓存命中；原图不在则空占位直到探针自查）。`PreviewWindow` 本体未改。
- **`ThumbnailIds` 的 `length(thumbnail)`**：SQLite `length()` 对 BLOB 读记录头中的长度、不读溢出页；实测 100 图页一次查询可忽略。若未来有「thumbnail 非 NULL 但空数组」的旧行，`length > 0` 会判无缩略图（与 `AppIconCache.Decode` 对空数组返回 null 一致，不会空等）。
- **文件预览仍整页后台解码**（B-FILE，未在本 PR）；**sharp 仍按宽度整图解码**（B1 按框裁切，未在本 PR）；**B3 贴边收起绕过轻量**未修（`_cards` 对象与页面仍常驻，位图因本 PR + #14 已只跟 realized 走）。
- 未测 8 小时长驻；未在 200% 混合缩放多屏实机复测；CI 不跑显示窗口的测试，`BarLazyThumbnailTests` 用不显示窗口的 `BarWindow` + `EntryStore` 验证。
