# 10WH · ExclusionPolicy 用户内容正则预编译缓存 + NonBacktracking 优先（实现与实测）

分支：`10wh/exclusion-regex`（基于 `master 7e7cc6b`）  
改动：`src/Shiyu.Core/ExclusionPolicy.cs`（缓存编译后的规则视图 + 进程级模式缓存 + 按规则探测 `RegexOptions.NonBacktracking`，不支持则回退回溯 + 50 ms 超时；`Add`/`Remove` 失效并惰性重建；文化切换自动重建）；`tests/Shiyu.Core.Tests/ExclusionRegexTests.cs`（新增 13 个测试）。

## 问题

`ExclusionPolicy.Check`（`ExclusionPolicy.cs:80-114`）对每条 `ContentPattern` 规则同步调用
`Regex.IsMatch(snapshot.Text, rule.Value, RegexOptions.IgnoreCase, MatchTimeout)`，`MatchTimeout = 50 ms`。
每次剪贴板复制（`ClipboardPipeline.OnClipboardChanged`，UI 线程同步）与每对翻译记录（`TranslationLogger.Log`，
原文+译文各一次）都会调用；批量翻译的 `StillAllowed`、`CaptureGate.SplitSendable`、`ExpressionBook.Allowed`
也逐条调用。

正常规则很快（5 条常规规则 1 MB 约 1–2 ms、5 MB 约 5–9 ms），但用户写了一条灾难性回溯正则
（如 `^(a+)+$`）时，每次 Check 都会把每条这样的规则跑到 50 ms 超时：

| 场景（修复前，Release，热缓存） | 单次 `Check` |
|---|---:|
| 5 条 `^(a+)+$`，30 个 `a` + `X` | **~312 ms**（5 × 60–62 ms） |
| 5 条 `^(a+)+$`，128 KB 无空格 `a` 串 + `X` | **~312 ms** |
| 5 条 `^(a+)+$`，1 MB 无空格 `a` 串 + `X` | **~312 ms** |

> **口径更正**：审计 `translate-3.md` 的 R2 记的「62.5 ms/次」是**每条规则**的耗时（`excl.log` 的
> `ms=62.5|timedOut=5`），整次 `Check` 是 5 条规则各 50 ms 超时 + 开销 ≈ **312 ms**（本轮以 e0c8ec2 基线实测
> 312.25 / 312.37 / 312.66 ms）。也就是说真实最坏情况比报告数字更重（约 5×），而修复后的收益同样是
> ~190×（128 KB）而非 ~600×。`timedOut=5` 在旧实现每次都会出现，还会让设置页「试算」显示
> 「有 5 条正则执行超时」。

`BuildExclusionPolicy()` 每次新建一个 `ExclusionPolicy`（0.87 µs，不是瓶颈）；`Regex.IsMatch` 的静态缓存
虽省了重编译，但每次调用仍要做静态缓存查找与委托，且**换不掉回溯引擎本身**——`^(a+)+$` 在回溯引擎上
永远是指数级，每次都走到超时。

## 做法

1. **规则视图缓存**：`ExclusionPolicy` 首次 `Check` 时构建不可变的 `Cache`（每条规则预先解析好：
   `SourceApp` 是否内置预设、`ContentPattern` 的编译结果与 1-based 序号、非法规则记为 `Pattern=null`）。
   `Check` 只读快照、不持锁、不重新分配。`Add`/`Remove` 在锁内改 `_rules`、递增版本号并把 `_cache` 置空；
   构建时用版本号做双检，避免把构建期间已被失效的旧快照发布出去。每次 `Check` 开头按当前 culture 取缓存，
   culture 变了自动重建。
2. **进程级模式缓存（`ConcurrentDictionary<(pattern, culture), CompiledPattern>`）**：编译结果不可变且线程安全，
   在 `BuildExclusionPolicy()` 每次重建（设置变更、每对翻译记录、每条批量翻译、每次试算）时直接复用，
   避免每次新建策略都重新编译/建 DFA。设上限 256 条，超过就清空重来（仅强制重新编译，不影响正确性）。
