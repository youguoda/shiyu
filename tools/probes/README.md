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

### 0.18.6 历史与请求归属回归

```powershell
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools\probes\run-all.ps1 -SkipCoexistence -Strict -Name "library-layout,library-ai,interactions,paste-delivery,panel-templates,result-editor,overlay-pin,translation-log,settings-more,shortcuts,expressions"
```

- `library-layout`：在临时库生成 240 条混排数据。核对分页、分段和吸顶，交替缩放窗口，跨日期混选两图两文，外部改组名后仍选择同一批条目。12 轮批删、撤销、按预置识别文字搜回新 ID，再切空结果。另验后台连续改组名 8 次只重载一遍、保留多选顺序、自身写入期间不漏后台通知、关闭后不再重载。监听 Dispatcher 异常，不能只看进程还在。
- `bar-newest`：17 条种子加 250 条历史。先按 120 DIP 步长上下各滚动 20 次，检查实际偏移、可见区首尾和相邻行间距；`scroll` 记录实际容器峰值和调度至 WPF 空闲的 P95 / 最大耗时，不代表物理滚轮或 DWM 帧率。再翻到底，轻量开启和关闭分别要求隐藏后释放全部 267 条或保留全部，并核对五条重开及后台写入路径。`long` 用同一份 10 万行合成文本构建窄条和历史行，核对全文保留、500/300 截断不切开 UTF-16 代理对，两个构造路径合计托管分配须小于 64 KiB，不含输入字串、数据库和模板渲染。
  - 此探针的独立种子保留一次首用提示，检查首次可见、排版后和下一次呼出的页脚。400 DIP 高的窄条置顶 36 条后，普通区要保留至少 100 DIP，两区首行可见且右下角拖柄可用；置顶不应生成 15 个及以上容器。`pinKeys` 通过导航方法走到区末、跨区、返回和重新呼出；`pinPage` 初始整页 100 条都是置顶，滚动置顶区后再取第二页并按库中顺序展示。`pinSearch` 深滚后搜索应显示首个命中。`pinDelete` 仅在临时窗口关闭删除保护，删除合成首行时检查 1–9、0 对应的实际行和首枚键帽、无编号行不显示空帽，随后撤销。不注入真实键盘、鼠标或粘贴。
