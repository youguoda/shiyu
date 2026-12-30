# 10WH · 最近条目索引（MostRecent / translation_log 判重）实现与实测

分支：`10wh/recent-index`（基于 `master e0c8ec2`）  
改动：`src/Shiyu.Core/EntryStoreSchema.cs` 在 `Migrate()` 末尾无条件创建两个复合索引（同 `8974f40` 的 `translated_from` 做法，不抬 `SchemaVersion`，`IF NOT EXISTS` 幂等）：

```sql
CREATE INDEX IF NOT EXISTS idx_entries_recent ON entries (created_at DESC, id DESC);
CREATE INDEX IF NOT EXISTS idx_translation_log_recent ON translation_log (created_at DESC, id DESC);
```

## 根因

- `EntryStore.MostRecent()`（`src/Shiyu.Core/EntryStore.cs:597-612`）的
  `ORDER BY created_at DESC, id DESC LIMIT 1` 是每次剪贴板复制同步走的第一条查询
  （`ClipboardPipeline.OnClipboardChanged` → `EntryStore.cs` 与 `ClipboardPipeline.cs:141`）。
  现有 `idx_entries_created_at` 只有 `created_at DESC` 单列，`idx_entries_order` 以 `pinned DESC`
  开头 → 计划器选出 `SCAN entries` + `USE TEMP B-TREE FOR ORDER BY`，全表扫描。
- `EntryStore.LogTranslation()`（`src/Shiyu.Core/TranslationLog.cs:176-202`）先查
  `ORDER BY created_at DESC, id DESC LIMIT 1` 判重，`translation_log` 只建了单列
  `idx_translation_log_created_at` → 同样 `SCAN translation_log` + TEMP B-TREE。

## 做法

1. `SchemaVersion` 保持 18，不加新迁移版本号：两个 `CREATE INDEX IF NOT EXISTS` 放在
   `Migrate()` 末尾（`if (from != SchemaVersion) PRAGMA user_version = ...` 之前），
   因此：
   - 全新库（`CreateSchema` → `Migrate`）会建；
   - 旧库升级（v1–v17，含 fixtures）会建；
   - 已被 0.18.6 标成 `user_version=18` 的库再次打开也会建（不依赖版本号）；
   - 已建过的库再次打开时 `IF NOT EXISTS` 是 no-op：`PRAGMA schema_version` 不变，
     现有测试 `Opening_an_up_to_date_database_twice_changes_nothing` 与
     `UpgradeFixtureTests` 的二次启动断言均通过。
   - `translation_log` 在 v15 迁移中由 `CreateSchema`/`Migrate` 保证存在；`DataLocation.CheckDatabase`
     在打开发版库前检查 `translation_log` 存在（v17+ 需 7 张表），损坏/缺表的库不会走到建索引。
2. 语义不变：
   - `MostRecent` 仍是 `(created_at DESC, id DESC)`，同毫秒并列取 id 最大；仍忽略 `pinned`。
   - 新索引 `(created_at DESC, id DESC)` 的 B-tree 顺序与 `ORDER BY created_at DESC, id DESC`
     一致（`EXPLAIN` 为 `SCAN entries USING INDEX idx_entries_recent`，无 TEMP B-TREE）。
   - `translation_log` 判重、未过滤列表共用 `(created_at DESC, id DESC)`；`LogTranslation`
     的相邻去重逻辑未改动，不产生假阴性。

## 回归测试

