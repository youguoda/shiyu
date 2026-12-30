# 10WH · 原图清扫批量化（RetentionService.Sweep / EntryStore.ClearOriginals）

分支：`10wh/retention-batch`（基于 `master e0c8ec2`）  
改动：
- `src/Shiyu.Core/EntryStore.cs`：新增 `ClearOriginals(IReadOnlyCollection<long> ids)`（`ClearOriginal(long)` 保持原样）。
- `src/Shiyu.Core/RetentionService.cs`：`Sweep` 每批（200 条）先把本批的文件判定/删除全部做完，收集「已删或已不存在」的 id，再用一次 `ClearOriginals` 清路径。
- `tests/Shiyu.Core.Tests/RetentionTests.cs`：新增 5 个测试。
- 未改 `SweepHistory`、未改 `RetentionModule` 调度语义、未改 schema / 迁移版本。

## 根因

`RetentionService.Sweep`（启动时后台立即跑一次、之后每 24h）按 200 条一页遍历过期原图（`ImagesWithOriginalsBefore`），对每张图 `File.Exists(path)` → `archive.Delete(path)` → `store.ClearOriginal(entry.Id)`。  
`EntryStore.ClearOriginal` 每次调用都是一次独立 `Write` → 独立 WAL 写事务 + `synchronous=FULL` fsync。10k 张原图 backlog（文件已缺失的 reclaimed 路径）下，实测端到端 **4.2–4.5 s**，其中清路径子步 **3.46 s**（逐条 fsync 占绝对大头），而文件检查只 ~0.25 s、分页查询 ~0.06–0.08 s。

## 做法

1. **`EntryStore.ClearOriginals(ids)`（新方法，公开）**：单条 SQL、单次 `Write`（一个事务、一次 `Changed`）：

   ```sql
   UPDATE entries
   SET original_path = NULL
   WHERE id IN (SELECT value FROM json_each($ids));
   ```

   - 逐条等价于对每个 id 调 `ClearOriginal`：只把 `original_path` 置 NULL（不动 `image_width/height`、缩略图、条目本体），不存在的 id 自然被忽略。
   - 空集合直接返回：不写库、不发 `Changed`。
   - 参数用 `JsonSerializer.Serialize(ids)` 绑一个 `$ids` 参数（`json_each` 在 `TranslationLog` 里已有同样用法）。
   - `ClearOriginal(long)` 单条方法保持原样（其它调用方与测试不变）。

2. **`RetentionService.Sweep` 每页一批**：

   ```
   while (true) {
       batch = ImagesWithOriginalsBefore(cutoff, 200, keepFavorites, keepPinned, after)
       if (batch.Count == 0) break;
       toClear = []
       foreach (entry in batch) {            // 纯文件 IO，全在事务/锁之外
           if (!File.Exists(path)) { toClear.Add(id); reclaimed++; continue; }
           if (archive.Delete(path)) { toClear.Add(id); removed++; }
       }
       if (toClear.Count > 0) store.ClearOriginals(toClear);   // 一页一次写、一次 Changed
       if (batch.Count < BatchSize) break;
       after = PageCursor.Of(batch[^1]);
   }
   ```

   - 顺序不变：先处理文件（判定/删除），再清路径；`File.Exists` 与 `archive.Delete` 都在 store 的锁和事务之外。
   - 文件被占用（`archive.Delete` 返回 false）不进 `toClear`：保留 `original_path`、下次 sweep 再试；游标照常推进，整页被锁也不会挡住后面的页（既有测试覆盖）。
   - 中断语义与原来方向一致，只是窗口从「单行」变成「至多一页（200 行）」：文件已删、清路径事务未提交时，留下的行仍指向不存在的文件，任何读路径都已能处理（`Entry.HasOriginal` 检查 `File.Exists`），下一次 sweep 的 `!File.Exists` 分支会清掉它；不会留下无人认领的文件。
   - `Changed` 从「每行一次」降为「每页一次」（10k 张 50 页 → 50 次而非 10,000 次）；订阅方只是重读列表/窄条。
   - 分页、保护（`keepFavorites`/`keepPinned`）、`removed`/`reclaimed` 计数、`RetentionResult` 语义均不变。
   - 没有采用「`RunInTransaction` 包裹 200 次 `ClearOriginal`」的原型方案：单 SQL 更窄（一页一条语句），且没有引入 Core 之外对 internal 事务 API 的依赖。

