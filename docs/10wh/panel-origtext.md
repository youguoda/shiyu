# 10WH 第四轮 · 翻译面板原文块与 ToolTip 截断（panel-origtext）

分支：`10wh/panel-origtext`（基于 `origin/master fb1fa8f`）
改动：
- 新增 `src/Shiyu.Core/PanelTextPreview.cs`（纯函数：`ThresholdChars = 4000`、`OriginalChars = 600`、`ToolTipChars = 300`；`ForOriginal` / `ForToolTip`）
- `src/Shiyu.App/PanelWindow.xaml.cs`：`TranslateAsync` 里 `OriginalText.Text` / `OriginalText.ToolTip` 改用截断预览；`CardWord` 只在单词态 `Trim`；`_original` 保持全文；新增 `internal string CurrentOriginal => _original` 供测试确认全文仍在
- `src/Shiyu.App/PanelWindow.xaml`：仅更新原文块注释（行为不变）
- 新增 `tests/Shiyu.Core.Tests/PanelTextPreviewTests.cs`（9 条）、`tests/Shiyu.App.Tests/PanelTextPreviewTests.cs`（4 条，真实 `PanelWindow`）
- `CHANGELOG.md`：`[0.18.7]` 的 `### 修复` 末尾新增条目

## 问题（根因与位置）

`PanelWindow.OriginalText`（`PanelWindow.xaml:122-127`）是 `MaxHeight=48`（两行）、`TextTrimming=CharacterEllipsis` 的只读 `TextBlock`，但 `TranslateAsync` 每次打开面板都把整篇原文交给它：

- `PanelWindow.xaml.cs:440-441`：`OriginalText.Text = text; OriginalText.ToolTip = text;`
- `PanelWindow.xaml.cs:470`：`UpdateLayout()` 当场排版。

WPF 在 `MaxHeight` 截断前仍从头逐字符走完整篇的折行，所以布局耗时随字数线性；ToolTip 则整篇进 WPF 默认 `ContentPresenter → TextBlock`，主题样式 `MaxWidth=320`（`Themes/Controls.xaml:347`），鼠标扫过原文块即整篇排版。`_original` 必须保留全文：翻译请求、复制、存入历史、翻译记录、方向标签与探针 `LatencyProbes.cs:416` 都读它。

修复前基线（引自 `.scratch/10wh/bigtext-ui-4.md` 的 hunt4-bigtext-ui 报告，同一台机器、同形态文本）与本次在 worktree Release 构建上的复测基线（`%TEMP%\10wh-r4-bigtext-bench`，指向 `%TEMP%\10wh-r4-bigtext-before` 的修复前 DLL）量级一致。

## 改法

1. `PanelTextPreview.ForOriginal(text)`：`text.Length <= 4000` 原样返回同一字符串；更长的取前 600 个 UTF-16 单元 + `…`。切点落在代理对中间时退一位；切点落在 CRLF 中间或正好在 `\r` 后时去掉末尾 `\r`（不会以孤立 `\r` 结尾）。`null` 抛 `ArgumentNullException`。
2. `PanelTextPreview.ForToolTip(text)`：≤ 4000 原样；更长的取前 300 单元 + `"…（共 N 字）"`，`N` 用 `CultureInfo.InvariantCulture` 的 `N0` 分组（100000 → `共 100,000 字`），同样不拆代理对/CRLF。
3. `PanelWindow.TranslateAsync`：照上替换两行赋值；`CardWord.Text = _wordMode ? text.Trim() : string.Empty;`（非单词态不再为隐藏的词头分配 1MB `Trim` 副本）。
4. `_original = text`（`:417`）与 `RunTranslation` / `CopyTranslation` / `OnSaveToHistory` / `LogTranslation` / `UpdateDirectionLabel` / 探针断言全部未动。

为什么阈值 4000、显示留 600：4000 与 #19 分块预览同口径，保证所有短/中文本（含现有面板探针与 `LatencyProbes` 的短句 `OriginalText.Text == selection`）逐字不变；600 字在 420 宽、14/24 字号下约 10 行，`MaxHeight=48` 只露 2 行，留出面板加宽/字号变化的余量，而布局成本已降到 1–2 ms 噪声级。

## 前后实测（真实 `PanelWindow`，Release，本 worktree）

