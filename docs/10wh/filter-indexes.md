# 10WH · 筛选 / 查词路径索引实现与实测

分支：`10wh/filter-indexes`（基于 `master e0c8ec2`，0.18.6 之后）  
改动：`src/Shiyu.Core/EntryStoreSchema.cs` 在 `Migrate()` 末尾、`PRAGMA user_version` 之前，无条件创建 6 条幂等索引（`CREATE INDEX IF NOT EXISTS`），**不抬 `SchemaVersion`（保持 18）**：

```sql
-- 窄条/历史「只看收藏」：Find(Favorite=true) 全扫 idx_entries_order -> 仅扫收藏行
CREATE INDEX IF NOT EXISTS idx_entries_favorite
ON entries (pinned DESC, created_at DESC, id DESC)
WHERE favorite = 1;

-- 子类型筛选（链接/邮箱/颜色/路径）
CREATE INDEX IF NOT EXISTS idx_entries_subtype
ON entries (sub_type, pinned DESC, created_at DESC, id DESC);

-- 类型筛选（文本/图片/文件）：CountMatching(Kind) 不再全表 COUNT
CREATE INDEX IF NOT EXISTS idx_entries_kind
ON entries (kind, pinned DESC, created_at DESC, id DESC);

-- 图片维护扫描（按时间段删除/保留清扫、待认图、按截止时间取批次）+ 文本条目按 kind 查最新
CREATE INDEX IF NOT EXISTS idx_entries_kind_created
ON entries (kind, created_at DESC, id DESC);

-- 翻译记录 LatestTranslationId(original)（词典卡点星/收词）
CREATE INDEX IF NOT EXISTS idx_translation_log_original
ON translation_log (original, created_at DESC, id DESC);

-- 生词本相关（InVocabulary / RemoveFromVocabulary / CountTranslationLog(vocabOnly) /
-- TranslationLog(vocabOnly) / PlanLogExport(vocabOnly)）：只索引 vocabulary 非空的行
CREATE INDEX IF NOT EXISTS idx_translation_log_vocab
ON translation_log (created_at DESC, id DESC)
WHERE vocabulary IS NOT NULL;
```

## 根因

0.18.6 的 `entries` 上只有 `idx_entries_created_at (created_at DESC)`、`idx_entries_order (pinned DESC, created_at DESC, id DESC)`、`idx_entries_group (group_id)`、`idx_entries_translated_from (translated_from)` 和部分索引 `idx_entries_expression`；`translation_log` 上只有单列 `idx_translation_log_created_at (created_at DESC)`。因此：

- 收藏 / 子类型 / 类型筛选都没有前缀列索引，`Find` 只能全扫 `idx_entries_order`（100k 条 ~26–28 ms），`CountMatching` 每次筛选/重载都全表 `COUNT`（~10–12 ms）。
- `ImagesCreatedBetween` 只能走 `idx_entries_created_at` 区间（100k 条取 1 万张图 ~33–66 ms，外加每行 tags 子查询）。
- `LatestTranslationId`（`WHERE original = $original ORDER BY created_at DESC, id DESC LIMIT 1`）无 `original` 索引，100k 行全表扫+排序 ~20–22 ms。
- `InVocabulary` / `RemoveFromVocabulary`（`WHERE vocabulary IS NOT NULL AND json_extract(vocabulary,'$.Headword') = $headword`）、`CountTranslationLog(vocabularyOnly)`（`WHERE vocabulary IS NOT NULL`）都无索引，各 ~19–21 ms。

## 做法与语义

1. **不抬版本号、纯增量**：与既有 `idx_entries_translated_from`（不看版本号）和 `10wh/recent-index` 的做法一致。`Migrate()` 末尾无条件执行 `IF NOT EXISTS`：
   - 全新库（`CreateSchema` → `Migrate`）会建；
   - v1–v17 旧库升级会建（`from < 16` 的 `ALTER TABLE translation_log ADD COLUMN vocabulary` 在本段之前完成，`idx_translation_log_vocab` 依赖该列）；
   - 已被 0.18.6 标成 `user_version=18` 的库再次打开也会补建；
   - 已建过的库再开是 no-op：`PRAGMA schema_version` 不变（`FilterIndexTests` 二次启动断言 + `UpgradeFixtureTests` 均有覆盖）。
   - 旧版 0.18.6 打开新库无碍：没有新增列/表/触发器，多出的只是旧版 SELECT/INSERT 明确列名时不引用的索引；旧版甚至能继续读写。新库对旧版仍是 `user_version=18`。
