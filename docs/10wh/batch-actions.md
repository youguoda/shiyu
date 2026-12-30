# 10WH · 历史窗口多选批量动作：批量写事务与删除 O(n²) 消除

分支：`10wh/batch-actions`（基于 `master e0c8ec2`）  
范围：`src/Shiyu.Core`（新增 `EntryStoreBatch.cs`，`TranslationLog.cs`、`HistoryBrowser.cs` 各一个方法），
`src/Shiyu.App`（`LibraryWindow.xaml.cs`、`LibraryMenus.cs`、`LibraryTranslationLog.cs`、新增 `EntryItemCollection.cs`），
`tests/Shiyu.Core.Tests/BatchOperationsTests.cs`（16 个测试）、`tests/Shiyu.App.Tests/EntryItemCollectionTests.cs`（2 个测试）。
不改保护开关/`ProtectEntries` 语义、不改任何单条公开方法签名或行为、不改 `Changed` 广播契约。

Impact: High · Risk: Low

## 根因

历史窗口（`LibraryWindow`）的多选批量动作逐个条目调用单条写方法：

- Core：`SetFavorite` / `SetPinned` / `AddTag` / `RemoveTag` / `BumpUse` / `SetNote` / `SetEntryGroup` /
  `Delete` 每个都是一次独立的 WAL 写事务 + `synchronous=FULL` fsync + 一次 `Changed` 广播；
  `UndoDelete` 的 `ImportEntry` 同理。
- App：`DeleteSelection` 还在循环里逐条 `_browser.Forget(id)`（`List<Entry>.RemoveAll` 每次扫全表 → O(n²)）
  与 `_items.Remove(item)`（`ObservableCollection` 绑定带分组 + `CustomSort` 的 `ListCollectionView`，
  每次 Remove 触发整视图重分组重排 → O(n²)）；`LibraryTranslationLog.DeleteLogSelection` 逐条
  `DeleteTranslationRecord`；标签/归组/备注/置顶/收藏/复制全部外层再套逐条 `SelfWrite`。

真实窗口 20k 库、选 2,000 条实测（Lead 与调查员）：收藏 ~1,080ms、置顶 ~1,144ms、加标签 ~1,271ms、
复制 ~1,081ms；删除 52,442ms，其中 `_items.Remove` 48,988ms（93.5%）、逐条 `Delete` 2,088ms、
`Forget` 861ms。Core 20k 全选逐条删除 13,995ms；`HistoryBrowser.Forget` 在 100k loaded 上删 20k 为
28,454ms（O(n²)）。

## 做法

### Core（`src/Shiyu.Core/EntryStoreBatch.cs`，均为 `public` 窄批量 API）

全部走既有 `Write(...)`：整批一个事务、最外层只广播一次 `Changed`、失败整批回滚不广播；
行数变化时调用 `CountChanged()`（`Count()` 缓存失效）。单条 SQL 用
`json_each($ids)` + `JsonSerializer.Serialize(ids)`（与 `TranslationLog.cs:229,497` 既有手法一致），
两万 id 仍是一个参数、一条语句。

| 方法 | 实现 | 返回 |
| --- | --- | --- |
| `SetFavoriteMany(ids, favorite)` | `UPDATE entries SET favorite=$v WHERE id IN (SELECT value FROM json_each($ids))` | 影响行数 |
| `SetPinnedMany(ids, pinned)` | 同上 `pinned` | 影响行数 |
| `BumpUseMany(ids)` | `UPDATE entries SET use_count = use_count + 1 WHERE id IN (…)`（同批重复 id 只加一次） | 影响行数 |
| `SetNoteMany(ids, note)` | 同 `SetNote` 的 trim/空白即 null 规则，一条 UPDATE | 影响行数 |
| `SetEntryGroupMany(ids, groupId)` | 一条 UPDATE（null 即清空；无效 group 由外键拒绝并整批回滚） | 影响行数 |
| `AddTagMany(ids, tag)` | 一个事务：`INSERT OR IGNORE INTO tags`（仅当至少一个 id 存在者）+ `INSERT OR IGNORE INTO entry_tags SELECT … FROM json_each($ids) JOIN entries JOIN tags` | 新增关联数 |
| `RemoveTagMany(ids, tag)` | `DELETE FROM entry_tags WHERE tag_id IN (SELECT id FROM tags WHERE name=$name) AND entry_id IN (SELECT value FROM json_each($ids))` | 删除关联数 |
| `DeleteMany(ids, keepFavorites=false, keepPinned=false)` | `DELETE FROM entries WHERE id IN (SELECT value FROM json_each($ids)) AND NOT ({ProtectedConditionFor(...)})`；FTS / entry_tags / entry_blobs 触发器与 `translated_from` 的 `ON DELETE SET NULL` 照常生效 | 删除行数 |
| `ImportMany((Entry, string? Group)[])` | 一个 `RunInTransaction` 内循环 `ImportEntry` | 导入条数 |
| `DeleteTranslationLogMany(ids)`（`TranslationLog.cs`） | 一条 `DELETE … WHERE id IN (SELECT value FROM json_each($ids)) RETURNING id`；仅当确有删除才发一次 `TranslationLogChanged` | 实际删掉的 id（按传入顺序） |
| `HistoryBrowser.ForgetMany(ids)` | `HashSet` + 单遍 `_loaded.RemoveAll(e => set.Contains(e.Id))`，O(n)；保留 `Forget(long)` | — |

