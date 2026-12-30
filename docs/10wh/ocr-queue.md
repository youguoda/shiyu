# 10WH · OCR 引擎并发串行 + 实时图片优先队列

分支：`10wh/ocr-queue`；基线 `origin/master 7e7cc6b`（原调查基于 `e0c8ec2`，见 `.scratch/10wh/ocr-3.md`）。

改动：
- `src/Shiyu.Windows/ImageText.cs`：新增进程级 `SemaphoreSlim(1,1)`，`RecognizeAsync` 串行执行（解码 + `OcrEngine.RecognizeAsync` 整段）；新增 `internal ExclusiveAsync` / `RecognizeLockedAsync` 与 `internal RecognizerOverride`（测试接缝，产品不设置）；坏图 `catch → null` 契约不变。
- `src/Shiyu.Windows/InternalsVisible.cs`：向 `Shiyu.App` / `Shiyu.App.Tests` 开放 OCR 锁接缝。
- `src/Shiyu.App/OcrModule.cs`：
  - `ReadAsync`（窄条「复制图中文字」）在 `ImageText.ExclusiveAsync` 锁内先重查 `store.Get(id).OcrText`，已写回则直接返回，不再重复识别。
  - `_queue` 拆为 `_live`（实时图，带 PNG 字节）与 `_backfill`（补认，只带路径）两条 channel + 一个唤醒信号；单 worker 先读实时、空了才做补认；补认仍按新→旧一张一张、张间 `BackfillPace=500 ms`，实时项不 pace。
  - 后台写回前在锁内重查 `OcrText`：已被点击认完/已写回则跳过。
- `tests/Shiyu.Windows.Tests/ImageTextTests.cs`：并发识别串行化、突发 12 路、失败放锁、空图短路。
- `tests/Shiyu.App.Tests/OcrQueueTests.cs`：实时优先于 3 条补认、点击与后台在飞重叠时复用后台结果只认一次、缓存命中零识别、坏图写空串不重试。
- `CHANGELOG.md`：`0.18.7-rc.1` 修复段两条 + 已知问题一条。

## 根因

1. **并发 OCR 必失败（正确性）**：`ImageText` 共用单个 `OcrEngine` 单例，`RecognizeAsync` 无互斥。Windows OCR 不允许同一引擎两个 `RecognizeAsync` 同时在飞，第二个抛 `COMException: Another RecognizeAsync operation is already running!`，被 `catch (Exception)` 吞成 `null`，`OcrModule`/`SelectionModule` 把它当「图上没认出文字」。调查实测（`.scratch/10wh/ocr-3.md` §1.4/§2.4）：
   - 同一 6400×2160 真实图两路并发 20 轮：**20/20 其中一路 `null`**；
   - 模拟复制后按 `Ctrl+Shift+X`：delta 200/300/400/500 ms **各 3/3 失败**（0 ms 2/3 成功、≥600 ms 3/3 成功）；
   - 窄条「复制图中文字」delta 400/500/600 ms：**0/2 成功、返回空串 2/2**。
   - 调用点：`OcrModule.WorkAsync`、`OcrModule.TextOfAsync`、`SelectionModule.TranslateImage` 都直接打 `ImageText.RecognizeAsync`，所以锁必须在 `ImageText` 内。
2. **实时图被补认饿死（延迟）**：`_queue` 单个无界 FIFO，启动 1 分钟后一次性写入至多 200 条补认项（`ImagesAwaitingText(200)`，每张后停 500 ms + 实际 OCR 约 266 ms 均值 => 200 张约 155 s）。新复制的图（`ImageRecorded`）排在其后：合成 1280×720 口径实测 **104,529 ms**，真实 6 张原图轮换 60 条口径外推 200 张约 **160 s**。

## 做法

1. **`ImageText` 独占锁**：`ExclusiveAsync` 用 `await OcrGate.WaitAsync()` + `try/finally Release`（不用 `lock` 包 async、不用 `.Result`）；锁覆盖整个 decode + `engine.RecognizeAsync`。`RecognizeAsync(byte[])` 保持原签名与 `catch → null` 契约。
2. **点击重查缓存**：`OcrModule.ReadAsync` 的整段（重查 store → 读原图 → 识别 → 排除名单 → `SetOcrText`）放进 `ImageText.ExclusiveAsync`。若后台在飞，点击等它完成后拿到锁，第一件事就是重查 `OcrText`：有值直接返回，省一次 OCR、点击耗时 ≈ 当前在飞 OCR 剩余时间。
3. **双 channel 单 worker**：`_live` 与 `_backfill` 各一条无界 channel（`SingleReader = true`），共用一个 `_wake` 信号避免在两条 channel 上各挂 `WaitToReadAsync`。worker 循环：`TryRead(_live)` → 否则 `TryRead(_backfill)`（做完 `Task.Delay(_backfillPace)`，仍可被 `stop` 取消）→ 都空则 `await _wake.WaitToReadAsync(stop)`。单 worker 保证不并发调引擎；`Shutdown` 取消并 Complete 三条 channel。`BackfillPace` **未改**（仍是 500 ms，显式产品决定，留后续）。

