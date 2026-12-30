# 10WH (10x Win Hunt) · 大文本预览：测量封顶 + 分块虚拟化

## 一句话

预览窗（`PreviewWindow`）打开一条文本时，先把整篇交给 `FormattedText` 量高、再把整篇塞进
`TextBlock`（`TextBody`）排版；两条路都随文本长度线性变慢，12.4 万字条目约 1.25 s、1 MB
约 7.5 s、5 MB 约 32 s。本 PR 把测量封顶到「刚过面板高度上限」的行数（最终尺寸与整篇测量
一致），并把超过 4000 字的正文换成**分块虚拟化视图**（每块约 1.4 千字、切在换行/空白处，
首屏只排可见几块，滚到哪排到哪）；短文本仍走原来的整块 `TextBody` 路径。

- 评审出处：`.scratch/10wh/static3-3.md` C1/C2（`paste-3.md` P4）
- 分支：`10wh/preview-bigtext`（基于 `origin/master`）
- 范围：只做预览窗（`PreviewWindow` + `TextChunks`/`ChunkedTextView`）；`LibraryDetail` 的
  详情 `TextBox` 与全屏预览 `TextBlock` 同为整篇排版（12.4 万字选中约 0.50 s、Space 全屏
  约 0.79 s，static3-3 C3），但改动面更大（选区复制、`App.EditResult` 取 `SelectedText`），
  留作后续独立 PR，不在本 PR 里。

## 根因（改造前实测）

两条整篇路径都在 `ShowFor` 同步执行，UI 线程被占满：

| 位置 | 改造前 | 说明 |
| --- | --- | --- |
| `PreviewWindow.TextSize` → `Formatted(...)`（`PreviewWindow.xaml.cs:1309-1347`） | 12.4 万字 276 ms、1 MB 1.5 s、5 MB 5.4 s | `FormattedText` 对整篇折行量高，而面板高度在 `MaxHeight=560` 封顶（约 17 行），超出的行全部被 `PreviewSizing.ForText` 截掉 |
| `PreviewWindow.Fill` → `TextBody.Text = card.Text`（`:1376`），`TextBlock` 整篇排版 | 12.4 万字 0.91 s、1 MB 4.4 s、5 MB 20.3 s | `TextBlock` 对整篇换行布局，是真正的成本大头 |

实测环境：i5-12600KF / NVMe / .NET 10.0.405 / Release / 真实 `PreviewWindow` 窗口（
`%TEMP%\10wh-impl3-bench`，合成文本为英文句 + 中文句交替重复；`ShowFor` 含 `Measure`，
`settle` 为 `DispatcherPriority.ApplicationIdle` 回泵 4 轮，`scrollEnd` 为滚到底 + 布局）。

## 改法

### 1. `TextChunks`（`src/Shiyu.Core/TextChunks.cs`，新）

纯字符串分块：

- `ThresholdChars = 4000`：`NeedsChunking(text)` 超过阈值才走分块，短/中文本原路径不动。
- `ChunkChars = 1400`：单块上限，切点优先选在换行之后（不早于 1/3 块长），其次空白之后，
  都不行才硬切；不拆 UTF-16 代理对、不拆 CRLF。
- `Split` 拼接后与原文**逐字符相等**；`Display` 在显示前删掉非末块末尾的一个换行（或行尾
  空格/制表符）——`TextBlock` 单独排每块时块尾换行会多出一条空行，去掉后**块高之和与整篇
  `TextBlock` 高度逐像素一致**（实测 cjk/mixed/ascii/CRLF/段落/长行/空行等样本 delta=0）。

### 2. `ChunkedTextView`（`src/Shiyu.App/ChunkedTextView.cs`，新）

