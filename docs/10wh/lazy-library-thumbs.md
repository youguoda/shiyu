# 10WH · 管理窗历史列表行缩略图按需解码（lazy-library-thumbs）

分支：`10wh/lazy-library-thumbs`（**stacked on #13** `10wh/library-thumb-size`，基线 `4cd36ad`；不 rebase 到 master，
合入顺序：先 #13 后本 PR，或 #13 合入 master 后把本 PR rebase 到 master——本 PR 只碰 #13 改过的同一批
`EntryItem`/`From` 行，冲突面仅一处主构造参数列表）。
范围：`src/Shiyu.App/LibraryWindow.xaml.cs`（`EntryItem` 懒解码、`From` 不再解码、`CopySelection` 改
`HasThumbnail`、`Rebuild` 先释放旧行位图）、`src/Shiyu.App/LibraryList.cs`（行高改 `HasThumbnail`、
`ClearContainerForItemOverride` 回收释放）、`src/Shiyu.App/LibraryDetail.cs`（两处图片区判据改
`HasThumbnail`）、`tests/Shiyu.App.Tests/LibraryLazyThumbnailTests.cs`（新增 7 条）、
`tests/Shiyu.App.Tests/LibraryThumbnailWidthTests.cs`（未改，17 条全过）、`CHANGELOG.md`。
**不改** `AppIconCache.Decode`、**不改** XAML 模板/绑定、**不改** 任何探针文件、**不改** `LibraryThumbnailWidthTests`
断言、**保留 #13 全部 DPI 宽度语义**（150%→96px、200%→128px、同宽不重建、跨屏按新宽度重建）。

Impact: **High**（1000 张图片行：解码缩略图 1000→14 张，位图逻辑内存 23.3→0.28 MiB ≈ **83×**；对照 master
240px 旧基线 146 MiB ≈ **520×**；100 行页 `Reload()` UI 同步耗时 39→9 ms）· Risk: **Low**

## 根因（含 #13 之后仍剩什么）

- `LibraryWindow.Append`（`LibraryWindow.xaml.cs`）每页 100 行（`HistoryBrowser` `pageSize=100`）逐条
  `EntryItem.From(...)`，`From` 里同步 `AppIconCache.Decode(payload?.ThumbnailPng, pixelWidth: thumbnailWidth)`
  在 **UI 线程**解码。`#13` 只把解码宽从 240 降到行框的屏幕像素宽（96/128），**整页 100 行仍然立即全部解码**，
  结果位图挂在 `_items` 的每一行上，直到下次列表重建；滚动追加的所有页（1000 图 = 1000 张位图）同样常驻。
- 列表是 `VirtualizingPanel` + `VirtualizationMode=Recycling`：视口里任何时候只有一屏左右的行容器
  （本机 150% 屏实测 `realized=14`）。其余 86%（1000 行时 98.6%）的解码位图没有任何机会显示。
- 实测（`eager-decode-4.md` §3/#13 基线）：master 240px 100 行页 `Reload` 36.1 ms UI / 位图逻辑 12.13 MiB，
  1000 图 945 ms / 145.98 MiB / 私有内存增量 245.0 MiB；#13 的 96px 仍为 1000 图 23.31 MiB（~7×），
  每页仍需 ~29 ms UI 解码。

## 做法