- 新增 `tests/Shiyu.Core.Tests/RecentIndexTests.cs`（6 个测试）：
  - `Most_recent_and_the_translation_log_dedupe_read_through_their_indexes`：
    `EXPLAIN QUERY PLAN` 对 `MostRecent` 查询断言使用 `idx_entries_recent` 且无
    `SCAN entries` / `TEMP B-TREE`；对 `LogTranslation` 判重与未过滤列表断言使用
    `idx_translation_log_recent` 且无 `SCAN translation_log` / `TEMP B-TREE`。
  - `A_database_already_stamped_current_still_gains_the_indexes_idempotently`：删掉两个索引后
    重开（user_version=18）会补建；`user_version` 仍为 18、`schema_version` 不变（第二次打开
    no-op）。
  - `An_older_library_gets_the_indexes_and_correct_results_when_it_upgrades`：回退到 v11 后升级
    补建索引、数据/判重语义保持。
  - `Most_recent_breaks_same_millisecond_ties_by_row_id_and_ignores_pinning`：同毫秒 id 大者胜、
    pinned 不参与、Touch/Delete 后结果正确。
  - `Translation_log_dedupe_never_drops_a_distinct_result_and_ties_follow_row_id`：相邻相同才
    合并、同毫秒按 id、不同译文/原文不复用。
  - `Concurrent_copies_and_translation_logging_stay_consistent_with_the_indexes`：4 线程并发
    MostRecent/Append/LogTranslation，结果与表实际最大一致。
- `UpgradeFixtureTests.CheckRows` 的索引计数从 2 改为 4（新增两个索引名），v1–v17 全部固定
  fixture 升级后均断言存在。无需新夹具、未改 `SchemaVersion`，`generate-upgrades.cs` 未动。
- 既有 `StorageScaleTests`（升级 v11 建 `idx_entries_order`、v2 完整升级、v12/v13 迁移等）、
  `TranslationLogTests`、`EntryStoreConcurrencyTests` 全绿。

## 基准

方法：`%TEMP%\10wh-recent-bench\before` 与 `after` 两个控制台工程（源码同一份
`Program.cs`，分别引用 `e0c8ec2` 构建的 `Shiyu.Core.dll` 与本次分支构建的
`Shiyu.Core.dll`；hash 分别 `6EA2B78B…` / `307909F2…`）。生成库形状同
`tools/benchmarks/Program.cs`（10% 图片缩略图 20–40KB、20% 富文本 HTML ~30KB、
70% 中英文本、1% 置顶、底部埋针）；SQLite 3.53.3（随 Microsoft.Data.Sqlite 10.0.12）；
OS 文件缓存热；Release；每项取中位（MostRecent 50 次、copy-path/repeat/ingest 30 次、
翻译记录 30 次）。原始日志在本目录 `bench-*.log`、`open-*.log`、`tlog-*.log`。

命令（在 worktree 根目录）：

```powershell
# 基准工程在 %TEMP%\10wh-recent-bench\{before,after}，分别引用旧/新 Shiyu.Core.dll
$before = "$env:TEMP\10wh-recent-bench\before\bin\Release\net10.0\StorageBench.exe"
$after  = "$env:TEMP\10wh-recent-bench\after\bin\Release\net10.0\StorageBench.exe"
& $before gen 10000  "$env:TEMP\10wh-recent-bench\data\lib-10k.db"
& $before gen 20000  "$env:TEMP\10wh-recent-bench\data\lib-20k.db"
& $before gen 100000 "$env:TEMP\10wh-recent-bench\data\lib-100k.db"
& $before gen 500000 "$env:TEMP\10wh-recent-bench\data\lib-500k.db"

# 每个库复制为 before/after 两份：
& $before bench <lib-before.db> before-<n>
& $after  open  <lib-after.db>  after-<n>   # 第一次打开（含建索引）与第二次打开
& $after  bench <lib-after.db>  after-<n>

# 翻译记录（10k/20k/100k 行，raw SQL 灌入同形状行）：
& $before seed-tlog 100000 <tlog.db>
& $before tlog <tlog-before.db> before-100000
& $after  open <tlog-after.db>  open-100000
& $after  tlog <tlog-after.db>  after-100000
```

### MostRecent / 复制路径（10k / 20k / 100k / 500k）