- `preview-workbench-local`：工作台在合成库、内存剪贴板和本地坐标上检查钉住、存为新条目、草稿、芯片、强制关闭、缩放和平移后换图、双击收方块，以及颜色、邮箱和文件动作。另验一格拆为 8×15、两格合并为 240、反向还原、64 DIP 缩放下限和最小窗内再放大、关闭中迟到的滚轮和双击。窗口移动只对探针自己的窗口执行，验证移窗后同卡再显不回锚。要求 29 项完整、无指针移动请求、无剪贴板写入和贴回。此项不覆盖鼠标按下、捕获和物理拖动；另有使用真实光标的 `preview-workbench`，仅在空闲的专用桌面运行。日常桌面只选 `-Name preview-workbench-local -SkipCoexistence -Strict`，不要运行全集。
- `interactions`：核对文字→图片→文件→文字时只创建对应的正文控件。用临时目录和缺失文件，在构建行的过程中填入文件夹缓存，核对窄条和预览的实际图标、路径状态、淡出重开和隐藏清理。另验窄条仅用图片识别文字查找、删除、点击撤销，在保持查询词且原图已清理时恢复命中。内存接收端验证取用缓存、旧结果晚到、写入失败和筛掉再搜回的行为，不碰真实剪贴板。
- `paste-delivery`：真实 WPF 窗口配内存剪贴板、模型及按键接收端。验证窄条钉住和隐藏、批量顺序、目标切换、权限降级、反向框等译文及面板自动复制期间的新复制优先。另验免费翻译部分结果不自动复制、记录或贴回，手动复制和完整重试保留备注。无需记事本、真实粘贴或提权，不替代跨进程人工接收。
- `ocr,ocr-library`：前者核对 Windows 离线识别和输入队列延迟；后者在临时库生成 250 张带固定词和不同序号的图片，核对最近 200 条候选、逐张按需识别、删除原图后的缓存和搜索。缺语言包的分支用参数模拟，实际无识别器时 `ocr-library` 报 SKIP，不作为识别成功。
- `settings`：用 UIA 确认选中的主题按钮在屏幕内，按该按钮的 WPF 1.5 倍渲染测字色和底色（≥ 4.5:1），不再用全窗中最大的蓝块猜测按钮位置。此项不验证 DWM 桌面合成。
- `shortcuts`（G-22）：临时配置和内存注册器核对托盘菜单数据、改键、冲突、回退及设置状态。640 / 880 DIP 检查五个区域的键帽、说明、自动化名称及托盘跳转；历史两页检查速查初始页、滚动、Esc 和复制原文。另用内存剪贴板核对窄条纯文本与原格式、图片和文件不误贴、两页列表及反向输入的回车归属；`expressions` 覆盖本地查找，`interactions` 补悬停键帽和提示。组合键走处理函数参数，不合成系统按键，不注册全局热键。中英文说明由 `ShortcutDocumentationTests` 读取仓库根目录的 README 验证。
- `reverse-enter,reverse-select`：每次使用独立临时目录，在固定位置打开不激活的反向窗口，检查按钮状态、改写前确认、选区复制能力、行距和进程内组字事件。必须能读到可见、未激活、无真实接收目标、零写入和零贴回记录。另在空会话经过失焦保护期后调用失焦处理，验证关闭后迟到输入和点击不启动翻译。不能代替实际热键呼出、物理按键和鼠标拖选。
- `practice`：在隔离目录运行首屏练习和设置「重看教学」。练习只用内存库，热键为内存注册器；检查选择、组字、查询、数字、错选、剪贴板命令禁用、按需配置、文件被占用、重试和返回。仅呈现固定翻译示例，不点击测试连接与测速，不使用真实模型。`practice.png` 是合成数据的 WPF 内容渲染。
- `recording`：独立时钟、内存库、剪贴板替身。核对暂停时三个窗口的时间、空态和筛选，模拟时钟回拨、连续唤醒、实际 WPF 定时器、后台恢复和关窗解绑。另验徽标生命周期及后台连续写入 12 条、与本窗编辑重叠、轻量隐藏释放分页与旧容器订阅、隐藏期间改设置和迟到筛选不重新加载、立即重开和关闭时的窄条列表刷新。不监听真实剪贴板、不改变系统时钟和电源状态。
- `location`：使用临时设置和专用子目录验证 640 DIP 窄窗、磁盘占用重复刷新、同步路径提示、确认期间改选、拒绝混用、写盘失败后重试、两种撤销切换方式。另在进程内重新加载设置，改名和重新创建目录，核对真实文件标识、恢复窗口默认退出、返回上一个库、设置占用、接回原目录重试及新库重开。用同步信号核实启动打开只做一次、能和 UI 线程准备主题交叠；模拟主题失败后独占打开数据库确认释放，开库异常仍报原类型。探针自身仍固定在隔离根目录，不打开系统文件夹选择器，不重启日常应用，不在日志中记录路径。旧库、加密备份和重载后找回另见 `tools/checks/verify-library.cs`。
  - 另启动六个独立 Debug 进程，各自仅有一份损坏的合成设置，核对退出码、原文件 SHA-256 和目录内容。预期在启动读取阶段停止，未创建库和其它文件；此处借用 `cold-start` 作为意外继续运行的退出路径，不产生任何时延样本。实际系统对话框在探针模式跳过。
- `backup-nonempty`：合并、覆盖已有库后，锁住临时设置文件，通过实际结果窗口的按钮分别保留本机设置和仅重试设置。检查默认焦点、写入失败时的原文件、成功后的单次同步、排除规则、重试期间新增记录及原图缺失提示。另模拟设置已提交后订阅方抛错，不能提示回滚或提供重写按钮。第二轮的原图不足数是合成的，真实写入失败另由 `BackupTests` 验证。未使用文件选择器、用户目录或系统剪贴板。
- `settings-more`：验证低频项折叠、搜索跳转、缩窗时的放大镜、输入法、末行可见、名称和关闭父开关时不更改配置。另验排除试算的内置名单、内容规则、无命中、编辑失效、清空、折叠、切页和设置文件与历史条数不变。只在输入样例前渲染空白控件，日志不记样例。
  - `follow` 在上述只读检查结束后向临时设置写入外部变化，验证自定义语言重新选择、应用排除与正则草稿合并、折叠不重写、锁文件回退、最后一个动作不能关闭、旧控件事件无效。按真实行中心调用上下换位逻辑并重读磁盘，未捕获系统鼠标，物理拖动另验。
  - `number*` 用临时库里的「文本行数」验证未改值失焦、外部更新时的草稿、锁文件时的拒绝和重试、连续提交一次写入、越界与非数字回退、再次跟随设置。以控件失焦事件驱动，不发送系统键盘事件。