`ItemsControl` 子类，自带 `ControlTemplate`（`ScrollViewer` 包 `ItemsPresenter`，
`CanContentScroll=true`）+ `VirtualizingStackPanel`、`VirtualizationMode=Recycling`、
`ScrollUnit=Pixel`。每块容器是一个 `TextBlock`（`TextWrapping=Wrap`、
`LineStackingStrategy=BlockLineHeight`，字号/行高/前景走 `Type.Content`/`Line.Content`/
`Brush.Text` 资源引用，与 `TextBody` 完全一致，块间无额外间距）。不聚焦、不参与 Tab
（预览窗永不激活的语义不变）；`ItemsSource` 为空即清空全部块，回收容器文本引用。

### 3. `PreviewWindow`（`PreviewWindow.xaml` / `.xaml.cs`）

- **测量封顶**：`TextSize` 对 `NeedsChunking` 的文本传入 `MaxLineCount = MeasuredLineCap(...)`。
  注意 `FormattedText` 的行高是字体自然行高（约 23.94 DIP）而排版是 `Line.Content=31`
  （BlockLineHeight），因此按自然行高换算 `ceil((560-58)/23.94)+1 = 22` 行；若直接按
  `lineHeight=31` 算成 18 行，`FormattedText.Height` 只有 430.9，会被算成 14 行、面板
  变成 492 高而不是 560。短文本（≤4000 字）不封顶，保持逐像素一致。
  `Typeface` 改为静态复用（`UiTypeface`）。
- **视图切换**：`TextHost` 改为 `Grid`（名字与 `Visibility`/`IsVisible` 语义不变），内含
  原 `TextScroller`（`ScrollViewer`）+ `TextBody`（`TextBlock`）与新的 `ChunkedBody`
  （`ChunkedTextView`）。`ShowTextBody(text, chunk)`：
  - 短文本：`TextBody.Text = text`、`ChunkedBody.Clear()`，与改造前一致；
  - 大文本：`TextBody.Text = text` 仍赋**全文**（Collapsed，不参与布局），
    `TextScroller`/`TextBody` 折叠，`ChunkedBody.Show(TextChunks.Display(text))`。
    这样探针断言 `TextBody.Text == card.Text`（`InteractionProbes.cs:160`、
    `PreviewDetailProbes.cs:148`、`PreviewWindowProbes.cs:55`）与复制/编辑语义全部保留。
- **生命周期**：`Fill` 调 `ShowTextBody(card.Text, chunk: card.Kind == EntryKind.Text)`；
  `TakeDown` 淡出完成后调 `ReleaseTextBody()`（清空 `ChunkedBody`、`TextBody.Text = ""`，
  满足 `ProbeBodyReleased`）；`OnWorkbenchEditKey`（钉住编辑 Esc 回只读）调
  `ShowTextBody(EditHost.Text, chunk: true)`，编辑后的长文同样分块。钉住编辑本身仍用
  `EditHost` `TextBox` 全文可编辑，未改。

## 前后实测（Release，真实 `PreviewWindow`）

合成文本（英文句 + 中文句重复；每行约 44 字，124k ≈ 3680 行）：

| 文本 | 改造前 ShowFor / settle / 滚到底 | 改造后 ShowFor / settle / 滚到底 | 端到端 |
| --- | --- | --- | --- |
| 10 KB（10,000 字） | 38.5 / 64.6 / 30.4 ms | 50.8* / 28.0 / 21.6 ms | 小文本阈值附近，收益有限 |
| 32k 字 | 94.1 / 286.4 / 122.3 ms | 16.8 / 22.2 / 15.6 ms | **~7×**（380 → 39 ms） |
| 124k 字 | 276.5 / 907.5 / 307.4 ms | 18.5 / 29.9 / 22.5 ms | **~20×**（1184 → 48 ms） |
| 1 MB | 1501.3 / 4386.0 / 1415.5 ms | 18.9 / 23.8 / 90.9 ms | **~115×**（5887 → 43 ms） |
| 5 MB | 5383.2 / 20344.5 / 7525.0 ms | 21.3 / 22.1 / 205.2 ms | **~250×**（25728 → 43 ms） |