构造：`PanelWindow(() => hotkeys, clipboard, () => new NeverBackend(), settings with { AutoCopyTranslation = false, TranslationLogEnabled = false }, backendReady: () => true)`；`ShowActivated=false, IsHitTestVisible=false, Opacity=0`；先暖窗（短句），每档新文本调用 `TranslateAsync(text)` 计同步段（调用返回到首个真正 await，含原文赋值、Show、`UpdateLayout`、`MoveBeside`）；文本为英文句 + 中文句 + 换行的重复（CJK 折行最多、成本偏高）。`NeverBackend` 永不完成、不发网络。修复前数字为本次在修复前 DLL 上的复测（与 `bigtext-ui-4.md` 的 163.9 / 211.7 / 1152.1 / 5526.0 ms 同量级，5MB 本次更慢属机器噪声）。

### `TranslateAsync` 同步段（原文块显示路径）

| 输入 | 修复前（`bigtext-ui-4.md`） | 修复前（本次复测） | 修复后 | 加速（对本次复测） |
|---|---:|---:|---:|---:|
| 10,000 字 | 35.2 ms | 35.1 ms | 20.6 ms（首档含暖窗后残留） | ~1.7× |
| 32,431 字 | 58.1 ms | 51.5 ms | **2.0 ms** | ~26× |
| 100,000 字 | 163.9 ms | 157.7 ms | **2.0 ms** | **~79×** |
| 123,996 字（真实库最大条目长度） | 211.7 ms | 205.7 ms | **2.2 ms** | **~94×** |
| 1,000,000 字（1 MB） | 1,152.1 ms | 1,090.1 ms | **5.0 ms** | **~218×** |
| 5,000,000 字（5 MB） | 5,526.0 ms | 6,875.9 ms | **18.7 ms** | **~368×** |

修复后残余成本随字数线性增长（约 3–4 ms/MB），来自 `UpdateDirectionLabel` 里仍读全文的 `LanguageGuess.FromText(_original)`（1MB 实测 3.7 ms）与窗口收尾，不是原文块布局。原文块高度恒为 48 DIP、面板高恒 168 DIP；显示文本恒为 601 单元（600 + `…`），ToolTip 恒为 313–316 单元。

### 原文块孤立重排（`OriginalText.Text = shown + " "; ToolTip = tip; UpdateLayout()`）

| 输入 | 修复前整篇重排 | 修复后（截断显示/提示） |
|---|---:|---:|
| 100 KB | 178.0 ms | **1.4 ms** |
| 124k（真实长度） | 201.4 ms | **1.5 ms** |
| 1 MB | 1,078.8 ms | **1.4 ms** |
| 5 MB | 5,726.3 ms | **1.3 ms** |

### 真实主题 `ToolTip` 内容排版（`Controls.xaml:321-359`，`MaxWidth=320`，`Measure/Arrange`）

| 输入 | 修复前（整篇进 ToolTip） | 修复后（300 字 + 总字数） |
|---|---:|---:|
| 100 KB | 290.6 ms（`bigtext-ui-4.md`: 353.2 ms），desiredH 44,365 | **2.84 ms**（含首次 JIT），desiredH 172 |
| 1 MB | 2,782.8 ms（`bigtext-ui-4.md`: 3,160.9 ms），desiredH 443,365 | **1.34 ms**，desiredH 172 |

（ToolTip 实际弹层显示/渲染未测，与报告口径一致；内容排版已从秒级降到 1–3 ms。）

## 测试与探针

- Core：`tests/Shiyu.Core.Tests/PanelTextPreviewTests.cs` 9 条——≤4000 原样（含空串、换行、emoji、正好 4000）、4001 截断长度/结尾 `…`、ToolTip 文案 `共 100,000 字` 与 InvariantCulture、代理对边界不拆、CRLF/孤立 `\r` 边界、1MB/5MB 有界且 <250 ms、null 抛 `ArgumentNullException`。
- App：`tests/Shiyu.App.Tests/PanelTextPreviewTests.cs` 4 条（`[Collection(nameof(StaHost))]`，真实 `PanelWindow` + 真实 `MessageWindow`/`HotkeyRegistry`）：
  - 100,000 字：`OriginalText.Text.Length <= 700` 且以 `…` 结尾、`ToolTip` 含 `共 100,000 字`（长度 <400）、后端捕获 `request.Text.Length == 100000` 且与输入相等、`OriginalText.ActualHeight` 在 (0, 48.5]、`CurrentOriginal` 与输入同一实例、`CardWord.Text` 为空；
  - 短文本回归：`Text`/`ToolTip` 等于原文、`TranslatedText.Shown == "你好"`、流程正常；
  - 先长后短：短文本恢复完整显示与 ToolTip、不再以 `…` 结尾；
  - 1 MB 时间断言：先暖窗再测 `TranslateAsync` 同步段 `< 500 ms`（修复前本机 1,090 ms；修复后约 5 ms）。阈值放宽到 500 ms 是为防慢 CI 抖动；核心防线是结构断言（显示长度有界 + 后端拿到全文）。