- `ui-layout`：六类真实 WPF 窗口，应用浅色/深色 × 14、16、18、20、22 DIP；测按钮边界、祖先裁切、设置样例和内容字号。另测降级外壳、长标签、长词头、错误栏、短窗、草稿保护、F6 焦点、按钮按键归属、锁文件失败与重试。使用内存模型、临时设置和进程内键盘事件，不触碰系统个性化或真实剪贴板。`reverse-compact.png`、`content-sample.png` 由 WPF 离屏渲染；不代表物理多屏、讲述人或高对比度验收。
- `monitors`：在应用进程枚举显示器，主屏出发逐屏访问后回主屏。对照工作区、真实 HWND 像素边界与 WPF DPI，核对窄条、徽标、反向输入、翻译、钉住图文预览，另用合成上邻屏测收边。用内存库和固定锚点移动探针自己的窗口，不移动系统指针，不注入按键，不改显示设置。`%TEMP%\shiyu-probe-run\monitors\monitors.log` 记录边界及判断；缺副屏或缩放相同时分别报 `SKIP`，严格模式下只跳过也返回 2。物理拖动及屏幕热插拔仍需人工核对。
- `bar-dock-start`：使用两次隔离启动分别检查顶缘细条和离开顶缘的记忆位置。模拟进入时，记录产品实际采用的全屏判断；正常桌面要求滑动结束且窗口物理顶边等于工作区顶边。遇全屏置顶窗口则另验不展开、不滑动、矩形不变，普通悬停项记 `SKIP`，不强行展开。`test-performance.ps1` 包含相关合成日志回归。
- `accessibility`：隔离进程中模拟黑底和白底高对比度、同主题改色及减少动画。读取真实 WPF 控件颜色、选区、动画时钟和自动化节点，检查窗口钉住、历史混选后的标签和实际库记录、错误条通知合并和关闭。`message21/26/794` 分别直接调用系统颜色、设置和主题消息处理入口，只读当前 Windows 偏好。日志 `%TEMP%\shiyu-probe-run\accessibility\accessibility.log` 不记录条目或错误正文。未切换系统设置或启动讲述人，不代表实机朗读与桌面合成验收。
- `model-speed`：在 660 DIP 的设置窗以仅内存 HTTP 处理器回放固定流，点击真实的「流式测速」和「发送一次」。核对披露、未确认零请求、首段实际绘制、首测与复测样本、服务用量、限流、迟到、编辑、无关设置广播、切页和关窗。另给真实免费引擎状态行一个短暂的合成期限，核对到期刷新、切页停表、返回同步和关窗解绑。只在绘制判定后保存合成预设行，不请求真实模型；模拟时间不是线上速度。
- `library-ai`：真实历史窗和菜单配内存模型、静默剪贴板替身。核对配置、确认前零请求、目标与实际条数、排除、切换页签及语向、旧按钮和重复点击、停止与晚到、断流、标签归属、选中顺序、只重试失败项和跨页找回。确认栏图只含合成模型与统计；通过实际发送内容和数据库写入判定，不调用线上服务。
- `editor-flow`：从历史正文、历史 AI、翻译记录、钉住的预览、整段／逐句翻译、反向输入打开编辑器。使用临时库、内存模型与剪贴板核对实际请求、来源变化、空白选区、重排、原窗口与记录不变。`emptyRange` 模拟选区经过空快照再到另一段文字，验证不复制、不打开全文编辑器、朗读目标为空。区分行头拖出与正文拖选，不启动真实跨应用拖放。
- `expressions`：用临时库、模拟模型和内存剪贴板走面板收藏 → 窄条双向查询、Enter 与贴回 → 历史详情、编辑、术语 → 反向输入离线查找 → 翻译记录主动收藏与移除配对。覆盖输入法、旧请求、草稿、320 DIP 窗宽与 80 DIP 输入高度上限、Tab 换向和失效结果，`expressions.png` 只含合成数据。不替代真人隔日找回。
- `vocabulary`：用内置词典收词，临时库验证生词筛选、Anki CSV 和普通记录 Markdown。操作导出范围弹窗的选中、匹配、整本和取消，使用实际导出器写临时文件，不弹系统选文件框。检查移出后旧文件完整、筛选中不能清空，以及清空确认和取消期间新增记录仍在。没有向 Anki 发送数据。
- `result-editor`：无模型也能编辑复制；用模拟模型核对逐层解释、分支恢复、滚动位置、停止和断流的未完成标记、切模型后再次确认与 Esc 取消。
- `stream-jank`：整段 Markdown、逐句原译配对和可选取控件的文字都与固定后端全文比对，等最后一批渲染完再结束计时。两轮各至少 100 次输入采样，最大 ≤ 150 ms、P95 ≤ 50 ms，单次 UI 操作 ≤ 100 ms。`editor-flow` 另用 40 句验证批间选取、重排后选区失效、切视图和旧批取消。
- `panel-templates`：另验换词、切回翻译、暂停补例句、显式停止和关窗。连续换向 10 次，故意在最后一轮完成后逆序交付过期片段，再切模板、停止、重新生成。真实网络可达性与模拟取消测试分开。
- `translation-log`：隔离面板和反向框各提交一条记录。反向框使用固定锚点，不争抢前台，检查拖动后的增长、Esc 关闭及迟到输入；真实激活和跨应用贴回需另验。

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
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools\probes\test-free-response.ps1
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools\probes\test-performance.ps1
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools\probes\test-resources.ps1
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools\probes\test-latency.ps1
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools\benchmarks\test-trend.ps1
```

只需 Windows PowerShell 5.1。分别验证汇总器、免费翻译响应、窗口日志、资源时序和负载、冷启动与取词分段、趋势脚本。均用合成输入，不构建、不启动拾语、不联网，也不触碰桌面输入、剪贴板或原有报告。

### 更新与回滚（G-12）

在 Windows 仓库根目录还原解决方案依赖，使用 .NET 10。两条命令分开判定；不需要线上版本、正式密钥或实际安装目录。

```powershell
dotnet build src/Shiyu.App -c Debug --no-restore
if ($LASTEXITCODE) { throw 'Debug build failed' }
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools/probes/run-all.ps1 -SkipCoexistence -Strict -Name update-flow
if ($LASTEXITCODE) { throw 'Update window regression' }
dotnet run --file tools/installer/verify-handoff.cs
if ($LASTEXITCODE) { throw 'Update handoff regression' }
```

- `update-flow`：非激活 WPF 窗口，真实按钮、进度条、清单解析和暂存。内存 HTTP 处理器回放断网、缺签名、错误签名、正文到一半暂停、关窗后迟到、立即重新下载、就绪后关窗，以及交接失败后在同一窗口重试。替换对象是临时目录内的文本文件，不执行模拟安装包。版本比较另用带 `-rc1` 后缀的 Debug 构建复测。
- `verify-handoff.cs`：只从当前源码生成两份版本号不同的 Debug 构建，工作目录和数据均为一次性副本。内存发布源用临时签名回放完整 ZIP 与 SHA-256，缺签名和错签名均须拒绝。工具在旧进程运行时启动真实 `--finalize-update`，先锁最后一个目标文件，核对回滚后整个目录树、文件内容和退出码；再启动旧版、解锁重试，核对新进程的路径、版本、17 条记录的摘要、3 张原图和设置文件哈希。失败时保留临时证据，快照进程最长等 45 秒后自行退出。
- 两组各自覆盖窗口和进程边界，未从托盘驱动正式客户端、未访问发布服务或执行安装器。交接进程退出码：`0` 已替换且已发起重启，`1` 未替换或已回滚，`2` 需核对恢复备份，`3` 已替换但未启动。`0` 本身不能证明新版可用，必须另核对新进程。

### 图片清晰度和连续缩放

在 Windows PowerShell 5.1 中先构建 Debug，桌面测量串行执行：

```powershell
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools\probes\run-all.ps1 -SkipCoexistence -Strict -Name 'preview-detail,preview-decode-cost,preview-churn'
if ($LASTEXITCODE) { throw 'Preview regression failed' }
$checks = 1..3 | ForEach-Object { & .\tools\probes\probe-preview-zoom-perf.ps1 -LocalInput }
if ($checks.Count -ne 57 -or @($checks | Where-Object Status -ne 'PASS').Count) { throw 'Preview checks failed' }
```

- `preview-detail` 在隔离库生成横、竖两张长边 16384 像素的条纹图，双击变方块、恢复 1:1，渲染完整 WPF 内容后在可见区取样。各测首、中、尾的颜色和单像素边界，并验证平移复用、原图丢失、缩回与待解码时切卡。只测渲染输出，不是桌面截图。
- `-LocalInput` 通过独立调试命令用固定屏幕坐标进入缩放队列和平移逻辑，不移动或捕获真实光标。每次输出独立原始日志；可加 `-Software`。不加 `-LocalInput` 的旧路径仍需空闲桌面，会移动真实光标，不能把两种模式混作同一组结果。
- 可附加 `-LocalInput -QueueControl`：到达上限后，在同一窗口原地依次投递 120 次空操作和 120 次已触顶滚轮，小图顺序反转。每轮多 4 项 `perf:queue-*`，总共 23 项。两组分别检查 P95、最大值、样本数及画面几何不变；不从滚轮时间中扣除空操作延迟。一次只运行一个渲染档。
- 或附加 `-LocalInput -TraceWheel`（与 `-QueueControl` 互斥）：每轮额外核对 8 段 640 格的时序，共 20 项。`trace` 行在测量完成后写入，时间为同一张图、同一轮的 `Stopwatch` 计数，除以 `freq` 得秒。`events` 逐条为序号、投递、开始、返回，`resize` 为同步窗口矩形调用起止及目标宽高，`frames` 为 WPF 回调时刻；`edge` 是倍率触顶或触底且收框完成的时刻，不是显示器呈现。时间线另用 `trace-*` 场景，不混入常规性能记录。
  - 只对排队超过 50 ms 的事件分类：`duringResize` 与窗口矩形调用重叠，`afterEdge` 在上下限已落实后投递，`other` 为其余；`lateWithFrame` 另外统计等待期间有帧回调的事件，不能直接相加。重叠不是因果关系，不能从总耗时中扣除。回放：`. .\tools\probes\wheel-timeline.ps1; Read-WheelTimeline (Get-Content -LiteralPath $log -Encoding UTF8)`，其中 `$log` 为 `flow:preview-wheel-trace` 输出的原始日志。校验全部序号、时间先后、时钟、窗口调整、帧模式，按原探针的 `floor(n × 0.95)` 零起点下标复算 P95 和最大值；例如 40 格仍取第 39 个，不另改口径。
- 只重判一份已保存的进程内日志：`& .\tools\probes\probe-preview-zoom-perf.ps1 -LocalInput -ReplayLog $log`，原测试使用过 `-Software`、`-TraceWheel` 或 `-QueueControl` 时一并传入。回放不启动应用，不能接受 `-Exe` 或 `-MetricsFile`，结果不作为新测量。四组都核对图源、上限和回零、收框、方块恢复与实际物理尺寸；不能只通过大图或无观察器一组。
- 每轮分别在有、无持续 `Rendering` 回调时对 4K 和 900×300 图片各放大 120 格、缩小 40 格；4K 再平移 30 次。两组输入探针、滚轮排队及有回调时的帧隙均要求 P95 ≤ 50 ms、最大 ≤ 150 ms。`-LocalInput` 另查锚点漂移 ≤ 2 DIP。保留最差一轮；连续渲染不是实际混合工作负载，进程内输入不代替系统鼠标验收。

### 大库、热呼出和长稳（单独运行）

先构建 Debug。每次重建独立临时库，不用真实剪贴板；测量期间别并行构建或跑别的性能测试。窗口测试需空闲桌面。

```powershell
# 2 万条，轻量开、关各 100 次，默认需专用接收窗真正在系统前台
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools\probes\measure-hot-summon.ps1
# 系统不交出前台时，只测 WPF 内部；-Software 只改变子进程渲染
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools\probes\measure-hot-summon.ps1 -LocalFocus -Software
# 对照：相同 Debug 构建，空载进程内不运行采样循环，从进程外每 30 秒记录一次
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools\probes\measure-memory.ps1 -Minutes 60
# 以下脚本返回检查对象，自动化调用时检查 Status，不要只看进程退出码
& .\tools\probes\probe-bigdata.ps1 -Count 20000
& .\tools\probes\probe-soak.ps1 -Idle -Minutes 60
& .\tools\probes\probe-soak.ps1 -Minutes 480
# 每 10 秒一条，不动系统剪贴板。10 分钟只能做短测，24 小时项必须跳过
& .\tools\probes\probe-soak.ps1 -LocalCopies -Minutes 10
```

- `measure-hot-summon` 每档先预热一次。计时到搜索框有键盘焦点、置顶首行和最新普通行均布局完成、选择正确。收起后等待 400 ms 不计入，每次检查轻量档已释放分页、常驻档仍保留同批卡片。每档 P95 ≤ 150 ms；样本不全报错，`-Runs 3` 只做冒烟。`-LocalFocus` 使用进程内窗口锚点和失焦收起路径，**不证明** Windows 前台切换、全局热键、插入符定位或桌面合成。原始日志在 `%TEMP%\shiyu-probe-run\summon-timing-<渲染>-<焦点>\summon-timing.log`。
- `show` 是呼出调用用时，`layout` 含后续调度与布局至 WPF 空闲。`input` 四道查询分别给出输入到开始筛选、应用筛选、后续布局和总耗时；`query` 在同库独立重放 `Find` + `CountMatching`，不是 `input` 之外的额外 UI 耗时。脚本校验样本编号、渲染档和阶段之和，按原始样本重算 P95，生成同目录下的 `summon-<UTC 时间>.json`。做趋势对比时须使用相同的 `focus`、`render` 和 `runsPerMode`。
- `probe-bigdata` 的 3 次含首次建窗，另测 4 次查询和 7 天保留清理。核对过期与未过期、置顶和收藏条目，清理在 10 秒内完成且剩余 ID 集合完全匹配才通过。
- `probe-soak` 默认使用不激活、无真实剪贴板端口的窄条。每写 5 条打开一次预览，每 25 条写一次翻译记录，核对计数，不能只看历史增长。`-Idle` 不呼出窗口，`-Software` 仅改变子进程。每 30 秒取工作集、私有内存、托管堆、累计 CPU、线程、句柄、GDI 及 USER 对象，不强制 GC。输出 `%TEMP%\shiyu-probe-run\soak-<负载>-<渲染>-<轮次>\soak.log` 和 `soak.json`，含构建指纹与每小时摘要。滚动日志含 `.1` 也要检查，`error`、缺日志、漏采、中断、提前退出均失败。首尾工作集净增 ≤ 60 MiB 只是初筛，`-Idle` 满一小时另核对 120 MiB，未满记 `SKIP`。
- `measure-memory` 从外部读取自己启动的隔离副本，不连接日常运行的拾语。每次独立建库，JSONL 报告位置由脚本打印。与 `probe-soak -Idle` 在相同运行时、渲染档、时间段对照，排查定时采样本身的影响。缺样、提前退出或一小时工作集超预算均报错，不替代生产版验证。

### 24 小时本地轮换与离线核对（G-18）

在专用、可丢弃的 Windows 测试机上运行，先确认临时盘有足够空间存放 2,880 张合成图及缩略图。不要为跑测更改日常机器的电源设置。`-LocalCopies` 以内存监视器触发真实 `ClipboardPipeline`，每 10 秒轮换文字、900×300 PNG 和文件路径。检查图片实际解码、缩略图、原图及每条入库结果，日志按顺序和时间复核，偏离首条推算的计划时间超过 2 秒即失败。此路径不验证 Windows 剪贴板通知、真实唤醒或第三方应用。

```powershell
$checks = @(& .\tools\probes\probe-soak.ps1 -LocalCopies -Minutes 1440)
if ($checks.Count -ne 3 -or @($checks | Where-Object Status -ne 'PASS').Count) { throw 'Incomplete or failed copy soak' }
```

满 24 小时须有 2,881 个进程样本和 8,640 次按序记录，工作集较首样本增长 ≤ 20%，日志无 `error`。不剔除首次解码；不足 24 小时 `perf:soak-copies-day` 为 `SKIP`。另审工作集及句柄是否持续上升，不能仅凭首尾下结论。

离线复查时把 `$dir` 指向脚本打印的那份**隔离数据目录**，不要指向日常数据库。仅旧版 `tag=start|c1|...|end` 空闲格式加 `-Legacy`，旧样本没有 GDI/USER 记录。外部样本用 `external`；默认压力场景用 `mixed`，复制轮换用 `copies`。不改原始文件。

```powershell
. .\tools\probes\resource-samples.ps1
$run = Read-ResourceRun -Directory $dir -Load external -Minutes 60 -Render default
$run | Select-Object status, minGapMs, maxGapMs, cpuDeltaMs, driftMiB, growthPercent, errors
$run.hourly
```

### 启动、取词与性能趋势（G-14）

在 Windows PowerShell 5.1 中串行执行，使用本工作树 Debug。`EnvironmentTag` 由操作者指定，换机器、系统、缩放或负载时分开命名。以下测量不发送真实热键，不读写系统剪贴板，不联网请求模型。

```powershell
$history = Join-Path $env:TEMP 'shiyu-perf'
$opts = @{ MetricsFile = Join-Path $history 'desktop.metrics.jsonl'; EnvironmentTag = 'desk-150' }
& .\tools\probes\measure-cold-summon.ps1 @opts
& .\tools\probes\measure-capture-to-panel.ps1 @opts
& .\tools\probes\measure-hot-summon.ps1 -LocalFocus @opts
$checks = @(& .\tools\probes\probe-stream-jank.ps1 @opts)
$checks += @(& .\tools\probes\probe-preview-zoom-perf.ps1 -LocalInput @opts)
if ($checks.Count -ne 23 -or @($checks | Where-Object Status -ne 'PASS').Count) { throw 'UI probe failure' }
& .\tools\probes\measure-memory.ps1 -Minutes 60 @opts
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools\benchmarks\trend.ps1 -Path $history -Html "$history\trend.html"
```

- `measure-cold-summon` 复制同一 17 条库，默认启动 20 个全新进程。托盘注册成功取最大值；进程启动到首次可操作、首次呼出调用到可操作、隐藏 400 ms 并核实轻量释放后再呼出分别取 P95。首开必须只构建一轮卡片，两个分组和三个标签应就绪。超时、缺样、进程或渲染档不符均不剔除重算。`seed.ps1` 同时支持 Debug 常规构建和 win-x64 发布目录的 SQLite 布局，不允许运行 Release 探针。
  - `phases.log` 中 `launch` 从 WPF `OnStartup` 开始，含设置、主题、开库剩余等待（`storeJoin`）、托盘、模块和调试分发等主线程区间，不含进程到 `OnStartup` 的时间。`library` 另记临时库打开时长和与主题初始化重叠的部分，不能再加到总耗时，也不能从总耗时扣掉。脚本核对交叠与分段和原端点一致，另列每段中位数，不能相加当作总时间。实际数据目录的身份核对和恢复另由 `location` 验证。
  - `first` 分开记录 Window 基础构造、XAML、其余构造、会话准备（含选择页脚）、筛选项、查询、卡片构建、定位计算、创建窗口句柄、移动、显示、激活、搜索框聚焦、全选、提示记次和空闲前剩余工作。`-ui` 行分段值为 UI 线程 `JIT 毫秒/托管分配字节`，已包含在各段内，不能再加到总耗时。`content` 是 WPF `ContentRendered` 自呼出开始的时间，若本轮没有该通知则记 `-1`（复用同窗常见）；不是实际呈现，也不替代就绪检查。`-rows` 行在计时结束后读取。
  - `first-window` 前六项为相对呼出起点的事件时间。`source` / `attached` 包围 `OnSourceInitialized` 基类和监听器；`beforeSource` 为进入 `EnsureHandle` 到该事件前的时间，并非 GPU 独占时间。`activated` 记窗口激活，`inputStart` / `inputEnd` 只包围搜索框的两个键盘焦点事件，不能代表系统输入法初始化；`loaded` 记窗口加载。`measure`、`arrange` 累积窗口根节点相应工作。`renderWork`、`loadedWork`、`inputWork` 分别统计同步呼出返回到 ContextIdle 之间相应优先级已完成的最外层调度操作，既不涵盖所有优先级，也不代表实际合成或输入时延。`first-layout` 记根节点测量、安排次数及布局通知次数；后者不是全窗重排次数。所有诊断均与主计时重叠，不相加。冷热呼出还检查首行和所属滚动视口确实相交，屏外缓存容器不算就绪。
- `measure-capture-to-panel` 走实际排除和取词流程，用内存替身模拟前台复制与还原，计时到不激活的 WPF 面板完成定位；其后另验输出完整、没有复制或贴回。首次建窗另列，预热后默认 100 次，少于 20 次只算冒烟。不含真实系统热键、跨应用和剪贴板竞争。
- 每项追加一条 JSONL，含三程序集指纹、UTC、轮次、环境、渲染档、场景、样本量、单位及判定。测量脚本可能先落盘再报超预算；单项失败不应阻止后续独立采集。趋势按指标、构建类型、环境、渲染档和场景取最近 30 个有效点；判定看最新构建最近 30 次尝试中的最差值。预算超出即失败，超过 10% 另标 `RED`。`SMOKE`、`SKIP`、`INCOMPLETE` 不画成零；退出码 0 达标，1 超标或采集中断，2 无有效输入、格式错误或最新只有冒烟/跳过。图表不能代替 `probe-*` 的功能与完整性检查。
- [夜间工作流](../../.github/workflows/nightly.yml)支持手动触发；含 60 分钟空闲采集，定时运行须显式设置仓库变量 `SHIYU_NIGHTLY_PERF=1`。无交互桌面即停止，不算通过。按运行机配置缓存最近 30 份测量，报告和 JSONL 保留 90 天；缓存丢失后从新样本开始。另以严格模式串行跑 `shortcuts,expressions,update-flow,preview-workbench-local`，不计入性能测量。普通 CI 不驱动桌面。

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
| `defect:quickbar-tiny-main-text` | 主文本回落 12 DIP、小于自己的元信息行（§3.7 P0；快速条并入窄条后按 384 DIP 窄条重测） | 需真机按当前 384 DIP 窄条重标定（16 DIP 为合并前旧读数） |
| `defect:quickbar-invisible-selection` | Enter 目标几乎看不见（§3.7 P0，Aero2 焦点样式；现按窄条行选中态检查） | 需真机按当前 384 DIP 窄条复核 |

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
- 找窗口靠 pid + DIP 宽度（窄条/快速条当前 384，另有面板/预览等 420/560/880/1100）匹配，因为 WPF 窗口类名是每实例随机 GUID；快速条已并入 384 DIP 窄条，460 为退役宽度，切勿再用（150% 缩放下 460×1.25 会与 384×1.5 的 576px 巧合）；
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

# 用当前 PowerShell 运行时的默认网络设置快速对照，3 个请求；腾讯显式指定中文源语言
powershell -NoProfile -ExecutionPolicy Bypass -File tools\probes\probe-free-engines.ps1 -Route SystemProxy -Quick

# 单独诊断腾讯：固定样本 auto → en，8 秒，不重试。只选一条路径，可把 SystemProxy 换成 Direct
powershell -NoProfile -ExecutionPolicy Bypass -File tools\probes\probe-free-engines.ps1 -Route SystemProxy -TencentOnce

# 只取一次必应页面并存下来（HTML 夹具的来源；页面里有一枚真令牌，别原样提交）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\probes\probe-free-engines.ps1 -Route Direct -SessionOnly -SavePage out.html
```