1. **`EntryItem` 不再持有解码后的位图，改持压缩字节 + 解码宽**（`LibraryWindow.xaml.cs:1398+`）：
   - 主构造参数 `ImageSource? Thumbnail` → `byte[]? ThumbnailPng` + `int ThumbnailWidth`（`From` 传入
     `payload?.ThumbnailPng` 与 `thumbnailWidth`，默认 `DefaultThumbnailWidth=240` 不变）。
   - `From(...)` 不再调用 `AppIconCache.Decode`；只做模型构造（字符串/时间/分组/图标），**零位图分配**。
   - `public ImageSource? Thumbnail` 懒解码只读属性：首次访问时 `AppIconCache.Decode(ThumbnailPng, ThumbnailWidth)`，
     结果缓存在行上；同一实例再访问返回同一张冻结 `BitmapImage`（行模板 `Image.Source` 绑定与
     `ThumbnailVisibility` 各问一次，第二次命中缓存）。源 PNG 为空/损坏时缓存 null，不重复重试。
   - `public bool HasThumbnail => ThumbnailPng is { Length: > 0 }`：不触发解码。
   - `internal void ReleaseThumbnail()`：清空缓存位图与已解码标记，**保留 `ThumbnailPng`**；下次访问重新解码。
   - `ThumbnailVisibility` 保持 `Thumbnail is null ? Collapsed : Visible`（保留「损坏 PNG 不显示空框」旧语义；
     对未 realized 处处而言同一条语义仍成立，因为 PNG 有效时首次访问必非空）。
   - 另加 `internal bool IsThumbnailDecoded` / `internal ImageSource? CachedThumbnail` 只读探针供测试/基准核对
     （不触发解码、不参与绑定、不改相等性）。
   - **record 相等性**：缓存放在私有 `ThumbnailSlot` 实例（按引用相等、哈希不随解码状态变）而不是直接放
     record 私有字段——record 合成 `Equals`/`GetHashCode` 会把实例字段算进去，解码/释放一变，同一行的
     相等性中途改变，WPF `ContainerFromItem`/`SelectedItems`（按 `Equals` 找行）会失配。改后语义与改前一致：
     两次 `From` 各自拥有独立位图（现为独立槽位）→ 不等；`with` 克隆共享同一槽位 → 相等；解码/释放不改变
     `Equals`/`GetHashCode`（有测试锁定）。
2. **释放时机**：
   - `LibraryList.ClearContainerForItemOverride`（`LibraryList.cs`）：容器被虚拟化回收时调用
     `(item as EntryItem)?.ReleaseThumbnail()`，再 `base.ClearContainerForItemOverride(...)`。
     滚出视口的行只留压缩 PNG 字节；滚回来 `PrepareContainerForItemOverride` → 模板绑定 → 重新解码
     （~0.3 ms/行）。内存只跟当前 realized 一屏行走，不随滚动过的页累积。
   - `LibraryWindow.Rebuild()`：清空/重建 `_items` 前先对旧行 `ReleaseThumbnail()`（`Reload`/DPI 重建/筛选
     换页时旧行位图尽早可回收，不依赖容器回收的调度顺序）。
   - `LibraryList.PrepareContainerForItemOverride` 行高判据 `image.Thumbnail is not null` → `image.HasThumbnail`
     （不触发解码；`#13` 行高 56/72 语义不变）。
3. **其它「有没有缩略图」判据改不触发解码的 `HasThumbnail`**（行为等价）：
   - `LibraryWindow.xaml.cs` `CopySelection`（原 `:940`）：图片条目走「请直接拖出」提示，不再为此解码。
   - `LibraryDetail.cs:92` `BuildDetailSingle`、`:584` `OpenPreview`：图片区/预览用 `HasThumbnail` 判断（详情
     图片本身由 `FillDetailImage` 后台解码原图或 480px 后备，与行缩略图无关）。
   - `LibraryDetail` 原先 `item.Thumbnail is not null` 只是为了判「这条有没有图」——对有效 PNG 与 `HasThumbnail`
     等价；对损坏 PNG 的差异：详情/预览/复制会按有图处理（仍不会显示空框，`FillDetailImage` 解码失败会收起
     图片区），实际存储缩略图均由 `WindowsClipboardImage.Shrink` 生成合法 PNG。行高/可见性仍走
     `HasThumbnail` / `ThumbnailVisibility`，探针仍读 `item.Thumbnail`，语义保留。
4. **保留 #13 全部 DPI 机制**：`ThumbnailPixelWidth`、`DefaultThumbnailWidth=240`、`From(..., int thumbnailWidth)`
   可选参数、`_thumbnailWidth`、`Loaded`/`OnDpiChanged`/`UpdateThumbnailWidth`（同宽不重建、宽度变则
   `RebuildPreservingSelection` → `Append` → 新行按新宽度解码）原样。

## 基准（Release，本 worktree，独立进程，150% 屏）

夹具与 `eager-decode-4.md` §3 相同：1000 图片 + 200 文本 = 1200 条，缩略图均值 21.5 KiB、共 21.02 MiB；
真实 `LibraryWindow`（`EntryStore.Open` 临时库 + `AppIconCache` + 主题资源），`Show()` 后 `Pump` 至稳定；
每进程只测一个版本。对照两列均为**同夹具本轮实测**：`#13 eager 96px`（`4cd36ad` 源码 `git archive` 副本）与
本 PR `lazy 96px`（`_items` 只持 PNG 字节，未访问未解）。表中「解码」= `EntryItem` 行上已解出的缩略图张数；
「位图逻辑」= 已解出 `BitmapImage` 的 `PixelWidth×PixelHeight×4` 之和。

