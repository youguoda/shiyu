# 10WH · 字段搜索 FTS（note / source_app）

状态：实现 + 测试完成，待 CI。分支 `10wh/field-search-fts`（基于 `15a2f73`，即 0.18.7-rc.1 合并后 master）。
口径：i5-12600KF，Win11，NVMe，OS 文件缓存热，Release；SQLite 3.53.3（`Microsoft.Data.Sqlite` 10.0.12）；100,103 行副本
（`%TEMP%\10wh-r3-lead-db\history.db`，复制到私有目录再测，未改共享副本）。该副本 `note` 全空、`source_app` 为
`chrome`(60,063) / `微信`(20,020) / `VS Code`(10,010) / NULL(10,010) 四类——字段 FTS 的体积/首开成本是上界下界，
真实含备注库会更大（见「残余风险」）。

## 0. 结论

| 项 | 改前（master 查询） | 改后 | 倍数 |
|---|---:|---:|---:|
| `Find` 3+ 词 1-hit（`明察秋毫的查找目标`） | 20.37 ms | **0.36 ms** | ~57× |
| `CountMatching` 同项 | 20.88 ms | **0.28 ms** | ~75× |
| 一次 1-hit 搜索（Find+Count） | 41.25 ms | **0.64 ms** | **~64×** |
| `Find` 3+ 0-hit（`zzzzzz不存在`） | 20.97 ms | **0.24 ms** | ~87× |
| `CountMatching` 0-hit | 20.06 ms | **0.11 ms** | ~182× |
| `Find` many（`富文本条目`，2 万命中） | 45.15 ms | **34.61 ms** | 1.30× |
| `CountMatching` many | 26.58 ms | **16.06 ms** | 1.65× |
| `Find` 来源名命中 `chrome`（6 万行） | 68.39 ms | 63.75 ms | 1.07×（受排序 2 万行限制，见 §3.3） |
| `CountMatching` `chrome` | 17.92 ms | **3.40 ms** | 5.3× |
| `Find` `VS Code`（1 万行） | 33.77 ms | **22.39 ms** | 1.51× |
| `CountMatching` `VS Code` | 25.47 ms | **1.23 ms** | 20.7× |
| `Find` 不存在的来源名 `webs` | 19.97 ms | **0.22 ms** | ~91× |
| `CountMatching` `webs` | 19.98 ms | **0.11 ms** | ~182× |
| `Find` `note` 0 命中（`设计复核`，空备注库） | 20.00 ms | **0.20 ms** | ~100× |
| `Find` 2 字 `普通` / `Count` | 79.30 / 23.17 ms | 79.92 / 23.44 ms | 不变（2 字仍走 LIKE，本 PR 不做 D2） |
| `Find` 1 字 `e` / `Count` | 93.71 / 17.81 ms | 91.45 / 16.91 ms | 不变 |
| 二次打开 `EntryStore.Open` | 1.56 ms | 1.61 ms | 不变（无 rebuild） |
| 首次打开（建索引+回填） | 498.72 ms | 565.28 ms | +66 ms（一次性） |

写入开销（同一 100k 副本，100 次单条写，5 次中位；两轮重复取量级）：

| 写入 | 改前 | 改后 | 增量 |
|---|---:|---:|---:|
| `Append`×100（note 为空、`source_app='bench'`） | 0.947 ms/条 | 1.144 ms/条 | **+0.20 ms/条**（≈ +20%，见 §4 归因） |
| `ImportEntry`×100（无 note） | 0.965 ms/条 | 1.213 ms/条 | +0.25 ms/条 |
| `ImportEntry`×100（带 note） | 0.921 ms/条 | 1.284 ms/条 | +0.36 ms/条 |
| `SetNote`×100 | 0.358 ms/条 | 0.500 ms/条 | +0.14 ms/条 |
| `SetPinned` / `Touch` / `Delete` | 0.39 / 0.41 / 0.02 ms/条 | 0.39 / 0.42 / 0.02 ms/条 | 无 |