\* 10 KB 的 50.8 ms 含首次调用 JIT/字体初始化；同一进程后续 32k/124k 稳定在 12–20 ms。
`box` 前后均为 464×560（合成文本宽 438 + chrome 26）。

`TextSize` 单独（`FormattedText`）：

| 文本 | 全量 | 封顶（MaxLineCount=22） | 尺寸 |
| --- | --- | --- | --- |
| 124k 中文 | 91.6 ms | 0.4 ms | 476×560（两者相同） |
| 1 MB 中文 | 914 ms | 0.3 ms | 476×560（两者相同） |
| 1 MB 单行中文 | 2105 ms | 3.6 ms | 476×560（两者相同） |
| 1 MB 混合 | 1282 ms | 0.9 ms | 464×560（两者相同） |
| 短文本（<17 行） | 0.1–0.4 ms | 不封顶 | 完全不变 |

## 测试

- `tests/Shiyu.Core.Tests/TextChunksTests.cs`（21 项）：`Split` 拼接还原、不拆代理对/CRLF、
  换行与空白优先、超长单行硬切、空串/短串、`Display` 去边界换行、空白块不吞、阈值、
  大文档线性有界。
- `tests/Shiyu.App.Tests/PreviewTextTests.cs`（15 项）：`TextSize` 封顶后与全量测量尺寸
  一致（124k / 1 MB / 124k 单行，476×560）；短文本不封顶且与原测量完全一致；≤阈值文本
  不封顶；1 MB 测量 < 1 s（实测亚毫秒）；大文本走 `ChunkedBody` 且 `TextBody.Text` 保留
  全文；短文本走原路径；切回短文本清空分块；`ReleaseTextBody` 清空两边；编辑后 Esc 恢复
  分块视图；离屏布局只实例化可见行（< 10%）；分块行字号/行高/换行/无额外 Margin 与原来
  一致；`Fill` 在短/大/非文本卡间切换并复位视图。

## 探针回归

见 PR 描述（`run-all.ps1 -SkipCoexistence -Strict -Name ...`）。

## 残余风险

- **钉住编辑**仍用整篇 `EditHost` `TextBox`（全文可编辑是产品语义），编辑长文时首次进入
  编辑态仍有一次整篇排版（未改）；Esс 退回只读时走分块视图。
- **超长单行（无换行/空白的超长无空格串）**：`FormattedText` 的封顶对英文长串仍有 ~80–105 ms
  成本（124k 拉丁长词/1 MB 单行拉丁）；即中文长行 3.6 ms、1 MB 中文单行 3.6 ms。极端
  长串已从 0.5–2.1 s 降到 ≤0.11 s；分块视图本身对单行也是每块一行、虚拟化正常。
- **分块边界排版**：切在换行处并删掉块尾换行后，实测 15 类样本块高之和与整篇高度差 0；
  切在空白处（英文长段）时 `Display` 删掉块尾空格，但 `TextBlock` 对块尾空格本就不折行，
  极端 `oneline-ascii` 样本（124k 全 `x` 无边界）块高和 +186 DIP（6 行）——纯硬切长串的
  块尾恰好折行时的差异，视觉上只是总滚动长度多 6 行，不影响首屏/滚动正确性。
- **滚动到中途**：虚拟化只保留视口附近容器，滚到中段/末尾是即时布局（滚到底实测
  22.5 ms / 90.9 ms / 205.2 ms，5 MB 的 205 ms 主要是一次性从顶滚到底触发大量行的
  估计高度校正）；逐格滚动每格 < 1 帧。
- **未测**：8 小时长驻/反复开关的内存与句柄；真实库 32k 级 6 条、124k 2 条条目的端到端
  容器探针（`preview`/`preview-workbench-local`/`interactions` 等已跑，均为短文本样本）；
  `LibraryDetail` 详情与 Space 全屏仍整篇排版（留后续 PR）。