| 场景 | #13 eager 96px | 本 PR lazy 96px | 变化 |
|---|---:|---:|---:|
| 打开窗口（首页 100 行，realized 14） | 解码 83/100，1.94 MiB | 解码 14/100，0.26 MiB | 解码 6×；位图 7.5× |
| `Reload()` 同步 UI 耗时（100 行页） | 39.3 ms（同步即解码 83 张） | **9.2 ms**（同步解码 0 张；布局稳定后 14 张 0.26 MiB） | **4.3×** |
| 滚到 1200 行（1000 图 + 200 文本，11 页追加） | 解码 1000，**23.31 MiB**，966 ms | 解码 14，**0.28 MiB**，641 ms | 位图 **83×**；耗时 1.5× |
| 滚回顶部再 GC | 解码 1000，23.31 MiB | 解码 14，0.26 MiB | 旧行位图已释放 |
| 再滚到底部 | 解码 1000，23.31 MiB | 解码 14，0.28 MiB | 不累积 |
| 进程私有内存增量（滚到 1200 行 + 全 GC，相对打开窗口前） | **124.8 MiB** | **105.7 MiB** | 仅 **1.18×**（诚实数字，见下） |
| 关闭窗口 + 全 GC 后私有内存增量 | 124.8 MiB | 105.8 MiB | 同上 |

孤立解码成本（100× `AppIconCache.Decode(thumb, 96)`）：33.8–33.9 ms（0.34 ms/行）、位图逻辑 2.32 MiB、
私有内存增量 1.9–2.8 MiB——即 14 张 realized 行约 0.26 MiB / ~4.8 ms，这是 lazy 版每页新增的解码成本。

**诚实说明（不夸大）**：
- 位图逻辑内存的下降是实打实的 **83×**（#13 96px 基线 23.31 → 0.28 MiB；对 master 240px 旧基线
  `eager-decode-4.md` 的 145.98 MiB 是 **~520×**，但那是不同轮次/进程布局的引用数字，本轮同夹具对照以
  #13 的 23.31 MiB 为准）。100 行页 1.94 → 0.26 MiB（7.5×），因为 100 行里 realized 14 行（83 张图里
  14 张图落在视口）。
- **私有内存增量只从 124.8 降到 105.7 MiB（~19 MiB，1.18×）**：因为 `Append` 仍通过 `_store.BlobsOf`
  读整页图片的压缩 PNG 字节并挂在 `_items` 的 `EntryItem.ThumbnailPng` 上直到列表重建——1000 图 ≈ 21 MiB
  压缩字节（均值 21.5 KiB/张）仍在；另外 ~70–80 MiB 是窗口/WPF/SQLite 的基线占用，跟缩略图无关。
  「1000 图行 146→~1 MiB」指的是**解码位图**，不是进程私有内存总量；本轮实测的私有内存增量是
  ~125→106 MiB。要进一步降私有内存需要把压缩字节也按需从 store 按 id 读（见残余风险 1）。
- `Reload()` 的 9.2 ms 是同步部分（不再解码任何行）；随后布局阶段 14 个 realized 行绑定模板才解码
  （~4.8 ms，发生在首帧/空闲布局里）。#13 的 39.3 ms 是同步全解 83 张，滚动时每追加一页同样要 ~29 ms
  同步解码；lazy 版追加一页只构造 100 个模型（~2–3 ms，见测试），解码只发生在该页行真正 realized 时。

复现命令（不改主工作区）：

```powershell
# 1) 源码副本
robocopy E:\Project\guodapro-wt\10wh-lazy-library-thumbs "$env:TEMP\10wh-r4-lazy-src-lazy" /E /XD .git bin obj .scratch .vs .agents TestResults /NFL /NDL /NJH /NJS /NP
# （对照 #13 eager96：git archive 4cd36ad 解到 %TEMP%\10wh-r4-lazy-src-eager96）
# 2) 基准工程见 %TEMP%\10wh-r4-lazy-bench-lazy（引用副本；%TEMP%\10wh-r4-lazy-bench-eager96 同源对照）
dotnet build "$env:TEMP\10wh-r4-lazy-bench-lazy\R4LazyBenchLazy.csproj" -c Release -v q
& "$env:TEMP\10wh-r4-lazy-bench-lazy\bin\Release\net10.0-windows10.0.17763.0\Shiyu.App.Tests.exe"
# 3) 日志：%TEMP%\10wh-r4-lazy-bench-lazy\run-lazy.log、%TEMP%\10wh-r4-lazy-bench-eager96\run-eager96.log
```

