# 拾语视觉探针（票 15 / O-26）

对窄条、翻译面板、预览窗、结果编辑器等做截图、像素/UIA 断言和流程检查。
`run-all.ps1` 汇总白名单内的探针，报告和截图写到 `%TEMP%\shiyu-probe-results`，不进仓库。

## 怎么跑

```powershell
# 1) 先构建本工作树的调试版（探针模式只存在于 DEBUG 构建）
dotnet --version  # 10.0.x
dotnet build src\Shiyu.App\Shiyu.App.csproj -c Debug

# 2) 跑白名单全集和两项并存检查；部分探针会使用真实鼠标或键盘，留出空闲桌面
powershell -NoProfile -ExecutionPolicy Bypass -File tools\probes\run-all.ps1

# 只验收指定子集，排除两项并存检查，要求所选范围内没有跳过
powershell -NoProfile -ExecutionPolicy Bypass -File tools\probes\run-all.ps1 -Name "translation-log,result-editor" -SkipCoexistence -Strict
```

`tools/build-paths.ps1` 读取当前项目的目标框架。启动探针的终端需同时能解析正确的 `dotnet` 和桌面运行时；使用隔离 SDK 时，在该终端设置 `$env:DOTNET_ROOT`，并将它放到 `$env:PATH` 最前面。种子工具按目标框架分目录编译，不会使用旧版缓存。

`-Name` 只筛窗口探针。Windows PowerShell 5.1 的 `-File` 用一个逗号分隔的字符串，单项如 `-Name result-editor`。
只接受 `run-all.ps1` 中 `$probeNames` 的名字，按清单顺序去重。空项、路径、通配符、清单外名字
（即使有同名脚本，如 `reverse`、`capture-restore`、`free-engines`）会在启动任何探针前令整次运行失败。
`-SkipCoexistence` 才会排除开头的两项并存检查，报告标 `EXCLUDED`；这些检查和未选中的探针均不计 `SKIP`。
子集通过只代表本次所选范围通过。

### 验收规则

控制台和 `results.txt`（UTF-8，每次覆盖）都列出所选范围、严格模式、每项检查及详情，以及 `PASS / FAIL / SKIP`
各自的总数。自动化请取 `powershell.exe -File ...run-all.ps1` 的进程退出码（PowerShell 中为 `$LASTEXITCODE`）：

- `1`：任何 `FAIL`，包括 `defect:*` 复现已知缺陷、`window:*` 窗口没开、`data:*` 数据异常或 `runner:*` 执行错误。优先于跳过。
- `2`：加了 `-Strict`，没有 `FAIL` 但至少有一个 `SKIP`。跳过附原因（例如用户在场），不算通过的检查。
- `0`：没有 `FAIL`，且没有 `SKIP` 或未启用 `-Strict`。默认模式下即使所有检查都跳过也返回 `0`。

脚本缺失、抛错、非零退出、无检查返回、返回格式错误都记为 `runner:* FAIL`。
保留已返回的有效检查，继续跑后续窗口探针再汇总。初始化失败也会输出报告；写文件失败时控制台仍有结果，进程失败。
直接调用单个 `probe-*.ps1` 不经过这套验收逻辑。

### 只测试验收脚本（无 UI）

```powershell
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools\probes\test-run-all.ps1
```

只需 Windows PowerShell 5.1。测试把 `run-all.ps1` 复制到独立临时目录，用假库和假探针启动子进程，
核对真实退出码、控制台和 `results.txt`，结束时清理。不需要构建、联网或第三方模块，不启动拾语，
不触碰桌面输入、剪贴板或原有报告。它验证的是验收规则，不覆盖真实界面和并存行为。

### 不在 `run-all` 里的探针：`probe-reverse.ps1`（票 43）

反向输入框的端到端流程会往一个真的记事本里贴字、并把剪贴板换掉几秒，所以它**不进 `run-all`**，
要单独跑、且只在没人用电脑时跑（光标在动就整条 `SKIP`；`-Force` 强行跑）：

```powershell
dotnet build src\Shiyu.App\Shiyu.App.csproj -c Debug
powershell -NoProfile -ExecutionPolicy Bypass -File tools\probes\probe-reverse.ps1
```