| 库 | 指标 | 修复前 | 修复后 | 倍数 |
|---|---|---|---|---|
| 10k (127 MB) | MostRecent 中位 | **4.06 ms** | **0.03 ms** | ~135× |
| | copy-path（MostRecent+Append+Touch）中位 | 5.28 ms | 1.14 ms | 4.6× |
| | 重复复制（MostRecent+Touch）中位 | 4.58 ms | 0.50 ms | 9.2× |
| | ingest only（Append+Touch） | 1.06 ms | 1.10 ms | 持平（噪声内） |
| | 计划 | `SCAN entries` + `TEMP B-TREE` | `SCAN entries USING INDEX idx_entries_recent` | — |
| 20k (253 MB) | MostRecent 中位 | **8.17 ms** | **0.03 ms** | ~272× |
| | copy-path 中位 | 9.66 ms | 1.17 ms | 8.3× |
| | 重复复制中位 | 8.61 ms | 0.47 ms | 18.3× |
| | ingest only | 0.99 ms | 1.05 ms | 持平 |
| 100k (1266 MB) | MostRecent 中位 | **50.64 ms** | **0.03 ms**（min 0.03 / max 0.08） | ~1688× |
| | copy-path 中位 | 52.25 ms | 1.14 ms | 45.8× |
| | 重复复制中位 | 51.47 ms | 0.49 ms | 105× |
| | ingest only | 1.05 ms | 1.11 ms | 持平（索引写维护 <0.1 ms） |
| | 计划 | `SCAN entries` + `TEMP B-TREE` | `SCAN entries USING INDEX idx_entries_recent` | — |
| 500k (6432 MB) | MostRecent 中位 | **262.07 ms** | **0.03 ms** | ~8736× |
| | copy-path 中位 | 263.50 ms | 1.15 ms | 229× |
| | 重复复制中位 | 259.58 ms | 0.51 ms | 509× |
| | ingest only | 1.06 ms | 1.02 ms | 持平 |
| | 计划 | `SCAN entries` + `TEMP B-TREE` | `SCAN entries USING INDEX idx_entries_recent` | — |

一次性建索引 / 首次打开（含 `CREATE INDEX`）：

| 库 | 修复前首次打开 | 修复后首次打开 | 修复后第二次打开 |
|---|---|---|---|
| 10k 条目（+0 行翻译记录） | 39.8 ms | 37.9 ms | 2.4 ms |
| 20k 条目（+0 行翻译记录） | 38.8 ms | 38.0 ms | 2.4 ms |
| 100k 条目（+0 行翻译记录） | 38.4 ms | 69.8 ms（+~31 ms 建两个索引） | 2.2 ms |
| 500k 条目（+0 行翻译记录） | 未单独测 | 680.6 ms（建 `idx_entries_recent` + 空表索引） | 2.7 ms |
| 10k 翻译记录库 | — | 45.3 ms | 2.9 ms |
| 20k 翻译记录库 | — | 45.1 ms | 2.6 ms |
| 100k 翻译记录库 | — | 75.8 ms | 2.9 ms |

> 说明：`open` 模式的 “first open after build” 是新进程里第一次打开（含 SQLite 初始化 / JIT 预热），
> “second open” 是同进程内再次打开。**只有目标库缺少索引时**（即旧库升级后的第一次打开）才会建索引：
> 100k 条目库 38.4 → 69.8 ms（+~31 ms，一次性），500k 条目库 680.6 ms（一次性，其中 `CREATE INDEX`
> 约 600 ms，OS 缓存热）；对**已经有这两个索引的库**再启动，旧/新 exe 各跑 3 次都是 30–31 ms 首次、
> 1.3–1.7 ms 同进程二次（`open-baseline-*` / 上面的 3 次重复），即普通启动零额外开销。

### translation_log 判重 / 列表（10k / 20k / 100k）