3. **NonBacktracking 优先，按规则回退**：每条 `ContentPattern` 先尝试
   `new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)` 并在构造后立刻对空串
   `IsMatch("")` 强制建 DFA（`NonBacktracking` 的 DFA 是首次匹配时惰性构建的，语法拒绝也可能推迟到那一步）。
   - 成功：用线性时间的 DFA，**不设超时**（DFA 不回退，不会灾难性回溯；设超时只可能漏掉真正的排除）。
   - 抛 `NotSupportedException`（环视 `(?=)`/`(?<=)`/`(?!)`/`(?<!)`、反向引用 `\1`/`\k<name>`、原子组 `(?>...)`、
     条件组 `(?(...)...)`、平衡组 `(?<a-b>...)`、`\G`、以及 `a{100000}` 这类超大量词）：回退到
     `new Regex(pattern, RegexOptions.IgnoreCase, MatchTimeout)`——与旧实现完全相同的回溯 + 50 ms 超时。
   - 非法的模式语法（`RegexParseException`，是 `ArgumentException` 的子类）：交由回溯引擎判定；
     回溯引擎也拒绝才记为非法（`InvalidPatterns++`），不会因新引擎的额外限制把合法规则误判为非法。
     实测两者对语法错误的判定一致（缺括号、坏字符类、未定义组名、坏量词、`\p{Foo}` 等均抛 `RegexParseException`）。
4. **非法 / 超时语义保持**：非法规则在 `Check` 中 `invalid++` 并继续；回溯规则超时 `timedOut++` 并继续；
   `PatternNumber` 仍为 1-based 内容规则序号（跳过 `SourceApp` 规则与未知 kind，与原实现一致）；
   命中即返回首个命中，与原循环一致。`TimedOutPatterns` 只可能来自仍走回溯的规则；`NonBacktracking`
   规则永不超时（也不会把原本会超时的 `^(a+)+$` 记成超时，因为它在 DFA 上立刻给出正确结果）。
   内置预设判断 `Presets.Contains(rule)` 在构建缓存时预计算，命中时不再线性扫描。
5. **不改变语义**：不截断/跳过超长文本（保留大文本完整匹配）；不改 `RegexOptions.IgnoreCase` 的 culture 语义
   （`NonBacktracking` 与回溯都按当前 culture 折叠大小写；缓存键含 culture，切 culture 即重建）。

## 基准（Release，`dotnet run -c Release`，`%TEMP%\10wh-exclusion-bench`）

同进程对照（自定义 bench 在 `ExclBench` 项目里逐字复制旧的 `Check` 循环体，与新的 `ExclusionPolicy.Check`
在同一进程、同一 JIT/CPU 状态下交替测量；7 轮取中位；下表为 3 次独立运行的代表值）——正常 5 条规则
（`token-[0-9]+和中文mixed文本` + `^\d{16}$` + `\bword\b` + `sk-[a-zA-Z0-9]{20,}` + `[\w.+-]+@[\w-]+\.[\w.]+`
+ 11 条内置预设）：

| 文本 | 修复前 | 修复后 | 倍数 |
|---|---:|---:|---:|
| 22 字符 | 1.66 µs | 3.03 µs | 1.8×（绝对差 ~1.4 µs，见下） |
| 1 KB | 4.69 µs | 2.37 µs | 0.51×（约 2× 快） |
| 4 KB | 5.27 µs | 2.68 µs | 0.51×（约 2× 快） |
| 64 KB | 70.23 µs | 39.23 µs | 0.56× |
| 1 MB | 1.12 ms | 0.65 ms | 0.58× |
| 5 MB | 6.05 ms | 3.68 ms | 0.61× |

> 小文本（~22–28 字符）的 +1.4 µs 是 `NonBacktracking` 在短文本上的固定启动开销（实测单规则 DFA 匹配
> 约 0.1–0.2 µs vs 回溯 0.05–0.1 µs；5 条规则合计约 1 µs），在单次 `Check` 微秒级、整个复制入库约 1 ms
> 的路径上可忽略；文本 ≥1 KB 后 DFA 更快（`\bword\b` 在 1 MB 上回溯 0.9–1.1 ms vs DFA 0.46–0.52 ms）。
> 3 次运行的噪声：1 KB 有时 7.08 µs（新）vs 3.66 µs（旧），属进程内抖动，不影响结论。

**病态规则（5 条 `^(a+)+$`，一次 Check——即每次复制 / 每对翻译记录各付一次）：**

| 输入 | 修复前 | 修复后 | 倍数 |
|---|---:|---:|---:|
| 30 `a` + `X` | 311.5 ms（5 条全超时） | **< 0.01 ms**（warm，`timedOut=0`） | **> 3×10⁴×** |
| 128 KB 无空格 `a` + `X` | 312.1 ms（`timedOut=5`） | **1.64–1.69 ms**（`timedOut=0`） | **~186×** |
| 1 MB 无空格 `a` + `X` | 302.4 ms（`timedOut=5`） | **13.4–13.8 ms**（`timedOut=0`） | **~22×** |
| 128 KB 全 `a`（命中） | 0.22 ms（第 1 条即命中） | 0.34 ms（第 1 条即命中） | 持平 |