流程：剪贴板放一段已知文字 → 记事本（临时文件）置于前台 → 以 `SHIYU_PROBE_CMD=reverse` 开探针实例
（假后端 + 监听剪贴板）→ 往框里输入两个汉字 → 等输出 `[EN] ` + 原文 → 向框投递 Enter →
UIA 读回记事本，应含该输出；剪贴板应回到原来那段文字；历史条目数应与播种时一致（回贴的写入与
还原不产生历史条目）；框内全部可交互元素有名字。已有记事本在跑、或剪贴板里是图片/文件时整条 `SKIP`，
绝不碰用户的那一份。

副作用：用户真实的拾语实例会把探针的几次剪贴板写入当成普通复制，在真实历史里留下至多两条探针
文字（删掉即可）；Windows 11 的记事本可能把贴进去的未保存文字留成下次启动时恢复的标签页，不保存关掉。

### 不在 `run-all` 里的探针：`probe-capture-restore.ps1`（用户实录 2026-10-15）

取词借走的剪贴板，在别的程序抢着读剪贴板时也得还回来。它驱动一个真的记事本、把剪贴板换掉一分钟
左右，所以同样**不进 `run-all`**，守则与 `probe-reverse.ps1` 相同（光标在动、已有记事本、剪贴板里是
图片/文件，都整条 `SKIP`），另加一条：**有拾语实例在运行时整条 `SKIP`**。模拟的读者占剪贴板的方式，
正好能让 0.16.0 及以前版本的剪贴板监听崩溃退出——2026-10-15 有一遍就这样把用户正在用的拾语弄崩了；
修好之后的版本不崩，也会把探针的复制记进真实历史。先关掉拾语再跑：

```powershell
dotnet build src\Shiyu.App\Shiyu.App.csproj -c Debug
powershell -NoProfile -ExecutionPolicy Bypass -File tools\probes\probe-capture-restore.ps1
```

流程：剪贴板放一段已知文字 → 记事本打开一句英文、全选、置于前台 → 以
`SHIYU_PROBE_CMD=capture-restore` 开探针实例（监听剪贴板），命令打开拖选徽标，依次跑六个场景：
拖选取词后徽标淡出时剪贴板正被占着 700 毫秒（应等它放手再还原）；拖选后自己按 Ctrl+C（淡出时不许
撤掉这一下）；剪贴板里是截图时拖选（不发 Ctrl+C、截图原样留着）；划词热键那条路在两个模拟读者
抢剪贴板时连取 8 次（一次都不许还原失败；同样的 8 次照原来的做法——读答案、写回都只试一回——一并
报出来对比）；别的程序写完剪贴板紧接着占住 700 毫秒（剪贴板监听不许崩，过一会儿要把这次复制记上）；
前台是全屏、置顶、无标题栏的窗（截图工具的框选蒙版）时拖选（不许发 Ctrl+C，之后亲手发的一回要收得到）。
"别的程序占着剪贴板"由探针实例的另一条线程扮演：它开着剪贴板，拾语的消息窗就打不开。

## 探针模式（应用侧）

探针跑的是**你自己工作树构建的** `Shiyu.App.exe`，靠两个环境变量与用户日常实例隔离（`App.xaml.cs`，`#if DEBUG`）：

- `SHIYU_DATA_DIR=<目录>`：数据目录与 `settings.json` 全部指向该目录（绝不读写用户真实设置）；
  单实例互斥量改为 `Shiyu-probe-<目录哈希>`，与用户的 `Local\Shiyu` 永不相撞（同目录的探针之间仍互斥）。
  同时**不注册热键、不装 Win+V/划词钩子、不监听剪贴板、不查更新、不弹首用引导**——用户实例不受任何影响。
- `SHIYU_PROBE_CMD=bar|panel|library|settings|quickbar|reverse`：启动即直接打开对应窗口（走与热键相同的内部方法）。
  `SHIYU_PROBE_ITEM` 让设置窗直接深链到某个设置项；`SHIYU_PROBE_TEXT` 给面板喂要翻译的句子。
- 反向输入框（票 43）的两个 DEBUG 旋钮，只给 `probe-reverse.ps1` 用：
  `SHIYU_FAKE_BACKEND=1` 装确定性的假后端（返回 `[EN] ` + 原文，不碰网络）；
  `SHIYU_PROBE_CLIPBOARD=1` 让探针里照常监听剪贴板（探针默认不监听），端到端核对"回贴的写入与还原
  不产生历史条目"要它在场。`Start-ProbeApp` 的 `-ExtraEnv @{ ... }` 参数负责只在启动那一刻设置它们。

`run-all.ps1` 开头有两项并存验证：由脚本自己握住 `Local\Shiyu` 互斥量再启动探针（模拟用户实例在场），
以及同目录双探针互斥（用户实例在跑时会自动 SKIP 这一项，避免广播唤起真窗口）。