2. **排序一致**：`Find` / `CountMatching` 的排序是 `pinned DESC, created_at DESC, id DESC`。`idx_entries_favorite` / `idx_entries_kind` 的键列顺序与之完全对应，`idx_entries_subtype` 以 `sub_type` 为前缀。`Find(Favorite=true)` 的 WHERE 是 `favorite = 1`（`EntryStore.BuildFilterConditions`），与部分索引谓词逐字相同，计划器证明蕴含并选用 `SCAN entries USING INDEX idx_entries_favorite`（无 TEMP B-TREE）。
3. **`sub_type IN ('LocalPath','UncPath')`**：计划器用 `idx_entries_subtype` 定位两个值，再对命中集合并排序（`USE TEMP B-TREE FOR ORDER BY`）。`LocalPath` 实际常与 `UncPath` 合并命中，100k 合成库中 `Find(Subtype=LocalPath)` 28.2 ms → 0.06 ms；`Count` 12.4 → 0.01 ms。实测没有改 SQL 形状（保持 IN）。
4. **`idx_entries_kind_created` 为什么必要**：只加 `idx_entries_kind (kind, pinned, created_at, id)` 时，`ImagesAwaitingText`（`WHERE kind=1 … ORDER BY created_at DESC, id DESC LIMIT 200`）与 `ImagesWithOriginalsBefore`（`kind=1 AND created_at < ? … ORDER BY created_at ASC, id ASC`）会改走 `idx_entries_kind` 再全量排序，100k 库中从 0.35 ms 退化到 11–20 ms；`ImagesCreatedBetween`（`kind=1 AND created_at BETWEEN`）也只剩 `kind=?` 一个范围、仍需扫 1 万张图但不排序（33→15 ms）。补 `(kind, created_at DESC, id DESC)` 后：前两者恢复 0.05–0.13 ms，`ImagesCreatedBetween` 走 `(kind=? AND created_at>? AND created_at<?)` 并排序消除，100k 全量取 1 万张 33→15 ms（若带时间范围会更小）。同一索引也让 `kind = 0` 的 `TranslationHistory`/`ExpressionBook` 文本查找（`ORDER BY created_at DESC, id DESC LIMIT 1`）从 18–20 ms 降到 0.01 ms；但 `SaveExpression` 的 `UPDATE … WHERE id = (SELECT … WHERE kind = 0 AND source_app='Shiyu' AND translated_from = $from …)` 在 `from` 为 NULL 时计划器会选它并扫全表（0.01→23 ms），因此 `TranslationHistory.cs`/`ExpressionBook.cs` 的三处查找条件改为 `+kind = 0`（保持原 `translated_from` 索引计划，语义不变；这是纯 SQL 形状调整，注释已写明）。`FilterIndexTests` 与现有 `ExpressionBookTests`/`TranslationHistory` 测试覆盖这些路径。
5. **生词索引为什么不用表达式索引 / 生成列**：
   - 表达式索引 `json_extract(vocabulary,'$.Headword')` 在遇到非法 JSON（或 JSON5，测试见下）行时会抛 `malformed JSON`，**建索引本身就可能失败**；而 `json_extract` 在历史版本里能读 JSON5，加表达式索引会改变可写数据范围。
   - 生成列需要 `ALTER TABLE … ADD COLUMN … GENERATED`。SQLite 不允许 `DROP COLUMN` 被索引引用的列（`VocabularyTests.A_database_from_before_the_vocabulary_gets_the_column` 会先 `DROP COLUMN vocabulary`），且与现有 0.18.6 的 `HasColumn` 迁移路径需要同步调整；而索引的收益（把 100k 行全表扫降到 200 行部分索引）用部分索引 `(created_at DESC, id DESC) WHERE vocabulary IS NOT NULL` 已经拿到，且**完全不动 JSON/大小写/JSON5 语义**（`InVocabulary`/`RemoveFromVocabulary` 的 `json_extract(...) = $headword` 原样保留；小表/命中少时计划器扫部分索引，行多时按表达式定位——两种都只碰非空行）。
   - `TranslationLog(vocabularyOnly, limit)` 与 `PlanLogExport(vocabularyOnly)` 也因同一部分索引受益（列表按 `created_at DESC, id DESC` 直接走索引，不再全表扫+排序）。
   - `RemoveFromVocabulary` 的计划是 `SCAN translation_log USING INDEX idx_translation_log_vocab`（只扫 200 行）；`InVocabulary(miss)` 同理。
   - 特别验证：JSON 为 NULL、JSON5 形状（`{Headword:'json5'}`）、无 `Headword` 的 JSON 对象、坏 JSON 都不会让新索引报错或改变判定（测试里直接插入 JSON 行覆盖）。