（`eager-decode-4.md` §3 的 master 240px 数字——100 行页 `Reload` 36.1 ms / 位图 12.13 MiB、1000 图
945 ms / 145.98 MiB / 私有增量 245.0 MiB——来自另一轮基准进程，仅作量级引用。）

## 测试

新增 `tests/Shiyu.App.Tests/LibraryLazyThumbnailTests.cs`（7 条，STA `StaHost`）：

1. `From_keeps_the_compressed_png_and_only_decodes_on_first_access`：`From` 后 `ThumbnailPng` 为原字节引用、
   `ThumbnailWidth==96`、`HasThumbnail==true`、`IsThumbnailDecoded==false`、`CachedThumbnail==null`；
   首次 `.Thumbnail` 得冻结 `BitmapImage` 96×60，二次访问 `Assert.Same`；`ReleaseThumbnail()` 后缓存清空、
   `ThumbnailPng` 保留、再次访问重解为非空**新**实例；`ThumbnailVisibility==Visible`。
2. `A_row_without_payload_or_with_empty_png_has_no_thumbnail_and_never_decodes`：null payload / null PNG / 空 PNG →
   `HasThumbnail==false`、`Thumbnail==null`、`ThumbnailVisibility==Collapsed`、未解码、不抛异常。
3. `A_corrupt_png_stays_hidden_without_throwing`：坏 PNG → `HasThumbnail==true`、`Thumbnail==null`、
   `ThumbnailVisibility==Collapsed`、不抛异常、失败也缓存（不反复重试）。
4. `Decoding_and_releasing_a_thumbnail_does_not_change_row_equality`：两次 `From` 不等（各自独立位图槽），
   `with` 克隆相等且哈希相同；解码、释放前后 `Equals`/`GetHashCode`/`HashSet` 成员资格不变；不同
   `ThumbnailWidth` 的行不等。
5. `Building_a_hundred_image_rows_does_not_decode_any_thumbnail`：100 行 `From` 后 100 行全部未解码；对比
   100 次 `AppIconCache.Decode(png, 96)` 的耗时，断言 `From` 明显更快（`< 解码时间的一半`；实测 100 行
   `From` 远小于 1 ms vs 100 次解码 ~30 ms，阈值宽松防 CI 抖动）。
6. `A_real_window_appends_a_hundred_rows_without_decoding_unshown_rows`：真实 `LibraryWindow`
   （`:memory:` store + 100 张图）追加 100 行后全部未解码、全部有 PNG；`UpdateThumbnailWidth(2.0)` 重建后
   新行 `ThumbnailWidth==128` 且仍未解码。
7. `Realizing_rows_decodes_only_the_realized_rows_and_recycling_releases_the_rest`：`LibraryList` + 应用
   `EntryRowTemplate` 同款绑定（`ThumbnailVisibility` + `Image.Source=Thumbnail`）的真实虚拟化布局：
   realized 行已解码、未 realized 行全未解码；滚到底后旧容器行 `IsThumbnailDecoded==false`/缓存 null/PNG
   仍在，底部行已解码，全表已解码行数 ≤24（实际 = realized 一屏）；滚回顶部首行重新解码为新实例。

保留 `tests/Shiyu.App.Tests/LibraryThumbnailWidthTests.cs` 17 条**未改断言全部通过**（宽度 96/128/64、冻结、
`ThumbnailVisibility`、默认 240、`AppIconCache.Decode` 契约、真实窗口 `Append` 宽、`UpdateThumbnailWidth(2.0/1.5/1.0)`
重建后 `.Thumbnail` 宽度、同宽不重建同一实例）。`EntryItemCollectionTests`/`LibraryListTests`/`FileProbeWiringTests`/
`BarProbes` 等 `EntryItem.From` 调用点全部走 `From`，编译与断言不变。

## 验证