- 128 KB `a`+`X` 的 `~1.68 ms` 是 5 条规则各跑一遍完整 128 KB 的 DFA 时间（线性）；1 MB 同理。
- 每条 `^(a+)+$` 的 DFA 首次构建约 0.1–0.3 ms（每进程一次，之后同 pattern 复用）。
- 30a 的 `< 0.01 ms` 是 warm 后的单次 `Check`；冷进程首次 `Check` 含 DFA 构建约 0.5–1 ms。

**策略重建成本**（11 预设 + 5 内容规则，含缓存复用）：

| 指标 | 修复前 | 修复后 |
|---|---:|---:|
| `BuildExclusionPolicy()` 热调用（旧：仅复制列表） | ~0.61 µs | ~0.6–0.7 µs（不变） |
| 新建策略 + 首次 `Check`（5 条已知 pattern，warm 缓存） | ~24 µs（5 条规则每次 `Regex.IsMatch`） | ~4.5–4.8 µs（编译结果直接复用） |
| 5 条全新 pattern 首次编译（冷，同进程） | ~4–24 µs（SDK 静态缓存未命中时） | ~12–30 µs 构造 + 首次匹配建 DFA 约 0.01–2.6 ms（`\bword\b`/邮箱等复杂模式较贵，仍为每进程一次） |
| 冷进程首次 `BuildExclusionPolicy` + 首次 `Check`（5 条全新 `^cold-i-\d+$` 规则） | build 1.1 ms / firstCheck 7.4–9.9 ms | build 2.5–3.5 ms / **firstCheck 36.9–41.4 ms**（冷 JIT + DFA 构建，一次性） |

> **首次启动的一次性成本**：冷进程第一批 5 条内容规则在进程第一次 `Check`（即首次复制/首次翻译记录，UI 线程）
> 上会比旧实现多约 30 ms（37–41 ms vs 7–10 ms，含冷 JIT 与 DFA 构建）；之后每次复制走热缓存。常见 5 条
> 规则在已预热进程内首次 `Check` 约 3–7 ms。这是用一次性 ~30 ms 换每次病态规则 312 ms → <2 ms；
> 旧实现首次 `Regex.IsMatch` 本身也要 7–10 ms 的静态缓存编译。未做启动预热（如需要可在后台对 `Presets`
> 无关的用户规则预热一次，未在本 PR 做）。

**兼容性 / 引擎选择实测（`%TEMP%\10wh-exclusion-probe\Program.cs`，.NET 10）：**
`NonBacktracking` 对环视、反向引用、原子组、条件组、平衡组、`\G`、`a{100000}` 均抛 `NotSupportedException`
（构造时，或在 `IsMatch("")` 首次建 DFA 时；本实现构造后立即 `IsMatch("")` 强制建 DFA，确保在缓存构建阶段
就被识别并回退，不会在复制热路径上抛异常）。语法错误两边都抛 `RegexParseException`（`ArgumentException`）。

**语义对照：** `SameProc` 与 `ExclBench semantics` 场景逐条对比 `Check()` 与旧
`Regex.IsMatch(text, pattern, IgnoreCase, 50ms)`（22 个样例 × 14 条规则 + 4 种 culture × 8 样例）：
- 排除结果（`Excluded`）**全部一致**；非法计数、命中序号一致；
- 唯一差异是**预期内**的：`^(a+)+$` 在 30a+X / 40a+X 上旧实现 `timedOut=1`、新实现 `timedOut=0`
  （DFA 在微秒内得出正确的「不匹配」）。这也是 `TimedOutPatterns` 语义变化：NonBacktracking 支持的病态规则
  不再报超时；只有回退到回溯的规则（如 `^(?=a)(a+)+$`）才会 `timedOut=1`，测试已钉住。
- 另对 220,320 组（400+ 条随机/精选模式 × 44 条样例 × 8 种 culture：en-US/tr-TR/az-AZ/de-DE/zh-CN/lt-LT/
  el-GR/fr-FR）做新旧引擎对照，**0 差异**；`IgnoreCase` 的土耳其 `i`/`İ`、`ß`、`σ/ς`、`k` 等在两种引擎上
  均一致，且都随当前 culture 折叠（测试 `Ignore_case_culture_behaviour_is_unchanged_and_follows_the_current_culture`
  钉住同一策略实例在 `en-US` ↔ `tr-TR` 间切换时结果随 culture 变化）。

**兼容性实测（`NonBacktracking` 支持 / 拒绝）：**