- **两条路径**：`Direct` 禁用代理；`SystemProxy` 由当前 PowerShell 运行时选择代理，不保证经过代理，也不保证与拾语 .NET 10 的默认路径一致。默认 `Both` 分别运行两条路径；`-TencentOnce` 必须显式选一条，不能与 `-Quick` 等其他检查组合，也不替代发布验收。
- **检查项**：`bing:session`（页面能解析出令牌 / IG / 第一个 data-iid，TTL 是毫秒）、`bing:<源>-><目标>`（每种目标语言
  一条，同时校验译文的文字系统，所以"200 OK 但语言不对"不算过）、`tencent:<源>-><目标>`（完整检查和单次诊断译到英文时用 `auto`，
  `-Quick` 用 `zh`）、`info:tencent-auto`（TranSmart 接不接受 `auto`）、`info:tencent-empty`（`text_list` 里的空行是否原位返回）。
  腾讯响应需逐行对应、空行位置不变且没有明确错误；拒绝后不打印任意服务错误文本。语言码表是 `FreeEngineLanguages` 的副本，两边要一起改。
- **输出**：每项一行 `PASS / FAIL / SKIP`，带耗时（毫秒）；末尾汇总并报告发出的请求数。有 FAIL 时退出码为 1。
  **离线**（没有任何可用网络接口）时 SKIP；无失败但有跳过或没有通过项时退出 2，全通过才返回 0。
  网络在、接口连不上则是 FAIL——用户那边也是同样的结果。
- **别刷接口**：默认八语完整检查每条路径至多 17 个请求。`auto` 失败时直接报错，不改用 `zh` 重试。每条路径中同一家引擎的翻译检查累计失败两次就停止该引擎的检查；腾讯明确繁忙、HTTP 429 或 503 时本次运行立即停止其余腾讯请求，包括另一条路径，余项记 SKIP。不要放进循环或定时任务。
- 与上面的视觉探针一样，脚本只含 ASCII：中文测试句在运行时用码位拼出来。