- `dotnet build Shiyu.sln -c Release`：0 错误；1 个警告为基线既有 `tests/Shiyu.Core.Tests/ImageEntryTests.cs(418)`
  CS0649（非本 PR 引入；#13 文档同样记录该警告）。
- `dotnet test Shiyu.sln -c Release --no-build`：**Core 2971 / Windows 109 / App 254 全绿**（App 247→254 = 新增 7 条；
  基线分支不含 master 的 15a2f73/fb1fa8f，故总数比 master 基线少）。
- 静态门禁：`no-silent-catch.ps1`（clean，327 文件）、`no-hardcoded-tokens.ps1`（clean，148 文件）、
  `no-release-probes.ps1`（clean）、`scan-release-overrides.ps1`（clean）全部 clean。
- Debug 构建 `dotnet build src\Shiyu.App\Shiyu.App.csproj -c Debug`：成功。
- Debug 探针（Windows PowerShell 5.1，`tools\probes\run-all.ps1 -SkipCoexistence -Strict -Name "library-layout,library,library-ai,source-icons,interactions"`，
  用 `%TEMP%\10wh-probe.lock` 与并发智能体串行）：**PASS 89 / FAIL 0 / SKIP 0**（5 组探针全部跑完，51 s；
  `library-layout` 12 个 flow 全过、`library` 6 项、`source-icons` 4 项、`interactions` 33 项、`library-ai` 34 项；
  探针文件未改）。日志 `%TEMP%\10wh-r4-lazy-probes.log`。
- 探针兼容性：`LibraryLayoutProbes.cs:82,115,128` 与 `LibraryProbes.cs:37` 仍读 `item.Thumbnail`，懒属性会按需解码
  返回非空冻结 `BitmapImage`（PNG 存在时），断言不用改；`:128` 删除/撤销后对已移除旧行再读仍会重解非空
  （`ReleaseThumbnail` 保留 PNG）。`LibraryProbes.cs:37` 只遍历 realized 行，已由模板绑定先解好，命中缓存。

## 残余风险 / 未做

1. **压缩 PNG 字节仍常驻 `_items`**：`Append` 每页 `_store.BlobsOf` 读整页图片的压缩 PNG（100 行 ≈ 2.1 MiB、
   1000 行 ≈ 21 MiB），由 `EntryItem.ThumbnailPng` 持有直到列表重建。这是位图逻辑内存 83× 下降之外剩下的
   主要内存；进一步办法是 `EntryItem` 只存 id、按需从 store 取 PNG（需处理 `BlobsOf` 批量预取、详情/复制、
   探针与线程亲和，中等改动），本次未做。因此**私有内存增量只从 124.8 → 105.7 MiB**，不是 10× 级。
2. **详情/复制/行高/可见性**：行高、`CopySelection`、`LibraryDetail` 两处改走 `HasThumbnail`（不触发解码）。
   详情图片本身仍由 `FillDetailImage` 后台解码原图/480px 后备；`LibraryDetail` 的 `HasThumbnail` 判据与旧
   `Thumbnail is not null` 对损坏 PNG 略有差异（详情会按有图处理但解码失败收起图片区，不显示空框）。
3. **探针会触发按需解码**：`LibraryLayoutProbes.cs:82,115,128` 与 `LibraryProbes.cs:37` 显式读 `item.Thumbnail`，
   会在探针遍历到的行上解码（`:82` 的 `Any` 在首个图片行短路；`:115` 4 行选中里 2 张图；`:128` 按文本匹配
   到对应行后才读），属探针行为，不影响窗口运行时内存；探针文件按要求未改。
4. **线程亲和**：`Thumbnail` 的懒解码在访问线程创建 `BitmapImage`（冻结），设计上只在 UI 线程（绑定/探针/
   详情都在 UI 线程）；`From` 可在任意线程（测试/基准在 UI 线程），`ThumbnailPng` 是只读字节数组。
5. **重建时的旧行**：`Rebuild()` 先 `ReleaseThumbnail` 再清空 `_items`；`EntryItemCollection.ReplaceAll`
   （批量删除）未逐个释放被删行的位图，但被删行随即离开 `_items`/容器，由 GC 回收（容器 `ClearContainerForItemOverride`
   也会在回收时释放）。
6. **`#13` 的未覆盖项照旧**：多屏混合缩放/真机 `OnDpiChanged` 路径只有单测覆盖；`LibraryDetail` 后备 480 未动。