归因（在同一已建索引的库上逐个 DROP 对象再测 `Append`×100，见 §4）：
- `idx_entries_source_app` 单个普通索引是 `Append` 的主要增量（+0.18–0.20 ms/条；随机顺序的 btree 插入 + fsync 抖动）。这是
  source_app 索引的固有成本；之前 `note LIKE`/`source_app LIKE` 全表扫的收益（1-hit 57×、0-hit ~90×）远超它。
- `entry_source_names_insert` 触发器：加 `NOT EXISTS` 守卫后增量在噪声内（<0.03 ms/条）；不加守卫时每次 INSERT 都
  `INSERT OR IGNORE`（名表已含该名时是 no-op 但仍要走一次 btree 探测 + 写语句），实测 +0.02–0.04 ms/条。保留守卫。
- note-only FTS 触发器：`WHEN new.note IS NOT NULL` 使普通复制（note 为空）**完全不写 FTS**（增量在噪声内，
  去掉全部 field-FTS 触发器后 `Append` 无变化）；`SetNote` 真实变化时才 delete+insert，+0.14 ms/条。
- 变体对照：所有字段对象都去掉时 `Append` 0.890 ms/条、`SetNote` 0.337 ms/条（同一轮），即总增量 ≈ +0.29 ms/条。

## 1. 根因

`EntryStore.BuildFilterConditions`（`src/Shiyu.Core/EntryStore.cs`）对每个词拼：
`(TextContains OR ExpressionContains OR note LIKE $field OR source_app LIKE $field)`。
3+ 码点词时 `TextContains` 走 `entries_fts`，但 `note LIKE`/`source_app LIKE` 没有索引，SQLite 只能 `SCAN entries`
全表逐行 LIKE；`Find` 还要对全表命中集 `TEMP B-TREE` 排序（`exact_hit` 表达式），`CountMatching` 同样全表。
100k 库 1-hit `Find` 20.4 ms / `Count` 20.9 ms，且窄条（120 ms 防抖）/管理窗（180 ms 防抖）每次搜索同步跑
Find+CountMatching，合计 ~41 ms；500k 线性外推 ~200 ms。

## 2. 改法

### 2.1 模式（`EntryStoreSchema.CreateFieldSearchIndex()`，在 `Migrate()` 末尾无条件调用）

```sql
CREATE TABLE IF NOT EXISTS entry_source_names (name TEXT PRIMARY KEY) WITHOUT ROWID;
CREATE INDEX IF NOT EXISTS idx_entries_source_app ON entries (source_app);
CREATE VIRTUAL TABLE IF NOT EXISTS entries_field_fts USING fts5(
    note, tokenize = 'trigram', content = 'entries', content_rowid = 'id');
CREATE TRIGGER IF NOT EXISTS entries_field_fts_insert AFTER INSERT ON entries
WHEN new.note IS NOT NULL BEGIN
    INSERT INTO entries_field_fts (rowid, note) VALUES (new.id, new.note);
END;
CREATE TRIGGER IF NOT EXISTS entries_field_fts_delete AFTER DELETE ON entries
WHEN old.note IS NOT NULL BEGIN
    INSERT INTO entries_field_fts (entries_field_fts, rowid, note) VALUES ('delete', old.id, old.note);
END;
CREATE TRIGGER IF NOT EXISTS entries_field_fts_update AFTER UPDATE OF note ON entries
WHEN old.note IS NOT new.note BEGIN
    INSERT INTO entries_field_fts (entries_field_fts, rowid, note)
    SELECT 'delete', old.id, old.note WHERE old.note IS NOT NULL;
    INSERT INTO entries_field_fts (rowid, note)
    SELECT new.id, new.note WHERE new.note IS NOT NULL;
END;
CREATE TRIGGER IF NOT EXISTS entry_source_names_insert AFTER INSERT ON entries
WHEN new.source_app IS NOT NULL
 AND NOT EXISTS (SELECT 1 FROM entry_source_names WHERE name = new.source_app) BEGIN
    INSERT OR IGNORE INTO entry_source_names (name) VALUES (new.source_app);
END;
CREATE TABLE IF NOT EXISTS entry_search_state (id INTEGER PRIMARY KEY CHECK (id = 1));
```

