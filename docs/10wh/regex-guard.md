# 10WH · ContentClassifier 的 CodeSignal 正则改为 NonBacktracking（实现与实测）

分支：`10wh/regex-guard`（基于 `master e0c8ec2`）  
改动：`src/Shiyu.Core/ContentClassifier.cs`（仅 `CodeSignal` 一条正交换 `RegexOptions.NonBacktracking`，并把模式提为 `internal const CodeSignalPattern` 供测试对照）；`tests/Shiyu.Core.Tests/ContentClassifierTests.cs` 新增 `CodeSignalNonBacktrackingTests`。

## 问题

`ContentClassifier.Classify` 在每次剪贴板复制时由 `ClipboardPipeline.Offer`（`ClipboardPipeline.cs:245`）在 UI 线程同步调用（`WM_CLIPBOARDUPDATE` 消息处理里），「翻译徽标」打开（`TranslateBadge`）时每次复制都跑。大文本时 `LooksLikeCode` 里的 `CodeSignal` 正则（`:59-60`）是主要耗时：

```
=>|->|::|==|!=|&&|\|\||\+=|\breturn\b|\bfunction\b|\bconst\b|\bdef\b|\bclass\b|\bimport\b|\bpublic\b|\bvoid\b|</\w+>|\w+\(\)|
```

其中 `\w+\(\)` 在长串无空白 `\w` 字符（单个巨型 token，或泰语/老挝语等无词间空格的文字）上会让回溯引擎做平方级尝试——每多一个词尾就退回重扫一遍。实测（Release，`%TEMP%\10wh-regex-bench`）：

| 输入（单个无空白词串） | 修复前 `Classify` | 修复后 |
|---|---:|---:|
| `'a'` × 8 KB | 16.54 ms | **0.08 ms** |
| `'a'` × 16 KB | 66.98 ms | **0.11 ms** |
| `'a'` × 32 KB | 268.01 ms | **0.19 ms** |
| `'a'` × 64 KB | 1202.81 ms | **0.73 ms** |
| `'a'` × 128 KB | 5660.43 ms | **0.64 ms** |
| 泰文 32 KB（Unicode 字母、无空格） | 1051.07 ms | **0.36 ms** |

另一类普通大文本（词间有空格）不是平方级，但也被回溯/交替拖慢（Release，热缓存）：

| 输入 | 修复前 `Classify` | 修复后 | 倍数 |
|---|---:|---:|---:|
| 拉丁文 1 MB | 23.27 ms | **7.23 ms** | 3.2× |
| 拉丁文 5 MB | 120.57 ms | **38.22 ms** | 3.2× |
| 英文+邮箱 1 MB | 23.70 ms | **6.02 ms** | 3.9× |
| 英文+邮箱 5 MB | 121.50 ms | **26.32 ms** | 4.6× |

直接对 `CodeSignal` 模式计时（`Regex(..., Compiled)` vs `RegexOptions.NonBacktracking`）：

| 输入 | 回溯（Compiled） | NonBacktracking |
|---|---:|---:|
| 拉丁 1 MB | 41.75 ms | **6.22 ms** |
| 拉丁 5 MB | 130.64 ms | **15.87 ms** |
| 邮箱 1 MB / 5 MB | 25.03 / 129.36 ms | **3.26 / 15.89 ms** |
| 无空白 `'a'` 128 KB | 11248.66 ms | **0.27 ms**（~4 万×） |

> 口径说明：审计报告 static-2 的 409 ms（1 MB）/2200 ms（5 MB）是在 **Debug 版 Shiyu.Core** 上量的（其 bench 引用 `%TEMP%\10wh-static2-src` 的 Debug 产物；本次复测 Debug 版亦为 421.8 / 2065 ms，与之一致）。Release 版普通拉丁文本来就只有 23 / 121 ms，但单 token / 泰文的平方级最坏情形在 Release 下同样存在（64 KB 1.2 s、128 KB 5.7 s，Debug 下更慢），这才是「大文本复制时整窗冻结」的真实触发形态。原审计「1 MB 纯拉丁文本 409 ms」在 Release 下不成立，本 PR 的数字以上表实测为准。

## 做法

- `CodeSignal` 改用 `[GeneratedRegex(CodeSignalPattern, RegexOptions.NonBacktracking)]`（源生成器支持该选项：生成的代码回退为缓存一个 `new Regex(pattern, RegexOptions.NonBacktracking)` 单例，因 `NonBacktracking` 不能生成自定义 Runner 子类；两者行为一致，单测已钉住）。
- 模式内容与选项语义不变：没有 `IgnoreCase`，继续区分大小写；`NonBacktracking` 支持本模式用到的全部语法（`\b`、`\w`、字符类、交替），无环视/反向引用/原子组/条件组（这些才不受支持，会抛 `NotSupportedException`，故通用规则引擎 `ExclusionPolicy` 不动）。
- `Classify`、`LooksLikeCode`、`DeservesBadge` 的其余逻辑一字未改；`SchemeUrl`/`BareWww`/`PathLike` 三条锚定正则未动；`EnumerateRunes` 未动（2 ms/1 MB，非瓶颈）。

## 语义等价