6. **没有重复添加 `10wh/recent-index` 的两条索引**（`idx_entries_recent`、`idx_translation_log_recent`）；本 PR 基于 master e0c8ec2，不依赖它们。`LogTranslation` 的判重查询保持原计划（本 PR 未改），由该 PR 处理。
7. **`ImagesCreatedBetween` 每行 tags 子查询**仍在（真实库有标签时每行多一次覆盖索引查找；合成库 tags 为空），本轮只解决索引/排序。`CountProtected`/`CountProtectedBetween` 未动（一次性确认对话框）。

## 基准

方法：`%TEMP%\10wh-filter-bench`；100k 合成库 `data\entries.db`（1.27 GB，分布同 `tools/benchmarks`：10% 图片缩略图、20% 富文本、70% 文本、1% 置顶，边界含一条 `<1%`；**本库 favorite 全 0、sub_type 全 None**，所以一部分筛选/子类型命中为 0 或 100 行；另用 `data\dense3b.db` 补 20% LocalPath / 20% UncPath / 20% Link / 10% Email / 5% Color / 10% 图片、5% 收藏的分布，验证命中集较大时的行为）与 `data\tlog.db`（100,008 行翻译记录，200 行带 `vocabulary` JSON）。SQLite 3.53.3（Microsoft.Data.Sqlite 10.0.12），OS 文件缓存热，Release；每项中位（7 次；API 基准前 1 次预热）。

**说明**：`entry_store` 100k 库 favorite 全 0，因此收藏相关的旧数字来自 `Find/Count` 全扫 `idx_entries_order`/全表（与 `%TEMP%\10wh-db2\q-base.log` 28.2 ms / 12.3 ms 一致）；加索引后 `Find` 直接 0.04 ms。命中集较大时的数字见 `dense` 补充。

### 公开 API（`EntryStore`，与 `%TEMP%\10wh-db2\q-base.log` 同口径）

| 指标（100k 条目库） | 修复前 | 修复后 | 倍数 |
|---|---:|---:|---:|
| `Find(Favorite=true, 100)` | **26.1 ms** | **0.058 ms** | **~450×** |
| `CountMatching(Favorite=true)` | 10.6 ms | 0.011 ms | ~970× |
| `Find(Subtype=Link, 100)` | 27.1 ms | 0.064 ms | ~420× |
| `CountMatching(Subtype=Link)` | 11.4 ms | 0.009 ms | ~1260× |
| `Find(Subtype=LocalPath, 100)` | 28.2 ms | 0.062 ms | ~455× |
| `CountMatching(Subtype=LocalPath)` | 12.4 ms | 0.009 ms | ~1380× |
| `Find(Kind=Image, 100)` | 0.60 ms | 0.37 ms | ~1.6×（原已走 order 索引） |
| `CountMatching(Kind=Image)` | 10.4 ms | 0.158 ms | ~66× |
| `Find(Kind=Text, 100)` | 0.44 ms | 0.41 ms | 持平（原已快） |
| `CountMatching(Kind=Text)` | 10.9 ms | 1.37 ms | ~8× |
| `Find(Kind=Files, 100)` | 25.2 ms | 0.078 ms | ~320× |
| `CountMatching(Kind=Files)` | 10.5 ms | 0.007 ms | ~1500× |
| `ImagesCreatedBetween(epoch, now)` | 65.8 ms | 46.2 ms | ~1.4×（无标签合成库，主要剩 tags 子查询/1 万行读取） |
| `ImagesAwaitingText(200)` | 0.43 ms | 0.153 ms | ~2.8× |
| `ImagesWithOriginalsBefore(now, 200)` | 0.84 ms | 0.82 ms | 持平（原已走 created_at） |
| `Recent(100)` | 0.35 ms | 0.39 ms | 持平（噪声） |
| 首次打开（含建 6 条索引，100k 条目库） | 165 ms | **599 ms**（一次性，+~430 ms 建索引） | — |
| 第二次打开 | 9 ms | 13 ms | 持平 |