## 在场检测（为什么有的断言会 SKIP）

悬停卡片的动作托盘需要**真实鼠标**（WPF 的 hover 只认真实指针），而抢一个正在用电脑的人的鼠标是不可接受的。
`lib.ps1` 的 `Test-UserPresent` 在交互前采样两次光标位置（间隔约 2 秒）：位置变了 = 有人在用 → 该断言记
`SKIP(原因)`，其余非侵入断言照常跑。悬停结束时会把光标放回原位。
（局限：在场但恰好没动鼠标会被误判为不在场；不在场但后台程序动了光标会被误判为在场。取安全侧。）

## 数据纪律

探针绝不用真实数据：`seed.ps1` 把数据目录重置为合成内容——12 条文本（中英混排、长/短、链接/邮箱/颜色/路径子类型）、
3 张程序生成的 PNG（免依赖的极小 PNG 编码器，不引 System.Drawing）、2 条文件列表、3 个标签、2 个分组、2 收藏、1 置顶；
正文一律「占位正文」字样。种子通过**临时编译的小工具**写入，该工具引用本工作树刚构建的 `Shiyu.Core.dll`、
直接调用应用自己的 `EntryStore` API——schema 永不漂移。生成器还会写一份探针专用的 `settings.json`
（自备密钥指向一个无 scheme 的地址，让面板翻译**确定性地**失败并抛出原始英文异常，不碰网络）。

## 脚本为什么 ASCII-only

PowerShell 5 对无 BOM 的非 ASCII `.ps1` 会按系统 ANSI 读出乱码，中文断言会静默失配。
因此本目录所有 `.ps1` 只含 ASCII；需要匹配非 ASCII 目标（如「←→」键帽）时，在运行时用码位构造：
`[string][char]0x2190 + [char]0x2192`。中文出现在 C# 种子源码里时同样写成 `\uXXXX` 转义。

## 断言清单（早期评审记录）

下表记录 `docs/review/2026-10-01-ui-design.md` 对应的历史测量，不是允许失败的清单；当前结果以本次报告为准。

| 检查 | 目标缺陷（评审出处） | 当时结果 |
|---|---|---|
| `defect:bar-double-radius` | 外壳双圆角（§3.1 P0，实测弧半径 ~12 DIP，应与 DWM 的 8 对齐） | 红（测得 15.7 DIP，含描边/AA 系统偏置，阈值 13.5 为经验标定） |
| `defect:bar-keycap-arrows-clipped` | 按住 Ctrl 后「←→」键帽被裁成横线（§3.2 P0） | 红（徽章内墨迹仅 2.7 DIP 高） |
| `defect:bar-tray-delete-danger-color` | 删除钮危险色未生效（§3.4 P0，R1 吞色） | 红（删除与邻居字形同为 rgb 87,96,106）；需真实鼠标，在场则 SKIP |
| `defect:panel-raw-english-error` | 错误态透传 .NET 英文异常（§3.6 P0） | 红（'An invalid request...'） |
| `defect:panel-double-radius` | 面板外壳双圆角（§3.6 P0） | 红 |
| `defect:settings-segment-contrast` | 选中分段文字对比 <4.5:1（§3.9 P0，R1） | 红（2.98:1，字色恰为 #1F2328） |
| `defect:library-bottom-overlap` | 底部按钮组相撞（§3.8 P0） | 绿（当前构建默认宽度下未复现，作为回归护栏保留） |
| `defect:quickbar-tiny-main-text` | 主文本回落 12 DIP、小于自己的元信息行（§3.7 P0） | 红（行盒 16 vs 18.7 DIP） |
| `defect:quickbar-invisible-selection` | Enter 目标几乎看不见（§3.7 P0，Aero2 焦点样式） | 红（选中行 0 个令牌 accent 像素） |

## 怎么加新断言

1. 在对应 `probe-<window>.ps1` 里用现成积木：`Get-WindowShot`/`Save-Shot`（PrintWindow 截图）、
   `Get-UiaTree`（只读 UIA 枚举，元素带 Name/ClassName/Type/矩形）、`Send-ProbeKey`（PostMessage 键，
   **永远不要发 Enter**——Enter 会往用户的前台窗口粘贴）、`Get-Pixels`/`Get-Px`/`Get-CropPixels`（像素取样）、
   `[Shiyu.Probe.Pixels]` 里的 C# 快速像素分析（色块/墨迹盒/墨迹核心色/计数）。