| 行数 | 指标 | 修复前 | 修复后 | 倍数 |
|---|---|---|---|---|
| 10k | LogTranslation（新行）中位 | 2.13 ms | **0.45 ms** | 4.7× |
| | LogTranslation（与最新相同，去重）中位 | 1.53 ms | **0.01 ms** | ~150× |
| | TranslationLog(limit=1000) | 2.06 ms | 1.61 ms | 1.3× |
| 20k | LogTranslation（新行）中位 | 7.16 ms | **0.47 ms** | 15.2× |
| | 去重中位 | 5.53 ms | **0.01 ms** | ~550× |
| | TranslationLog(limit=1000) | 2.91 ms | 1.60 ms | 1.8× |
| 100k | LogTranslation（新行）中位 | 28.32 ms | **0.47 ms** | 60× |
| | 去重中位 | 28.40 ms | **0.01 ms** | ~2840× |
| | TranslationLog(limit=1000) | 1.71 ms | 1.67 ms | 持平 |
| | 计划 | `SCAN translation_log` + `TEMP B-TREE` | `SCAN translation_log USING INDEX idx_translation_log_recent` | — |

（`LatestTranslationId(original)` 是 `WHERE original = ... ORDER BY created_at DESC, id DESC`，
不在本次两个索引覆盖范围，100k 行仍 ~14 ms，未变——属残余项，见下。）

## 测试与静态检查

- `dotnet build Shiyu.sln -c Release`：0 警告 0 错误。
- `dotnet test Shiyu.sln -c Release --no-build`：Core **2825** 全绿、Windows **93** 全绿、
  App **211** 全绿（日志 `tests-before-commit.log`）。
- `dotnet test tests/Shiyu.Core.Tests ... --collect:"XPlat Code Coverage"` +
  `tools/checks/coverage-gate.ps1 -MinLine 90 -MinFile 60`：**PASS**（Core 97.37%，无文件跌破 60%）。
- `tools/checks/no-silent-catch.ps1`：clean；`tools/checks/no-release-probes.ps1 -Bin <Release bin>`：clean。
- `dotnet run --file tools/checks/verify-library.cs`：14 项 PASS（v0.18.5 ↔ 当前双向读写/备份/切换；
  说明当前库对 0.18.5 仍可读，旧版打开后回新版也能重新补建索引）。
- `dotnet run --file tools/checks/generate-upgrades.cs -- --check`：PASS（17 schemas，未改生成器/夹具）。

## 改动文件

- `src/Shiyu.Core/EntryStoreSchema.cs`：`Migrate()` 末尾新增两条 `CREATE INDEX IF NOT EXISTS` 及注释。
- `tests/Shiyu.Core.Tests/RecentIndexTests.cs`：新增 6 个回归测试。
- `tests/Shiyu.Core.Tests/UpgradeFixtureTests.cs`：索引计数 2 → 4（新增两个索引名断言）。
- `CHANGELOG.md`：`[Unreleased] / 修复` 添加用户可读说明。
- `docs/10wh/*.log` 与 `docs/10wh/report.md`：基准原始日志与报告。

## 残余风险与未做项

1. **升级后首次打开一次性建索引**：500k 条目库约 0.6 s（热缓存），冷盘可能更久；发生在
   `EntryStore.Open` 同步路径里（与现有迁移相同模式）。因不改版本号，此成本只在第一次打开时付一次
   （`IF NOT EXISTS` 之后为 no-op）。
2. **`LatestTranslationId` 仍按 `original` 过滤全表扫**（100k 行 ~14 ms）：需要
   `(original, created_at DESC, id DESC)` 或 `(original, id)` 索引才能消除；不在 10WH 两个索引内，
   保留现状。
3. **`MostRecent` 首次调用冷 prepared statement ~2.3–2.8 ms**（与本修复前 100k 的 55 ms 相比可忽略，
   之后热态 0.03 ms）。
4. **未测冷盘/断电中断**：索引创建是单条 DDL，SQLite 在 WAL 下原子；中断后下次打开 `IF NOT EXISTS`
   会重试。未在真机冷缓存上测量 500k 首次打开。
5. **只读/损坏库**：`DataLocation.CheckDatabase` 在 `EntryStore.OpenExisting` 之前校验表齐全与版本；
   本次未改检查逻辑。`EntryStore.Open(":memory:")` / 只读打开路径未变化。
6. 与 8974f40 同样，本次不依赖 `ANALYZE`；SQLite 计划器对这两个索引均直接选中（见各 `PLAN` 日志）。