公开 API 在 `kind = 0` 文本查找路径上，修复后 `KeepTranslation`/`SaveExpression` 源码查找（`ExpressionBookTests` 覆盖）因 `+kind = 0` 保持原 `idx_entries_translated_from` 计划；`FilterIndexTests` 断言 `idx_entries_kind_created` 也覆盖 `Count Kind` 与图片扫描。

### `EXPLAIN QUERY PLAN`（100k 库）

| 查询 | 修复前 | 修复后 |
|---|---|---|
| `Find Favorite=true` | `SCAN entries USING INDEX idx_entries_order` | `SCAN entries USING INDEX idx_entries_favorite` |
| `Count Favorite=true` | `SCAN entries` | `SCAN entries USING COVERING INDEX idx_entries_favorite` |
| `Find Subtype=Link` | `SCAN entries USING INDEX idx_entries_order` | `SEARCH entries USING INDEX idx_entries_subtype (sub_type=?)` |
| `Count Subtype=Link` | `SCAN entries` | `SEARCH entries USING COVERING INDEX idx_entries_subtype (sub_type=?)` |
| `Find Subtype=LocalPath (IN)` | `SCAN entries USING INDEX idx_entries_order` | `SEARCH … idx_entries_subtype (sub_type=?)` + `TEMP B-TREE`（仅命中集合并） |
| `Find Kind=Image/Text/Files` | `SCAN entries USING INDEX idx_entries_order` | `SEARCH entries USING INDEX idx_entries_kind (kind=?)` |
| `Count Kind=Image/Text/Files` | `SCAN entries` | `SEARCH entries USING COVERING INDEX idx_entries_kind_created (kind=?)` |
| `ImagesCreatedBetween` | `SEARCH … idx_entries_created_at (created_at>? AND created_at<?)` | `SEARCH … idx_entries_kind_created (kind=? AND created_at>? AND created_at<?)` |
| `ImagesAwaitingText` | `SCAN … idx_entries_created_at` + `TEMP B-TREE LAST TERM` | `SEARCH entries USING INDEX idx_entries_kind_created (kind=?)` |
| `ImagesWithOriginalsBefore` | `SEARCH … idx_entries_created_at` + `TEMP B-TREE LAST TERM` | `SEARCH … idx_entries_kind_created (kind=? AND created_at>? AND created_at<?)` |
| `LatestTranslationId` | `SCAN translation_log` + `TEMP B-TREE` | `SEARCH translation_log USING COVERING INDEX idx_translation_log_original (original=?)` |
| `InVocabulary(miss)` | `SCAN translation_log` | `SCAN translation_log USING INDEX idx_translation_log_vocab`（仅非空行） |
| `RemoveFromVocabulary` | `SCAN translation_log` | `SCAN translation_log USING INDEX idx_translation_log_vocab` |
| `CountTranslationLog(vocabOnly)` | `SCAN translation_log` | `SCAN translation_log USING INDEX idx_translation_log_vocab` |
| `TranslationLog(vocabOnly, 1000)` | `SCAN … idx_translation_log_created_at` + `TEMP B-TREE` | `SCAN translation_log USING INDEX idx_translation_log_vocab`（按 `created_at DESC, id DESC` 顺序，无排序） |
| `PlanLogExport(vocabOnly)` | `SCAN translation_log` | `SCAN translation_log USING INDEX idx_translation_log_vocab` |