2. 度量先于阈值：把测得值原样写进 detail（如对比度、半径、像素数），阈值给依据。
3. 命名：复现已知缺陷用 `defect:<window>-<short-name>`，FAIL=缺陷在；数据/环境健全性用其它前缀，FAIL=探针出问题。
4. 保持 ASCII：匹配中文 UI 时用序数特征（元素顺序/尺寸/码位构造的字符串），不要往 `.ps1` 里写中文字面量。
5. 用 `Add-Check` 登记，最后 `return $script:Checks`。每项须有非空字符串 `Check`、`Detail` 和大写 `Status`
   （`PASS`、`FAIL`、`SKIP` 三选一）。日志用 `Write-Host`，不要混进成功输出流。新增探针评估副作用后再登记到 `$probeNames`。

## 其它注意事项

- 探针宿主进程会先请求 Per-Monitor-V2 DPI 感知——没有它，跨显示器的窗口矩形/光标/UIA 坐标会被系统
  虚拟化，和 PrintWindow 的像素对不上（本机踩过：截出 2x2 的「窗口」）。
- 找窗口靠 pid + DIP 宽度（384/420/460/560/1150）匹配，因为 WPF 窗口类名是每实例随机 GUID；
  窗口的实际缩放由「测得宽度 / DIP 宽度」推导，不信 `GetDpiForWindow`（跨进程会报错值）。
- 窗口出现后会被挪到主屏固定位置再测量：窄条/面板类浮层默认开在光标旁，多屏机器上光标可能在任何一块屏。
- 输入法会跟着激活的搜索框在探针进程名下挂一个状态窗口（`FyPY_Status`），与探针窗口无关，宽度过滤天然排除。

## 免费引擎网络探针（票 41 / ADR-0013）

`probe-free-engines.ps1` 与上面那组视觉探针**不是一回事**：它是纯 PowerShell，**不启动拾语、不读它的数据**，
只对免费引擎依赖的两个**非正式**网页接口发真实请求——必应翻译页面（取会话）与 `ttranslatev3`、腾讯交互翻译
`transmart.qq.com/api/imt`。接口随时可能变形，这是发版前自己发现的办法（发布检查清单里有对应一行）。

```powershell
# 发版前的那一遍：直连，全部检查（约 17 个请求）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\probes\probe-free-engines.ps1 -Route Direct

# 直连 + 走系统代理各一遍（Route 缺省就是 Both）；代理那一遍可以只做冒烟，3 个请求
powershell -NoProfile -ExecutionPolicy Bypass -File tools\probes\probe-free-engines.ps1 -Route SystemProxy -Quick

# 只取一次必应页面并存下来（HTML 夹具的来源；页面里有一枚真令牌，别原样提交）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\probes\probe-free-engines.ps1 -Route Direct -SessionOnly -SavePage out.html
```

- **两条路径**：`Direct` 用 `HttpClientHandler.UseProxy = $false`；`SystemProxy` 用默认 handler（Windows 系统代理 /
  `HTTP(S)_PROXY`）。本机开着 127.0.0.1:7890 之类的代理时两条路径的结果真的不一样（经代理访问 www.bing.com 会
  跳到 cn；谷歌 gtx 直连超时、经代理首发 429），没开代理的大陆用户看到的是直连的结果。
- **检查项**：`bing:session`（页面能解析出令牌 / IG / 第一个 data-iid，TTL 是毫秒）、`bing:<源>-><目标>`（每种目标语言
  一条，同时校验译文的文字系统，所以"200 OK 但语言不对"不算过）、`tencent:<源>-><目标>`（同上，第一条用 `auto`
  源语言）、`info:tencent-auto`（TranSmart 接不接受 `auto`）、`info:tencent-empty`（`text_list` 里的空行是否原位返回）。
  语言码表是 `FreeEngineLanguages` 的副本，两边要一起改。
- **输出**：每项一行 `PASS / FAIL / SKIP`，带耗时（毫秒）；末尾汇总并报告发出的请求数。有 FAIL 时退出码为 1。
  **离线**（没有任何可用网络接口）时 SKIP，退出码 0；
  网络在、接口连不上则是 FAIL——用户那边也是同样的结果。
- **别刷接口**：这是别人的服务器。完整一遍约 17 个请求（`auto` 被拒时 18），同一个目标引擎连续两次失败就不再问
  （剩下的项记 SKIP）；不要放进循环或定时任务。
- 与上面的视觉探针一样，脚本只含 ASCII：中文测试句在运行时用码位拼出来。