- `CodeSignalNonBacktrackingTests` 对 74 条边界样例（`return` 词首/词尾/紧跟 Unicode 字母/下划线/数字、`function`/`class`/`import`/`public`/`void` 等词干、`=>`/`->`/`::`/`==`/`!=`/`&&`/`||`/`+=`、`</tag>`/`</>`/`foo()`/`foo ()`、大小写、跨行、中文/泰文/组合符）逐条对照旧回溯正则与新 `CodeSignal`，结论一致；
- 另用固定种子 4000 条随机串（ASCII + 易错 Unicode 字母/组合符/不换行空格）做 fuzz 对照，0 差异；
- 额外在 bench 里对 20000 条随机串 + 8 个关键词 × 17×17 边界字符组合做对照，0 差异；含 `\b` 对 Unicode 字母边界、`\w` 对 Unicode 字母的行为在两种引擎下一致（.NET 两边都按 Unicode 类别）。
- 另核对 `RegexOptions.IgnoreCase` 的 culture 语义无差异（`en-US`/`tr-TR`/`az-AZ`/`de-DE`/`zh-CN`，`i`/`I`/`İ`/`ı`/`ß`/`σ`/`Σ`/`ς`/`ä`/`Ä`）——虽然本模式不用 `IgnoreCase`，作为后续参考记录。

## 行为回归

- 原有 `ContentClassifierTests`（自然语言/代码/URL/路径/数字/中文/徽标）全部保持通过；
- 新增：
  - `NonBacktracking_matches_the_same_strings_as_the_backtracking_engine`（74 条边界样例）
  - `NonBacktracking_and_backtracking_agree_on_a_deterministic_fuzz_set`（4000 条随机串）
  - `An_unbroken_word_run_is_classified_in_linear_time`（64 KB 单 token 上界 500 ms，旧实现约 1.2 s）
  - `A_wordless_script_is_classified_in_linear_time`（32 KB 泰文上界 500 ms，旧实现约 1.05 s）
  - `Large_prose_stays_natural_language_and_finishes_within_budget`（1 MB 拉丁文上界 1500 ms，宽松防抖动）
- 大文本上界故意放宽，CI 抖动不会误报；真正的硬保证是引擎由回溯换成 DFA（线性）。

## 恶劣条件与残余风险

| 条件 | 结果 |
|---|---|
| 开徽标 + 复制 >1 MB 文档 | 修复前 23–120 ms，修复后 6–38 ms；无平方级 |
| 开徽标 + 复制单个巨型 token / 泰文/老挝文长文 | 修复前 64 KB 1.2 s / 128 KB 5.7 s，修复后 <1 ms |
| 首次调用（每进程一次） | 修复前约 10–15 ms；修复后约 51–57 ms（NonBacktracking DFA 构建一次性 ~45 ms） |
| 未开徽标（默认） | 不走 `Classify`，无影响 |
| 多条用户排除正则 / 无效正则 / 50 ms 超时 | 本 PR 未动 `ExclusionPolicy`：实测 5 条正常规则 1 MB 0.3 ms / 5 MB 1.8–2.4 ms；5 条 `^(a+)+$` 最坏 5×50 ms≈300 ms（已由既有超时兜底，仍记为后续） |
| 小文本（~100 字符） | 1.9 µs → 2.6 µs，同一量级 |

- **残余风险 1（首次调用冷启动）**：`NonBacktracking` 首次构建 DFA 约 45 ms，发生在进程第一次 `Classify`（即开徽标后的第一次复制）。比旧的 ~10–15 ms 多 ~40 ms，但仅一次；若在意可在启动后台预热一次 `Classify`（未在本 PR 做，避免扩大改动面）。
- **残余风险 2（无空白长文本的语义）**：引擎变了，理论上任何「回溯引擎与 DFA 等价性」问题只可能落在 `\b`/`\w` 的边缘 Unicode 类别；上面 74 条边界 + 24k 条随机 fuzz 全一致，但这不是形式化证明。
- **残余风险 3（ExclusionPolicy，未改）**：仍为每条规则 `Regex.IsMatch(..., IgnoreCase, 50ms)` 同步执行。正常规则很快，但 5 条灾难性规则最坏 250–300 ms（超时已设计为「超时不算命中」的故障开放）。因 `NonBacktracking` 不支持环视/反向引用/原子组/条件组，用户规则不能一刀切换；候选后续：按规则预编译 + 兼容模式各自选引擎，或对超 256 KB 文本分批/独立线程，需保证「大文本不漏判」与语义严格等价再动。
- **残余风险 4**：`ClipboardPipeline.Offer` 仍在 UI 线程同步跑 `Classify`（本次只消除最坏回溯项，正常大文本 5 MB 仍需 ~26–38 ms）。把徽标判定移到后台线程属于架构改动，未在本 PR 做。

## 复现

```powershell
# 基线（e0c8ec2）与修复后的 Release Shiyu.Core.dll 各一份，bench 位于 %TEMP%\10wh-regex-bench\final\
dotnet run --project "$env:TEMP\10wh-regex-bench\final\before" -c Release
dotnet run --project "$env:TEMP\10wh-regex-bench\final\after"  -c Release
# 形状矩阵（prose/words/base64/hex/pem/thai/single-token）
dotnet run --project "$env:TEMP\10wh-regex-bench\final\before" -c Release   # Program.cs=Shape.cs
```