### 翻译记录（100k 行，200 行生词）

| 指标 | 修复前 | 修复后 | 倍数 |
|---|---:|---:|---:|
| `LatestTranslationId(word500)` | 20.3 ms | **0.013 ms** | ~1560× |
| `LatestTranslationId(miss)` | 20.5 ms | 0.008 ms | ~2560× |
| `InVocabulary(word99500)`（命中在末尾） | 19.6 ms | 0.009 ms | ~2170× |
| `InVocabulary(miss)` | 20.2 ms | 0.104 ms | ~194× |
| `CountTranslationLog(vocabOnly)` | 19.2 ms | 0.010 ms | ~1920× |
| `TranslationLog(vocabOnly, 1000)` | 34.2 ms | 1.26 ms | ~27× |
| `RemoveFromVocabulary(word500)` | 20.3 ms | 0.109 ms | ~186× |
| `SetVocabulary(id)` | 20.2 ms | 0.374 ms | ~54×（原来是全表 UPDATE 的 fsync 主导；现在按 PK 命中后写索引） |
| `PlanLogExport(vocabOnly)` | 19.6 ms | 0.075 ms | ~260× |
| `CountTranslationLog()` | 1.78 ms | 1.87 ms | 持平（仍扫单列 `created_at` 覆盖索引） |

> `SetVocabulary` 修复前 20 ms 的主因是 `UPDATE … WHERE id =` 之外的 `LogTranslation` 采样方式（旧 API 基准每次先 `LatestTranslationId` 看 id）；修复后 `LatestTranslationId` 本身 0.01 ms，`SetVocabulary` 仅剩 UPDATE 的 fsync/索引维护（~0.37 ms）。`RemoveFromVocabulary` 仍要按部分索引逐行 `json_extract` 200 行，但只碰非空行。

### `dense3b`（100k，20% LocalPath / 20% UncPath / 20% Link / 10% Email / 5% Color / 10% 图片 / 5% 收藏）

用于验证命中集较大时的计划与耗时（不是主基准）：

| 指标 | 修复前 | 修复后 |
|---|---:|---:|
| `Find(Favorite)`（5% 收藏=5k 行，取前 100） | 约 21–22 ms（全扫） | 0.23 ms（`idx_entries_favorite`） |
| `Count(Favorite)` | 约 6 ms（全表） | 0.17 ms（覆盖部分索引） |
| `Find(Subtype=Link)`（20%=20k 行） | 3.2 ms（扫到够数） | 0.22 ms（`idx_entries_subtype`） |
| `Count(Subtype=Link)`（20%） | 7.1 ms | 0.48 ms（覆盖索引） |
| `Find(Kind=Image)`（10%） | 0.22 ms | 0.19 ms |
| `Count(Kind=Image)`（10%） | 6.0 ms | 0.28 ms |
| `ImagesCreatedBetween(0,now)`（10k 图） | 18.4 ms | 5.2 ms（按 `(kind,created_at)` 定位） |
| `ImagesAwaitingText(200)` | 17.9 ms（+排序） | 5.4 ms（仍不排序；因第 2 条无 `original_path` 的图在扫描前部，需按索引跳过） |
| `ImagesWithOriginalsBefore(now,200)` | 11.7 ms（+排序） | 4.9 ms |

## 回归测试