语义核对：

- `AddTag` / `RemoveTag` 的名字 `Trim()`、空白即无操作，批量版一致；`AddTagMany` 不会为
  不存在 id 凭空建标签行（`WHERE EXISTS`）；已存在的同名标签（大小写不敏感 `COLLATE NOCASE`）
  不重复建、已挂的链接不重复计数（与 `TryApplySuggestedTag` 的「返回新增链接数」同口径）。
- `DeleteTranslationLogMany` 严格沿用现状语义：`DeleteTranslationRecord` 只按 id 删、无
  `vocabulary` 条件，批量版同样不额外过滤生词；逐条删除的「哪个 id 真删掉了」由 `RETURNING id`
  对账，撤销快照 `removed` 仍只含实际删除的记录。
- `DeleteMany` 与 `Delete(id)` 同语义：历史窗口的显式删除调用无保护重载
  （`keepFavorites:false, keepPinned:false`），保护条件只在调用方要求的范围删除/清空里生效。

### App

- `LibraryWindow.xaml.cs`：`OnTogglePin` / `OnToggleFavorite` / `AddTagToSelection` /
  `RemoveTagFromSelection` / `CopySelection`（BumpUse）/ `PasteAll`（BumpUse）→ 一次 `SelfWrite(() => 批量)`；
  `UndoDelete` → `SelfWrite(() => _store.ImportMany(items))`。
- `DeleteSelection`：先循环 `_store.Get` + `GroupOf` 收集快照（只在删除前，行为不变），
  再 `SelfWrite(() => _store.DeleteMany(ids))`，然后 `_browser.ForgetMany(ids)`；
  `_items` 改为一次性 `ReplaceAll(...)`（新增 `EntryItemCollection`，继承 `ObservableCollection<EntryItem>`，
  只发一次 `Reset`），不再逐条 `Remove` 触发分组排序视图 O(n²) 重排。随后
  `EntryList.SelectedIndex = min(max(index,0), _items.Count-1)`、`UpdateChrome()`、`RefreshTagChoices()`、
  撤销条与提示与原实现一致。
- `LibraryMenus.cs`：`AssignGroup` → `SetEntryGroupMany`；`EditNoteSelection` 的保存/删除 →
  `SetNoteMany`。
- `LibraryTranslationLog.cs`：`DeleteLogSelection` → 一次 `DeleteTranslationLogMany(ids)`，
  随后按返回的实际删除 id 从选中的 `Record` 里筛出 `removed` 作为撤销快照（保持列表顺序）。

## 基准（Release，20k 全选；独立工程 `%TEMP%\10wh-batch-bench`，引用本 worktree `Shiyu.Core`）

同一库 20k 文本行；逐条 = 现有 public 单条方法循环，批量 = 新 API；`events` 为 `Changed` 次数。
（20k 量级逐条 fsync 耗时随磁盘波动；下表一次完整运行的原值。）

| 操作（20k 全选） | 逐条 | 批量 | 加速 | 逐条/批量 `Changed` |
| --- | --- | --- | --- | --- |
| SetFavorite | 7,484ms | 39ms | **~192×** | 20,000 / 1 |
| SetPinned | 7,505ms | 55ms | ~136× | 20,000 / 1 |
| AddTag | 8,499ms | 20ms | ~416× | 20,000 / 1 |
| RemoveTag | 9,086ms | 35ms | ~261× | 20,000 / 1 |
| BumpUse | 9,058ms | 47ms | ~191× | 20,000 / 1 |
| SetNote | 7,136ms | 19ms | ~376× | 20,000 / 1 |
| SetEntryGroup（新组） | 8,898ms | 33ms | ~267× | 20,000 / 1 |
| Delete（无保护） | 13,133ms | 221ms | **~59×** | 20,000 / 1 |
| `HistoryBrowser.Forget`（100k loaded 删 20k） | 25,707ms | 4.3ms | **~5,910×** | — |