## 实测（调查基准，`.scratch/10wh/ocr-3.md` §2.4）

| 场景 | 修复前 | 修复后（原型） |
|---|---|---|
| 6400×2160 同图两路并发 | 20/20 有一路 `null`（`COMException`） | 两路都非 null、文本与串行基线一致 |
| 复制后 delta 0/300/600 ms 按 Ctrl+Shift+X | delta 200–500 ms 3/3 失败 | 2/2 全部成功且文本一致 |
| 点击「复制图中文字」与后台在飞重叠 | 400–600 ms 2/2 返回空串 | 2/2 成功，耗时 ≈ 在飞 OCR 剩余（0.6–1.5 s 含模拟 `RenderAsync`），不重复消耗 CPU |
| 200 条补认 + 1 张实时图 | 实时图 104,529 ms 后才开始（合成）/ 外推 ~160 s（真实 6.4K） | 实时图 ~0.6 s（= 当前一张在飞补认剩余时间），补认墙钟不变 |

本分支用可注入识别器在单测里复验了串行与优先级（`ImageTextTests` 4 个、`OcrQueueTests` 4 个）；本机真实 Windows OCR 的并发修复另用 `probe-ocr` / `ocr-library` 回归（串行探针，覆盖 250 张按需识别、缓存、搜索、缺失/空串）。

## 验证表（本机，2026-12-30，i5-12600KF / Windows 11 / .NET 10.0.405，本机 OCR 语言 `zh-Hans-CN` + `en-US`）

| 检查 | 结果 |
|---|---|
| `dotnet build Shiyu.sln -c Release` | 0 警告 0 错误（C2 提交态；C1 提交态另有 master 既有 `ImageEntryTests` CS0649 1 警告，非本分支引入） |
| `dotnet test Shiyu.sln -c Release --no-build` | Core 2971 / Windows 113 / App 234 全通过，0 失败 0 跳过 |
| `ImageTextTests`（新） | 4/4：并发两路串行且结果一致；12 路突发 `maxActive=1`；失败放锁且保持 `null` 契约；空图 0 次识别 |
| `OcrQueueTests`（新） | 4/4：实时图优先于补认（顺序 `[13, 99, 12, 11, 10]`）；点击与在飞后台重叠复用结果（仅 1 次识别）；缓存命中 0 次识别；坏图空串不重试 |
| `dotnet build src\Shiyu.App\Shiyu.App.csproj -c Debug` | 0 警告 0 错误 |
| `run-all.ps1 -SkipCoexistence -Strict -Name "ocr,ocr-library"` | PASS 9 / FAIL 0 / SKIP 0（`ocr`：识别正确、1.2 s 识别期间 47 次输入 ping 最长 0.4 ms；`ocr-library`：250 张全识别/全缓存/搜索命中/缺失/空串） |
| `run-all.ps1 -SkipCoexistence -Strict -Name "interactions"` | PASS 34 / FAIL 0 / SKIP 0（含 `ocrCache` / `ocrLatest` / `ocrSkipped` / `ocrHidden` / `imageUndo`） |
| `no-silent-catch` / `no-release-probes` / `scan-release-overrides` | 全部 clean |

## 残余风险（Low）

1. **补认 pace 500 ms 未改**：200 张真实原图补认墙钟约 155 s；降到 50 ms 约 65 s（仅 2.4×），且「一张一张、不和用户抢机器」是显式产品决定，留后续单独决定。
2. **实时队列仍持整张 PNG 字节**（C4）：极端脚本/批量连投 100 张 3.66 MiB 图时队列驻留约 357 MiB；正常一次只复制一张，稳态 ≤1 张。未在本 PR 改为存路径。
3. **未加 OCR 结果缓存**（C5）：非相邻重复图仍会重认。
4. **未测真实多图连投与真实热键/点击端到端**：单测用假识别器验证队列顺序与串行；真实 Windows OCR 并发与用户路径仍以调查基准原型 + 串行探针为准，建议实机复制 4K 图后立刻 Ctrl+Shift+X / 点窄条复验。
5. `OcrModule.Start` 仍在 UI 线程同步读 `ImageText.Available`（首次约 33–40 ms，属启动维度，本次未动）。