- **note 单独一份 trigram FTS**（外部内容 `content='entries'`）：只索引备注；`WHEN new.note IS NOT NULL` 使 note 为空的
  普通复制完全不碰 FTS（不加条件时每条 INSERT 都写 FTS，db-3 实测 +0.165 ms/条）。`entries_field_fts` 是稀疏索引：
  `docsize` 里只有含非空 note 的行，FTS5 的 `delete`/`update` 命令对“只写过部分行”的 trigram 外部内容表工作正常
  （已用 `integrity-check`（rank 0）验证；rank 1 校验只适用于全量 rebuild 的索引，稀疏索引会报错，属预期）。
- **source_app 不建 FTS**：建普通索引 `idx_entries_source_app(source_app)` + 小名表 `entry_source_names`（只存 DISTINCT
  来源名，量级几十行）。写入时由 `entry_source_names_insert` 触发器同步（只增不减，保留旧名无害，空名也只占一行）。
  `source_app` 在整个 Core 里从不 UPDATE（grep 确认：唯一 `source_app =` 出现在 `ExpressionBook.cs` 的 WHERE/SELECT
  条件，不是赋值；所有写入路径是 `Append`/`AppendFiles`/`AppendImage`/`ImportEntry`/`ImportMappedEntry`/
  `TranslationHistory.Log`/`ExpressionBook.Save` 的 INSERT），所以名表只需 INSERT 触发器，无需 update/delete。
- **幂等、不抬 `SchemaVersion`（仍 18）**：DDL 全部 `IF NOT EXISTS`；首次回填与标记 `entry_search_state` 在**同一个事务**
  里——`CREATE …` 之后若 `entries_field_fts` 表原本不存在，或 `entry_search_state` 没有 `id=1` 行，则执行
  `INSERT OR IGNORE INTO entry_source_names … SELECT DISTINCT source_app …` +
  `INSERT INTO entries_field_fts(entries_field_fts) VALUES ('delete-all')` +
  `INSERT INTO entries_field_fts(rowid, note) SELECT id, note FROM entries WHERE note IS NOT NULL` + 写标记，再提交；
  中断则整体回滚（含 CREATE，SQLite DDL 可回滚），下次打开看到表/标记缺失自动重跑。
  已回填的库再次打开：8 条 no-op `IF NOT EXISTS`（~0.06 ms）+ 一次标记查询（~0.005 ms），不 rebuild、不写库、
  `schema_version`/`user_version` 不变。
  旧版 0.18.6 打开新库：触发器已在库里，旧版 INSERT/UPDATE note 会自动同步 FTS 和名表（旧版不写 `entry_search_state`，
  但标记仍在，重开不重灌）。
- 为什么用 `delete-all` + 按 `note IS NOT NULL` 稀疏灌入，而不用 `rebuild`：`rebuild` 会把 note 为 NULL 的行也写成
  空文档进 `docsize`，稀疏触发器的 `delete` 命令会因找不到对应行而报错（实测）；`delete-all` 后再 `INSERT … SELECT`
  与触发器写入的行集严格一致（只含有 note 的行），且 `integrity-check`（rank 0）通过。

### 2.2 查询重写（`EntryStore.BuildFilterConditions`）

3+ 码点词（`term.EnumerateRunes().Take(3).Count() == 3`，与 `TextContains` 同款）时，词条件由

```
(TextContains OR ExpressionContains(field) OR note LIKE field OR source_app LIKE field)
```

改为 **OR-IN 形式**：