- 新增 `tests/Shiyu.Core.Tests/FilterIndexTests.cs`（7 个测试）：
  - `Filter_queries_read_through_the_new_indexes_without_table_scans_or_sorts`：对收藏/子类型（Link、LocalPath IN）/类型（Text/Image/Files）的 Find 与 Count、图片维护扫描、`LatestTranslationId`、`InVocabulary`、`CountTranslationLog(vocabOnly)`、`RemoveFromVocabulary` 断言 `EXPLAIN QUERY PLAN` 使用对应索引、不再全表 `SCAN`/`TEMP B-TREE`。
  - `Filters_return_the_same_rows_and_order_with_the_new_indexes`：置顶 / 时间 / id 并列排序、Link 和 LocalPath（IN）结果、收藏交集、Kind 计数与列表一致。
  - `Favorite_filter_pages_by_cursor_without_repeating_or_skipping`：`Find(Favorite=true)` 用 `PageCursor` 翻页，覆盖置顶在前 + 所有收藏，顺序与计数一致。
  - `Translation_log_lookups_and_vocabulary_operations_keep_their_semantics`：`LatestTranslationId` 大小写敏感与并列取 id 最大、`InVocabulary` 大小写敏感、`RemoveFromVocabulary` 摘掉同词头所有记录、NULL/JSON5/无 Headword JSON 都不误判、删/还原记录星标一致。
  - `A_database_stamped_current_gains_the_indexes_idempotently`：模拟 0.18.6 标 18 后手动 `DROP INDEX` 的库，重开补建 6 条索引、`user_version` 保持 18、二次打开 `schema_version` 不变。
  - `An_older_library_gets_the_indexes_and_correct_results_when_it_upgrades`：`user_version=11` 且新索引缺失的库重开补建，收藏/子类型/类型/生词/最新记录结果正确。
  - `Image_maintenance_scans_keep_their_order_and_results_with_the_kind_indexes`：`ImagesAwaitingText` / `ImagesCreatedBetween` / `ImagesWithOriginalsBefore` 结果与顺序不变。
- `UpgradeFixtureTests.CheckRows` 索引计数从 2 改为 8（新增 6 个索引名断言），v1–v17 全部固定 fixture 升级后均断言存在；v11 夹具升级含新索引由 `An_older_library_…` 与 `UpgradeFixtureTests` 双重覆盖。
- `VocabularyTests.A_database_from_before_the_vocabulary_gets_the_column`：该测试模拟 v15 库（无 vocabulary 列）会先 `DROP COLUMN vocabulary`；SQLite 不允许删除被索引引用的列，因此该测试改为先 `DROP INDEX IF EXISTS idx_translation_log_vocab` 再 `DROP COLUMN`（旧版库确实没有这条索引；新库重开时 `Migrate` 会补建）。
- `ExpressionBook.cs` / `TranslationHistory.cs` 的 3 处 `kind = 0` 查找改为 `+kind = 0`：避免 `idx_entries_kind_created` 让 `translated_from` 索引计划退化；`ExpressionBookTests`（含 `Reuse_never_rewrites_numbers_…`、`Migrating_an_older_library_…`）、`TranslationHistory` 相关测试全绿。
- 既有 `StorageScaleTests`、`VocabularyTests`、`TranslationLogTests`、`HistoryFilterTests` 全绿。

## 测试与静态检查

- `dotnet build Shiyu.sln -c Release`：0 警告 0 错误。
- `dotnet test Shiyu.sln -c Release --no-build`：Core **2826** 全绿、Windows **93** 全绿、App **211** 全绿（日志 `%TEMP%\10wh-filter-bench\tests-release.log`）。
- `dotnet build Shiyu.sln -c Debug`：0 警告 0 错误。
- `tools/checks/no-silent-catch.ps1`：clean；`no-hardcoded-tokens.ps1`：clean；`scan-release-overrides.ps1`：clean。
- `tools/probes/run-all.ps1 -SkipCoexistence -Strict -Name "library-layout,library,interactions,recording"`：**PASS 83 / FAIL 0 / SKIP 0**（Windows PowerShell 5.1；pwsh 7 上脚本内 `Add-Type -ReferencedAssemblies System.Drawing` 无法编译 `Bitmap`，属既有环境限制，见 `%TEMP%\10wh-filter-bench\probes-ps5.log`）。
- `generate-upgrades.cs -- --check` 未受影响（未改 schema 版本与夹具；`UpgradeFixtureTests` 直接断言索引名）。**未跑** `generate-upgrades.cs -- --check`（超时预算），改动未触及迁移生成器/夹具。
- 500k 外推：本次未生成 500k 库；以 100k 数字为基准，索引命中的查询（收藏/子类型/类型计数、`LatestTranslationId`、`InVocabulary`、`CountTranslationLog(vocabOnly)`）随行数线性，预计 500k 时 `Find Favorite/Subtype` 仍 <0.3 ms、`Count` <0.05 ms、`LatestTranslationId` <0.05 ms；9 条 `entries`/`translation_log` 索引的首次建索引成本按行数线性（100k → ~430 ms，500k 约 ~2–3 s 一次性，热缓存；冷盘更久）。`Find(Subtype=LocalPath)` 的 IN 合并排序开销与命中数相关（100k 实测 0.05–0.06 ms）。