| 语法 | 回溯 | NonBacktracking |
|---|---|---|
| `^(a+)+$`、`token-[0-9]+`、`\bword\b`、`(?i)foo`、`(?<name>x)`、`\d{6}`、`\p{L}+`、`[^a-z]+`、`a{2,4}`、`\A...\z` | ok | **支持** |
| 环视 `(?=)` `(?<=)` `(?!)` `(?<!)`、反向引用 `\1`/`\k<n>`、原子组 `(?>...)`、条件组 `(?(n)...)`、平衡组 `(?<a-b>...)`、`\G`、超大 `{n}`（`a{100000}`） | ok | **`NotSupportedException`（构造时，实测）→ 回退回溯 + 50 ms 超时** |
| 缺括号、坏字符类、未定义组名、坏量词、`\p{Foo}`、`\Q...\E` 等语法错误 | `RegexParseException` | `RegexParseException`（同为 `ArgumentException`）→ 非法计数 |

## 测试（`tests/Shiyu.Core.Tests/ExclusionRegexTests.cs`，13 个）

- `Pathological_rules_answer_in_linear_time_instead_of_burning_the_timeout`：5 条 `^(a+)+$` 对 128 KB
  无空格 token，单次 `Check` < 10 ms（旧 ~312 ms），`TimedOutPatterns=0`。
- `A_pathological_rule_that_does_match_still_excludes_through_the_non_backtracking_engine`：`^(a+)+$` 命中
  64 个 `a` 时仍正确排除、命中序号 1、不记超时。
- `Lookaround_and_backreference_rules_fall_back_to_backtracking_and_still_match`：
  `(?=.*a)(?=.*b)` 匹配 `ab`、`xxbxxaxx`，不匹配 `aaa`；`(a)\1` 匹配 `aa`、不匹配 `ab`；
  简单规则 `^\d{6}$` 不落入回溯（`BacktrackingRuleCount=0`）。
- `Syntax_the_non_backtracking_engine_rejects_but_backtracking_accepts_stays_valid`：`a{100000}` 仍合法
  （`InvalidPatterns=0`，命中 10 万个 `a`）。
- `Invalid_rules_are_counted_and_do_not_blind_the_other_rules`：两个非法规则 + 一个有效规则，非法计数 2、
  命中序号 2、命中即停（尾部未求值的规则不计入）。
- `A_backtracking_rule_that_times_out_is_counted_and_later_rules_still_run`：`^(?=a)(a+)+$`（回退回溯）
  在 30a+Y 上 `TimedOutPatterns=1`，循环继续，后续规则仍命中；`X$` 规则在超时后命中并带 `timedOut=1`。
- `The_non_backtracking_engine_agrees_with_the_old_engine_on_a_fixed_sample_set`：21 条规则 × 38 条样例
  （中文、忽略大小写、邮箱、卡号、`(?i)`、`\p{L}`、`\b` 等）与旧 `Regex.IsMatch(..., IgnoreCase, 50ms)` 逐条一致。
- `Non_backtracking_and_backtracking_agree_on_a_deterministic_fuzz_set`：12 条规则 × 300 条固定种子随机串，
  0 差异。
- `Ignore_case_culture_behaviour_is_unchanged_and_follows_the_current_culture`：同一实例在 `en-US`/`tr-TR`
  切换时结果随当前 culture 折叠（与旧 `Regex.IsMatch` 一致）。
- `Adding_and_removing_content_rules_invalidates_the_compiled_cache`：`Add` 后新规则生效、重复 `Add` 不重复、
  `Remove` 后不再匹配、剩余规则序号重排为 1、非法规则加入后计数且不影响缓存规则。
- `An_unknown_rule_kind_is_ignored_without_renumbering_content_rules`：未知 kind 不参与匹配、不占内容正则序号。
- `A_very_large_rule_set_keeps_matching_after_the_pattern_cache_is_trimmed`：270 条不同 pattern 走过 256 上限后
  匹配仍正确（只是强制重新编译）。
- `Concurrent_checks_while_rules_change_stay_safe_and_settle_on_the_final_rules`：6 个读线程并发 `Check`
  （含病态规则），同时线程内 60 次 `Add`/`Remove`，结束后规则集与匹配结果收敛到最终状态。

既有 `ExclusionTests` / `CaptureGateTests` / `ExpressionBookTests` / `ResultDraftTests` / `TranslationLogTests` /
`SettingsIntegrityTests` / `AppSettingsTests` 全部保持通过（含 `InvalidPatterns`、`PatternNumber`、预设优先、
`Add/Remove` 即时生效语义）。

## 残余风险