## 前后数字

环境：i5-12600KF（16 逻辑核）、Windows 11、NVMe、OS 文件缓存热、Release。  
数据：100k 混合库副本（`100,103` 条，`kind=1` 图片 10,000 张，1.27 GB，schema v18，无实验性附加索引）；每轮前 `UPDATE entries SET original_path = 'C:\imgs\' || id || '.png' WHERE kind = 1` 重置为「10k 张有 original_path 且文件不存在」的最坏 backlog（与 `oneshot-2` 基线同口径）。  
工具：`%TEMP%\10wh-retention-bench`（独立 Console，引用本工作树 `Shiyu.Core`；日志在 `%TEMP%\10wh-retention-bench\logs\`）。「修复前」是在同一程序里复刻旧 `Sweep` 循环（逐行 `ClearOriginal`），与「修复后」的真实 `RetentionService.Sweep` 交替在同一条连接、同一个库上跑。

### 端到端 `Sweep`（10k 张 backlog）

| 运行 | 修复前（逐条 ClearOriginal） | 修复后（每页 ClearOriginals） | 倍数 |
|---|---:|---:|---:|
| 配对 1 | 4.530 s | 0.461 s | 9.8× |
| 配对 2 | 4.465 s | 0.457 s | 9.8× |
| 配对 3 | 4.166 s | 0.434 s | 9.6× |
| 顺序基线 3 次 | 4.226 / 4.259 / 4.179 s | 0.483 / 0.433 / 0.437 s（5 次：另 0.422 / 0.418） | ~9.7× |
| **中位** | **4.24 s**（6 次，范围 4.17–4.53） | **0.442 s**（13 次，范围 0.418–0.485） | **~9.6×** |

修复后一次 `Sweep` 内部三段（5 次，`batched.log`）：分页查询 **59–81 ms**（中位 60）、`File.Exists`/删除 **258–267 ms**（中位 264）、`ClearOriginals` **114–141 ms**（中位 117）。旧实现对应清路径子步 3.46 s（见下），单这一段的收益约 25–30×，端到端因文件 IO 与分页查询不变而落在 ~9.6×。

### 清路径子步（10k id）

| 方式 | 耗时 | 相对逐条 |
|---|---:|---:|
| `ClearOriginal` 逐条 × 10k | 3.459 s | 1× |
| `ClearOriginals` 单 SQL × 10k（一条语句） | **0.141 s** | **24.5×** |
| `ClearOriginals` 200/页 × 50 页（Sweep 实际用法） | **0.124 s** | **27.9×** |

`ImagesWithOriginalsBefore` 50 页走完 10k 行：74 ms（同一副本、热缓存）。

## 恶劣条件

- **10k backlog**：见上表（4.24 s → 0.442 s，9.6×）。
- **锁定文件**：`archive.Delete` 返回 false 的条目保留 `original_path` 且不进本批 `toClear`；下轮 sweep 重试。既有 `A_full_page_of_locked_originals_does_not_hide_later_expired_images`（整页 200 条被锁仍能清后续页）与新增 `A_page_mixing_deletable_missing_and_locked_originals_clears_only_what_is_gone`（同页混合可删/缺失/被占）都通过。
- **中断恢复**：新增 `An_interruption_between_batches_is_tidied_by_the_next_sweep`：250 条 backlog，首批 200 条提交后（在 `Changed` 处理器里模拟）抛错中断 → 剩余 50 条仍指向原图，重跑 `Sweep` 清完 50 条、目录为空、无残留引用。
- **空/未知 id**：`ClearOriginals([])` 不写、不发 `Changed`；包含不存在 id 时只清真实存在的行，仍只发一次 `Changed`。
- **500k 库**：本次未重新生成 500k 库实测（生成需 ~6.4 GB / ~126 s，原 500k 规模库是 `StorageScaleTests`/`scale-500k.log` 的一次性数据，已自行清理；当前磁盘余量不宜再放两份）。按机制外推：清路径成本随行数线性（10k → 0.141 s，500k 全 backlog 约 7 s 量级，逐条则为 ~170 s），文件检查同样线性（10k → 0.26 s），分页查询按 `(created_at, id)` 游标每页 200 行、走索引；真实 500k 库的 `Sweep` 收益只会比 10k 更大，绝对耗时随 backlog 行数与磁盘 IO 线性增长。
- **并发/锁**：`EntryStore` 的 `_gate` 纪律未变；`ClearOriginals` 一页只拿一次锁、执行一条语句；`Changed` 在锁外、事务提交后触发一次，handler 回调 store 不会死锁（既有并发/事件测试全绿）。
- **磁盘/事务**：每页一个事务，一页全有或全无；没有把文件 IO 放进事务/锁，长 IO 不会阻塞 UI 线程的读。

## 测试

`tests/Shiyu.Core.Tests/RetentionTests.cs` 新增 5 个：

1. `A_whole_batch_of_originals_is_cleared_and_counted`：正好 200 条（一整页）待清，`Sweep` 后 `Removed=200`、`Reclaimed=0`、文件目录为空、全部 `OriginalPath=null`、`ImagesWithOriginals()` 为空。
2. `A_page_mixing_deletable_missing_and_locked_originals_clears_only_what_is_gone`：同一批里 3 可删 + 2 缺失 + 1 被打开句柄锁住：`Removed=3`、`Reclaimed=2`、可删/缺失的清路径、被占的保留路径且文件仍在；释放句柄后下一轮 `Removed=1` 并清掉。
3. `A_sweep_reports_Changed_once_per_batch_rather_than_once_per_original`：450 条缺失 → 3 页（200+200+50），`Changed` 恰好 3 次（旧实现为 450 次）。
4. `ClearOriginals_clears_the_given_ids_in_one_report_and_ignores_empty_or_unknown_ids`：空集合 no-op 且 0 次 `Changed`；两真 id + 一个不存在的 id → 只清两行、未知 id 被忽略、`Changed` 1 次、第三行不动。
5. `An_interruption_between_batches_is_tidied_by_the_next_sweep`：首批提交后抛错中断，下一轮补清剩余 50 条、文件与引用都干净。

既有 `RetentionTests` 其余 17 个（含 SweepHistory、保护、锁定整页、中断恢复、幂等等；该类现共 22 个）与全部 Core/Windows/App 测试保持通过。

## 检查与探针

- `dotnet build Shiyu.sln -c Release`：0 警告 0 错误。
- `dotnet test Shiyu.sln -c Release --no-build`：Core **2824**（基线 2819 + 新增 5）/ Windows 93 / App 211 全绿，0 失败 0 跳过（`RetentionTests` 22 个全过）。
- `dotnet build src/Shiyu.App/Shiyu.App.csproj -c Debug`：0 警告 0 错误。
- `run-all.ps1 -SkipCoexistence -Strict -Name "retention"`：PASS 4 / FAIL 0 / SKIP 0。
- `probe-bigdata.ps1`（20000 条，不在 run-all 白名单、直接调用）：4 项全 PASS；7 天保留期清扫 180 ms（预算 10000 ms），保留 3128/3128、精确 id 一致。注：该探针的 `retention` 走的是 `SweepHistory`（本次未改），用于确认未回归。
- `tools/checks/no-silent-catch.ps1`、`no-hardcoded-tokens.ps1`、`scan-release-overrides.ps1`：全部 clean。

## 残余风险（Low）

1. 中断窗口从「1 行」变为「至多 1 页（200 行）」指向已删文件：读路径已按 `File.Exists` 容忍，下轮 sweep 自愈（与改动前承诺同一方向）；极端情况下用户在下一次启动 sweep 前打开这些行，会看到「原图缺失」而不是无图——与现有中断态表现一致。
2. `Changed` 频次降低：一次 `Sweep` 从每行一次变为每页一次。仓库内 `Changed` 订阅方都是「失效重读」，没有依赖逐行事件计数的逻辑；测试断言了每页一次。
3. `ClearOriginals` 依赖 SQLite 内置 JSON1（`json_each`）：随包的 Microsoft.Data.Sqlite/SQLite 3.53.3 自带，`TranslationLog` 已用同一函数；既有测试全绿。
4. 基准为热 OS 缓存下的合成 100k 库、reclaimed（文件缺失）路径；真实删除文件时每张多一次 `File.Delete`，端到端差距会按文件 IO 占比缩小，但清路径子步的 ~25× 不变。冷盘、断电未测；500k 库未重测（理由见上）。
5. 未改 `SweepHistory`（其 3.9 s 主要是 FTS 触发器，单独优化只 ~1.2×，不在本次范围）。