- 既有 `LatencyProbes.cs:416`（`OriginalText.Text == selection`，短文本）未改，Debug 探针需全 PASS。
- 结果：`dotnet build Shiyu.sln -c Release` 0 错误（1 条既有警告：`tests/Shiyu.Core.Tests/ImageEntryTests.cs:418` 的 `FailingPrepare.EncodeCalls` 未赋值，`origin/master` 上就存在，不在本 PR 写范围）；`dotnet test Shiyu.sln -c Release --no-build` 全绿：Core 2980、Windows 109、App 234 通过，0 失败 0 跳过；静态门禁 4 项全 clean（`no-silent-catch`、`no-hardcoded-tokens`、`no-release-probes`、`scan-release-overrides`）。
- Debug 探针（`run-all.ps1 -SkipCoexistence -Strict -Name "panel,panel-templates,panel-dictionary,interactions,ui-layout,accessibility"`，`%TEMP%\10wh-probe.lock` 串行）：**PASS 276 / FAIL 0 / SKIP 0**（52 s，退出码 0）。其中 `panel`（窗口找到、无原始英文异常、7/7 按钮具名、InfoBar 可读、单线圆角）、`panel-templates`（含 `panel-word-chip`/`panel-word-rewrite-layout`/`panel-word-card-on-demand` 等 20 项）、`panel-dictionary`、`interactions`（34 项）、`ui-layout`（六窗口 × 5 字号浅/深 + 降级外壳等 180 项）、`accessibility`（60 项）全部 PASS；`LatencyProbes` 的短句 `OriginalText.Text == selection` 断言在 `panel` 探针内原样通过。

## 残余风险与取舍

- **ToolTip 不再给全文**：原文块原本是不可选中的 `TextBlock`，ToolTip 是读全文的唯一入口；截断后悬停提示只给前 300 字 + 总字数（用户若需全文可复制/存历史/看翻译记录）。这是有意的取舍：整篇 ToolTip 一次悬停要排 0.29–2.8 秒，代价远大于收益。全文仍在 `_original`，翻译、复制、存入历史、翻译记录、方向判断、收藏表达均不受影响。
- **短文本不变**：≤4000 字显示与 ToolTip 逐字不变（同一字符串实例）；`CardWord` 只在 `_wordMode` 为真时 `Trim()`，单词态行为不变；`SurfaceLayoutProbes.cs:393` 直接写 `CardWord`，不受影响。
- **代理对/CRLF 边界**：切点落在代理对中间退 1 位、落在 CRLF/孤立 `\r` 后去掉末尾 `\r`，显示文本不会出现孤立代理或孤立行尾回车；`text.Length` 仍按 UTF-16 单元计总字数（与既有 `\u201C共 N 字\u201D` 口径一致，emoji 计 2）。
- **未做**：全局 ToolTip 样式 `MaxWidth=320` 未改（仓库中只有 `OriginalText` 挂长文本）；`ResultEditorWindow`、`ReverseInputWindow.InputBox`、长译文 `MarkdownBox` 等其它大文本路径不在本 PR 范围。

## 复现

```powershell
# 1) 构建与测试（在 worktree）
dotnet build Shiyu.sln -c Release
dotnet test Shiyu.sln -c Release --no-build
dotnet test tests\Shiyu.Core.Tests\Shiyu.Core.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~PanelTextPreviewTests"
dotnet test tests\Shiyu.App.Tests -c Release --no-build --filter "FullyQualifiedName~PanelTextPreviewTests"

# 2) 基准：%TEMP%\10wh-r4-bigtext-bench 为修复前 DLL；%TEMP%\10wh-r4-panel-origtext-bench 为本次修复后版本
$after = "$env:TEMP\10wh-r4-panel-origtext-after"   # 来自 tests\Shiyu.App.Tests\bin\Release\net10.0-windows10.0.17763.0
$bench = "$env:TEMP\10wh-r4-panel-origtext-bench"
dotnet build "$bench\BigTextBench.csproj" -c Release -p:BenchDlls=$after -v q --nologo
Copy-Item "$after\*" "$bench\bin\Release\net10.0-windows10.0.17763.0\" -Force
& "$bench\bin\Release\net10.0-windows10.0.17763.0\Shiyu.App.Tests.exe"

# 3) Debug 探针（需桌面；run-all 用 %TEMP%\10wh-probe.lock 与其它桌面任务串行）
dotnet build src\Shiyu.App\Shiyu.App.csproj -c Debug
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools\probes\run-all.ps1 -SkipCoexistence -Strict -Name "panel,panel-templates,panel-dictionary,interactions,ui-layout,accessibility"
```