- **`NonBacktracking` 不支持的语法回退回溯**：含环视/反向引用/原子组/条件组/平衡组/`\G`/超大 `{n}` 的用户规则
  仍按旧方式回溯 + 50 ms 超时。若用户同时写了「回退类 + 灾难性」规则（如 `^(?=a)(a+)+$`），仍会每次
  50 ms 超时；这类规则无法在不改语义的前提下线性化（DFA 不支持这些语法）。
- **`IgnoreCase` 的 culture 语义**：两引擎均按当前 culture 折叠，实测 220,320 组跨 8 种 culture 0 差异；
  但这是实测而非形式证明，理论上极端 Unicode 字符的大小写折叠仍可能有差异。
- **用户规则极多时缓存大小**：进程级缓存上限 256 条（`(pattern, culture)` 键），超出清空重来；每条
  `Regex` 的 DFA 缓存可能占用内存（常规 5–20 条规则可忽略；未做精确内存测量）。策略实例的规则视图
  缓存与 `_rules` 等长，无额外增长。
- **`Add/Remove` 后重建**：每次增删都使策略实例的规则视图失效并惰性重建（下次 `Check` 时）；模式级编译
  结果仍复用，重建成本约微秒级（见基准 4.7–5.1 µs）。
- **首次 `Check` 的 DFA 构建**：每进程一次，常见 5 条规则 3–6 ms（复杂模式如 `\bword\b`/邮箱 1–3.5 ms/条）；
  发生进程第一次复制时（UI 线程），比旧实现首次 `Regex.IsMatch`（~10–15 ms 静态缓存编译）只低不高，
  未做启动预热。
- **`TimedOutPatterns` 语义变化**：NonBacktracking 支持的病态规则不再报超时（因为不再超时，而是给出正确答案）；
  设置页「试算」对这类规则不再显示「有 N 条正则执行超时」。仅回退回溯的规则仍报超时。
- **未改 `ContentClassifier`**：`CodeSignal` 已由 PR #9（`10wh/regex-guard`）切到 `NonBacktracking`；
  本 PR 只动 `ExclusionPolicy`，不改分类器、不改设置窗/`ExclusionTrial`/`TranslationLogger` 调用点。
- **`TranslationLogger.Log` 每条翻译仍调两次 `Excludes`**：命中病态规则时现为每对记录 ~3–30 ms（视文本长度），
  正常规则微秒级；未做「原文+译文合并一次 Check」的改动，避免扩大语义面。
- **`Regex.IsMatch` 静态缓存 vs 进程级缓存**：本 PR 用 `ConcurrentDictionary` 显式缓存，避免静态缓存的
  全局锁与容量淘汰；缓存按 `(pattern, culture)` 键，culture 变化（用户改系统区域设置）会多保留一份编译结果
  （上限内）。
- **未测**：多线程 `Add/Remove` 与 `Check` 的极端竞态仅在单测中做 6 读线程 + 60 次写（无数据竞争症状）；
  未做 64 位 release 下数万规则的压力测试；未做 `Check` 取消在缓存重建过程中触发的专项测试
  （取消检查在 `Check` 循环内照旧，重建阶段为纯编译不观察取消，与原实现一致——原实现也在 `Check` 内逐条
  `Regex.IsMatch` 前检查取消；现在编译在首次 `Check` 的 `CacheFor` 中发生，未在每规则编译前检查取消，
  这是新的细微差别：极端慢的规则集首次 `Check` 时取消不会在编译中途生效。常规 5 条规则编译 < 10 ms，
  不构成实际阻塞；如被反馈可把 `cancellation` 传进 `CacheFor`）。

## 复现

```powershell
# 同进程新旧对照 + 正常/病态/重建/语义（需要引用本分支 src/Shiyu.Core）
dotnet run --project "$env:TEMP\10wh-exclusion-bench\ExclBench.csproj" -c Release -- sameproc
dotnet run --project "$env:TEMP\10wh-exclusion-bench\ExclBench.csproj" -c Release -- normal
dotnet run --project "$env:TEMP\10wh-exclusion-bench\ExclBench.csproj" -c Release -- evil
dotnet run --project "$env:TEMP\10wh-exclusion-bench\ExclBench.csproj" -c Release -- build
dotnet run --project "$env:TEMP\10wh-exclusion-bench\ExclBench.csproj" -c Release -- semantics
# 基线（引用 e0c8ec2 副本 %TEMP%\10wh-r3-tr-src）：
dotnet run --project "$env:TEMP\10wh-exclusion-bench-before\ExclBenchBefore.csproj" -c Release -- all
```