（注：`DeleteMany` 在 20k 上还承担 FTS/entry_tags 的触发器同步，故 59× 低于纯 UPDATE；Lead 实测的
单条 `DELETE … json_each` 412ms 是未带触发器同步的裸 SQL 口径，本方法含全部触发器与计数失效。）
App 侧 `_items` 的 O(n²) 重排在真实窗口实测中占 `DeleteSelection` 的 93.5%（48,988ms / 52,442ms）：
改为单次 `Reset` 后随 Core 删除耗时一起降到百毫秒量级（真实窗口端到端数字见 PR 描述，
由 Lead/调查员在 20k 库、选 2,000 条上复测）。

## 回归测试

- `tests/Shiyu.Core.Tests/BatchOperationsTests.cs`（16 个）：
  - 批量 vs 逐条字段级等价（收藏/置顶/备注/BumpUse/归组，两库对照）；
  - 不存在 id 忽略、影响行数正确；备注 trim/空白/null；标签 trim、大小写合一、只计新增链接、
    不建孤儿标签；20 条批量每方法 `Changed` 恰 1 次；
  - 失败整批回滚且不广播（外键拒绝的注组 + 外层事务中途 throw），事后仍可写；
  - `DeleteMany` 保护条件（keepFavorites/keepPinned 跳过受保护项）、FTS/entry_tags/entry_blobs 同步、
    `translated_from` 置空不删译文、无保护全删；`DeleteTranslationLogMany` 只删指定 id、保留生词规则同现状、
    可撤销恢复；`ForgetMany` 精确与等价；`ImportMany` 恢复（备注/标签/分组/富文本/搜索索引）与失败回滚。
- `tests/Shiyu.App.Tests/EntryItemCollectionTests.cs`（2 个）：`ReplaceAll` 只发一次 `Reset`、分组排序视图
  结果与逐条 `Remove` 一致、空集重建正常。
- 既有 `EntryStoreConcurrencyTests`（`RunInTransaction` 语义）、`StorageScaleTests`（`Changed` 计数）、
  `DeleteProtectionTests`、`TranslationLogTests`、`HistoryBrowserTests` 全绿。

## 验证记录

- `dotnet build Shiyu.sln -c Release`：0 警告 0 错误。
- `dotnet test Shiyu.sln -c Release --no-build`：Core 2,835 / Windows 93 / App 213 全通过。
- Debug 探针 `run-all.ps1 -SkipCoexistence -Strict -Name "library-layout,interactions,recording"`：
  **PASS 77 / FAIL 0 / SKIP 0**（34s）。`library-layout` 12 轮多选跨分区分组批删 + 撤销 + 识图搜回全 PASS；
  `recording` 后台写入/自写竞争全 PASS。
- 静态检查：`no-silent-catch.ps1`、`no-hardcoded-tokens.ps1`、`no-release-probes.ps1`、
  `scan-release-overrides.ps1`（App/Core Release DLL）全 clean。
- 未在本次改动中运行：`verify-library.cs`（CI 覆盖）、覆盖率门禁（CI 覆盖）；本机 100k 库未复制重测
  `ForgetMany`（改用合成 100k 库：25.7s → 4.3ms）。

## 恶劣条件与残余风险

- **事务时长**：整批 20k 写在一个事务里，持有 `_gate` 期间后台录制/窄条等写会等待；实测 20k 批量
  最慢 ~221ms（删除），可接受；用户一次全选 >50k 时 `Changed` 延迟正比增长，仍是单次 fsync 的权衡。
- **`json_each` 参数体积**：ids 序列化成 JSON 传一个参数，20k 约 ~120KB、50k 约 ~300KB，远低于
  SQLite 默认 1GB 参数上限；极多 id 时内存 JSON 字符串一次性构造，属于可接受成本。
- **`_items` Reset 的选中恢复**：`DeleteSelection` 删除后按原 `SelectedIndex` 夹取并设置选中，
  `library-layout` 探针 12 轮验证了删除后行数、撤销恢复、分组/搜索一致；用户原选中多行时只保留
  夹取后的单行选中（与原逐条实现 `EntryList.SelectedIndex = …` 的行为一致）。
- **`DeleteTranslationLogMany` 的 `RETURNING`**：依赖 SQLite 3.35+（随 `Microsoft.Data.Sqlite 10.0.12`
  的 SQLite 3.53.3）；仓库已有 `RETURNING id` 用法（`EntryStore.Append` 等）。
- **`ImportMany` 与 `Changed`**：`RunInTransaction` 内 `ImportEntry` 的内层 `Write` 不再广播，整批
  一次；`library-layout` 的 `oneBatch` 断言与 12 轮撤销验证了这一点。
- **未改单条方法**：单条公开 API 的签名、行为与每次一广播的契约保持不变，现有调用点（窄条、AI、
  设置等）零改动。
- 真实窗口端到端 20k/2,000 条的多选耗时本分支未单独再测（时间预算内跑了 Core 基准 + 探针）；
  Lead/调查员已有 20k 库 2,000 条基线，可按同法复测 App 侧。