```
(id IN (SELECT rowid FROM entries_fts WHERE entries_fts MATCH $ftsQuery{i})
 OR id IN (SELECT rowid FROM entries_field_fts WHERE entries_field_fts MATCH $fts{i})
 OR id IN (SELECT id FROM entries WHERE expression_original IS NOT NULL AND expression_original LIKE $field{i} ESCAPE '\')
 OR source_app IN (SELECT name FROM entry_source_names WHERE name LIKE $field{i} ESCAPE '\'))
```

- `$fts{i} = "\"" + term.Replace("\"","\"\"") + "\""`（同 `TextContains`：整句双引号，用户输入里的引号/运算符/通配符
  全按字面）；`$field{i}` 仍是 `%EscapeForLike(term)%`。`source_app` 的 `LIKE` 在名表（几十行）上做，ASCII 大小写
  不敏感与旧版 `source_app LIKE` 一致，`% _ \` 经 `EscapeForLike` 转义后按字面。
- 2 码点及以下：保持原 LIKE 路径（单字符 `source_app` 不参与，`term.Length > 1` 语义不变）。
- `source_app` 的空名守卫：`term.Length > 1`（3+ 码点恒真，保留判断与旧语义一一对应）。
- `CountMatching` 复用 `BuildFilterConditions`，自动获得同一查询计划与加速；`Search()` 未改。
- 为什么 OR-IN 而不是 `UNION`：`UNION` 让计划器走 `MERGE (UNION)` + 外层按 rowid 取数，失去 `MULTI-INDEX OR`
  的每分支索引定位（db-3 实测 1-hit `Find` 11.85 ms，OR-IN 0.31 ms）。
- 为什么 source_app 走名表 + `IN` 而不是也进 FTS：`source_app` 只有几十个不同值；名表 `LIKE` 只扫几十行，
  命中后 `source_app IN (…)` 走 `idx_entries_source_app` 等值查找（`FOR COUNT` 计划为 covering index）。若把
  `source_app` 放进 FTS，要么每次复制都写 FTS（+0.165 ms/条写放大），要么另做稀疏更新触发器且 `source_app` 从不
  UPDATE 的前提下收益有限；实测名表方案 `Find`/`Count` 与双列 FTS 同量级（0.2–0.3 ms 对 1-hit/0-hit，`chrome`
  Count 3.4 ms），且普通复制零 FTS 写入。
- 组合筛选的已知边界：带 `Kind`/`From` 或命中集很大（如 `chrome` 6 万行）时，计划器走 `idx_entries_kind_created` /
  `idx_entries_created_at` 后仍全量过滤 + `TEMP B-TREE`，与旧版同量级或略好（`Find chrome` 68→64 ms、`Count` 18→3.4 ms；
  `Find 1hit + Kind=Text` 32.7→31.0 ms、`Count` 同；`many-from` `Find` 45.0→34.4 ms）。这些组合不是本 PR 的目标，
  如实记录。

## 3. 验证

### 3.1 语义等价

- `FieldSearchTests`（`tests/Shiyu.Core.Tests/FieldSearchTests.cs`，10 个测试）：
  1. note 匹配：`&`、引号、`%`/`_`/`\` 字面、中文 2 字（LIKE 路径）/3 字（FTS 路径）、`%%%`/`___` 不误配。
  2. source_app 匹配：大小写不敏感（`Chrome`/`chrome`/`CHROME`）、`%`/`_` 字面（`50%`、`0%_a`）、不存在名 `webs`、
     中文 `微信`、单字符不参与来源匹配。
  3. `SetNote` 后旧词不再命中、新词命中；`SetNote(null)` 清空。
  4. `Append`/`AppendImage`/`AppendFiles`/`ImportEntry` 后来源名可搜；`ImportEntry(Note=…)` 备注可搜。
  5. `Find`/`CountMatching` 与「旧 LIKE 版 SQL」逐条等价：30 行混合库 + 8 个来源名 + 备注含特殊字符/中文/引号/
     emoji/多词 + 表达式/标签/置顶，40 个查询（含 2 字、1 字、中文、通配符、emoji、多词 AND、不存在的词）逐个断言
     id 序列（含顺序）与计数相等；另加 5 个与 `Kind`/`Tag`/`From`/`To` 组合的等价断言。
  6. 多词 AND、引号整句、空结果。
  7. `Reopening_does_not_rebuild_or_bump_the_schema_version`：二次打开 `schema_version`、`user_version`(18)、
     `docsize`、名表行数均不变。
  8. `A_library_stamped_version_18_without_the_field_index_gets_it_and_backfills_once`：模拟 0.18.6 库（对象全删、
     `user_version=18`），重开补建并回填一次；旧版写入（触发器已在库）自动同步；再开不重复。
  9. `A_library_whose_backfill_was_interrupted_finishes_on_the_next_open`：模拟回填被杀（状态/内容删、表保留），
     下次打开自动补齐。
  10. `Three_character_queries_use_the_field_index_and_the_source_index_instead_of_a_scan`：EXPLAIN 计划命中
      `entries_field_fts` / `entry_source_names`。
- 100k 副本：同一份库在改前（master DLL）与改后（本分支 DLL）各跑 19 个查询（含 `Find` 前 100 行 id 序列与
  `CountMatching`），38 个结果文件**逐字节相同**（`find-*.txt`/`count-*.txt`：1hit/0hit/many/src-*/note-none/
  2char/2char0/1char/two + 5 个组合过滤）。
- `UpgradeFixtureTests`：全部 v1–v17 历史 fixture 迁移 + 二次启动断言通过（索引计数断言 10 → 11，新增
  `idx_entries_source_app`；FTS shadow 表不算 `type='index'`）。

### 3.2 性能（100k 副本，Release，中位）

见 §0 表；`Find` 1-hit 20.37→0.36 ms、0-hit 20.97→0.24 ms、`Count` 同项 20.88→0.28 / 20.06→0.11 ms；
`Find`/`Count` 不存在的来源名 19.97/19.98→0.22/0.11 ms；`note` 0 命中 20.00→0.20 ms；`many`（2 万命中）
45.15/26.58→34.61/16.06 ms；`chrome` Count 17.92→3.40 ms；2 字/1 字不变。`Search()` 未改。

### 3.3 打开/回填成本

- 二次打开：改前 1.56 ms、改后 1.61 ms（仅 no-op DDL + 标记查询）。
- 首次打开（建对象 + 回填）：改前 498.72 ms、改后 565.28 ms（+~66 ms；空 note 库的下界）。回填本身在
  单独探测里为 ~61 ms（100k 行、note 全空）。含真实备注的库回填时间与 FTS 体积按 note 总量线性增长（见残余风险）。
- 100k 空 note 库：`entries_field_fts_docsize` 0 行、名表 3–4 行；`idx_entries_source_app` ~1.4 MB。
  真实含备注库 FTS 体积 ≈ note 字节量级（trigram 索引通常与文本同量级或略大）。

## 4. 写放大与归因

同 §0 表。补充归因实验（同一库逐个 DROP 对象后 `Append`×100 / `SetNote`×100 中位，ms/条）：

| 变体 | Append | SetNote |
|---|---:|---:|
| 全部对象（full） | 1.175 | 0.565 |
| 去掉 `idx_entries_source_app` | 0.930 | 0.468 |
| 去掉名表触发器（保留索引） | 1.149 | 0.457 |
| 去掉名表触发器 + 索引 | 0.974 | 0.473 |
| 去掉 field-FTS 三个触发器 | 1.223 | 0.357 |
| 去掉名表触发器 + field-FTS 触发器（保留索引） | 0.990 | 0.341 |
| 全部字段对象去掉（基线） | 0.890 | 0.337 |

（单次实验噪声约 ±0.05–0.15 ms/条，看量级：`Append` 的主要增量来自 `idx_entries_source_app` 普通索引维护 →
+0.15–0.20 ms/条；`SetNote` 的增量来自稀疏 FTS 的 delete+insert → +0.14–0.23 ms/条；note 为空的 `Append` 不写
FTS、名表触发器加 `NOT EXISTS` 后只多一次小表覆盖索引点查，增量很小。）
这是「source_app 走普通索引」的固有写成本，换来 `Count` `chrome` 17.9→3.4 ms、不存在名 20→0.11 ms；
若改回把 source_app 并入 FTS，写放大更大（db-3 实测每条 INSERT 都写 FTS +0.165 ms，且需要 3 个触发器）。

## 5. 残余风险与未做项

- **真实库 note 非空**：100k 副本 note 全空，FTS 体积与首次回填时间是**下界**；真实含备注库首开回填会按 note
  总量线性变长（一次性、事务内，中断自动重跑），FTS 文件占用约为 note 字节量级。未在真实含备注大库上复测。
- **来源名很多时**：`entry_source_names` 很小（几十行）时 `name LIKE` 是常数级；若极端用户有成千上万个不同
  `source_app`，`LIKE` 扫描 + `IN` 列表会变大（仍是几十 KB 级，未实测 1 万+ 名的极端情况）。
- **`source_app` 从不 UPDATE 的前提**：名表没有 update/delete 触发器。已 grep 全部 Core（含 `ExpressionBook`、
  `TranslationHistory` 等所有 INSERT 路径）确认不存在 `UPDATE entries SET … source_app`；若未来新增改 source_app
  的写路径，必须同时更新名表（或届时补触发器）。名表只增不减，保留旧名无害。
- **未做 D2（2 字 exact 短路 / 2 字 Count）**：2 字 `Find`/`Count` 仍 ~80/23 ms；`Search()` 未改；未做 500k 实测。
- **组合筛选**：带 `Kind`/`From` 且命中集很大时（如 `chrome` + `From`）计划器仍走其它索引 + 全量过滤 + 排序，
  收益有限（如实测）；本 PR 只把「3+ 词字段匹配」从全表扫描变为索引查找。
- **旧版写兼容**：0.18.6 打开新库时触发器在库内会自动同步；若某天 `entries_field_fts` 被外部工具删除但
  `entry_search_state` 仍在，`CreateFieldSearchIndex` 会因表缺失触发回填（`fresh` 判断）——被手工删过 FTS 表
  且标记仍在的库会被重灌（仅表缺失时；若表在但内容被清空且标记在，不会重灌——与既有 `entries_fts` 同级的信任边界）。
- 未测 WPF 端到端搜索卡顿（结论基于 `Find`/`CountMatching` 在 UI 线程同步调用与 120/180 ms 防抖路径的 DB 时间）。

## 6. 验证命令与结果

```powershell
# 在 worktree（分支 10wh/field-search-fts）：
dotnet build Shiyu.sln -c Release          # 0 errors；1 pre-existing warning (ImageEntryTests.cs:418 CS0649，master 同)
dotnet test Shiyu.sln -c Release --no-build # Core 2971（含 FieldSearchTests 10、UpgradeFixtureTests）、Windows 109、App 230 全绿
```

（全量测试首轮 `UpdateApplyTests.A_late_locked_file_rolls_back_changes…` 曾因并发/时序抖动失败一次，单跑与复跑均过；
与 master 同测试在 CI 上偶发，属已知抖动，见 PR。最终结果以 CI 为准。）

基准复现：`%TEMP%\10wh-r3-fts-bench-{before,after}`（引用 master DLL / 本分支 DLL 的同一份 `Program.cs`），
分别对 `%TEMP%\10wh-r3-fts-work\{b,a}-{read,write,open}` 下的私有 100k 副本运行 `read`/`writes`/`open` 模式。