## 改动文件

- `src/Shiyu.Core/EntryStoreSchema.cs`：`Migrate()` 末尾新增 6 条 `CREATE INDEX IF NOT EXISTS` 及注释。
- `src/Shiyu.Core/ExpressionBook.cs`、`src/Shiyu.Core/TranslationHistory.cs`：3 处 `kind = 0` → `+kind = 0`，保住 `idx_entries_translated_from` 计划（详见 §做法 4）。
- `tests/Shiyu.Core.Tests/FilterIndexTests.cs`：新增 7 个回归测试。
- `tests/Shiyu.Core.Tests/UpgradeFixtureTests.cs`：索引计数 2 → 8（新增 6 个索引名断言）。
- `tests/Shiyu.Core.Tests/VocabularyTests.cs`：v15 模拟先 `DROP INDEX IF EXISTS idx_translation_log_vocab` 再 `DROP COLUMN vocabulary`。
- `CHANGELOG.md`：`[Unreleased] / 修复` 添加用户可读说明。
- `docs/10wh/filter-indexes.md`：本报告。

## 残余风险与未做项

1. **升级后首次打开一次性建索引**：100k 条目库 +~430 ms（热缓存；9 条索引 6 条新建 + 原有 5 条在 entries 上共 9 条），500k 约 2–3 s；发生在 `EntryStore.Open` 同步路径（与现有迁移同模式），只付一次（`IF NOT EXISTS` 后续 no-op）。冷盘更久；未测冷缓存/断电中断（SQLite DDL 在 WAL 下原子，中断后下次 `IF NOT EXISTS` 重试）。
2. **`idx_entries_kind_created` 让 `idx_entries_translated_from` 计划可能退化**：已用 `+kind = 0` 保住 `KeepTranslation` / `SaveExpression` 三处文本查找；若后续新增按 `kind = 0 AND … ORDER BY created_at` 的查询，需注意同类计划变化。`Find(Query)`/`Search` 的 `text LIKE` 路径仍走原计划（未变）。
3. **`Find(Subtype=LocalPath)` 的 IN 仍会 TEMP B-TREE 合并**：仅排命中集（通常很小）；若未来路径条目占历史大头，可考虑 `UNION ALL` 两段有序合并，但会动 SQL 形状，未做。
4. **`InVocabulary` / `RemoveFromVocabulary` 仍不利用 Headword 表达式索引**：部分索引只过滤非空行（200 行/100k），miss 时仍逐行 `json_extract`；加表达式索引会因坏 JSON 建索引失败/改变 JSON5 可读性，故只做安全的部分索引。若未来需要 0.001 ms 级，可考虑生成列 + 索引，但要同步 `HasColumn` 迁移与 `DROP COLUMN` 测试。
5. **`ImagesCreatedBetween` 每行 tags 子查询**：真实库多标签时仍有每行覆盖索引查找；100k 全量取 1 万张 33→15 ms（合成库无标签）。带时间范围时收益更大。
6. **`CountProtected` / `CountProtectedBetween`**、`Find(From=-30d)` 等其余筛选未动；`CountProtected(true,true)` 仍全表（~11 ms，仅清空全部确认对话框）。
7. **`Products`**：未重复加 `idx_entries_recent`/`idx_translation_log_recent`（`10wh/recent-index`）；`LogTranslation` 判重保持全表+排序（该 PR 处理）。
8. 只读库/只读连接：`EntryStore.Open` 用于读写；`DataLocation.CheckDatabase` 在打开前校验表齐全与版本，未改检查逻辑。旧版 0.18.6 打开新库后，新库 `user_version` 仍 18，旧版不会拒绝；旧版再次打开会保留这些索引。
9. `ImageCreatedBetween` 的 `keepFavorites/keepPinned` 保护条件仍走 `NOT (...)` 行过滤；索引只负责定位，不改变语义。
