# 首批交互复核与执行记录

基线 `6fc299d`（0.18.3）及本地工作区；Windows、.NET 9、WPF、Windows PowerShell 5.1。对应 [执行规格](spec.md) 与 [ADR-0016](../../docs/adr/0016-interaction-ownership.md)。记录的是首批实施范围，不是版本发布许可。原方案 8 个领域共 55 项；「编辑与解释」是横跨多个领域的流程，不重复计数。

## 可复查的变化

- **入口 → 搜索 → 取用（05–06、14–17、20、42）**：`BarKeyboard` 区分默认聚焦和主动搜索；`BarKeyHandling`、`LibraryKeys` 处理输入法、菜单、长按和未完成的查询。`interactions` 在隔离库构造同名「今天」组、空组和非收藏条目，核对两个窗口显示的 ID，包含改名、隐藏、删除。另验立即按 ↓、长按 D、草稿阻止删除、撤销后的真实列表。编号只验证按键归属，不向桌面发送粘贴。
- **窄条 → 临时预览 → 工作台（17、21–24）**：`BarPreview` 合计当前和旁置窗口，先判断是否可淘汰再钉。`preview-multipin` 验证先开第九张临时预览，再尝试钉住时八份修改均在。`preview-workbench` 通过实际可见的按钮验证继续编辑、放弃和另存；曾经按钮藏在折叠的父容器中，单看动作列表会误判为可用。
- **图片 → 缩放 → 平移 → 切卡（25–27）**：用 `PointToScreen` 读取图片两角，独立于倍率公式。比较卡片源像素、当前位图像素、屏幕显示占用三种值；屏幕取整允许 2 像素。平移检查比较前后原点，不再把原来就非零当成已拖动。工作台类型检查只验证动作项、切卡和另存，没有启动外部文件或邮件程序。
- **模型 → 停止 → 编辑 → 再解释（09、29–30、34–35、37–39、45）**：`TranslationSession` 和 `PanelWindow` 拒绝过期回调。`panel-templates` 以可控的迟到请求检查半段保留、无重复日志和 Esc 交接；反向输入使用计数式替身，打开编辑器前后比较输入、译文和原目标。`reverse-select` 只查询复制命令可用性。`translation-log` 断言按下时的单选、多选和列表顺序，不模拟向外部应用放下。
- **本地副本 → 分支 → 关闭（24、新增流程）**：`ResultDraftTests` 核对选区、空白范围、内容及已知来源排除；`ResultTrailTests` 核对分支和修改标志。`result-editor` 用内存模型和复制替身验证无配置时可复制、两层解释的请求体、返回、重访、空答、停止后的尾片、取消关闭与窗口计数。托盘退出和更新重启前确认只做代码路径与计数验证，没有实际退出用户实例、运行更新器或测试注销。
- **验证 → 交付（55）**：`test-run-all.ps1` 在临时目录用替身脚本启动 14 个独立子进程，覆盖失败优先、严格跳过、无效名称、损坏输出、缺文件和异常后继续汇总。CI 增加 Debug 编译与汇总器自测；线上 CI 未触发。

## 回归中发现的问题

1. 原窗口测试在删除有草稿的条目时显示 `draftDelete=False`；普通撤销只能还原原文。现在先拒绝该次删除，用户处理草稿后才可删除、撤销。
2. 反向输入出现过一次译文为空的失败，原日志没有记录窗口状态，不能断定原因。另一个独立复现是组合中已经收到最后一次文字变化，提交后没有新变化，`held=True, finished=False`。补齐组字结束时防抖计时器的同步后，提交不再需要额外按键。此处使用 WPF 合成组合事件。
3. 平移过程中鼠标物理位置变化 63×31 像素，而 WPF 报告的窗口局部坐标没有变化。按屏幕两角独立测得原来固定点漂移 178.167 DIP。改用当前物理位置并按目标元素反变换后，同场景复测 0.011 DIP。另有桌面指针暂不可用的轮次，未将这些轮次计入成功。
4. 仅合并窗口宽、高、位置仍有输入延迟超标。对照时，在同一窗口不发送滚轮、仅运行 16 ms 空循环，持续订阅 `CompositionTarget.Rendering` 仍测得输入 P95 74 / 62 ms。订阅会持续驱动 WPF 渲染。现按同一负载独立回放输入与逐帧观察，每轮每图放大 120 格、缩小 40 格；独立采样与实际投递全部计时。逐帧观察轮的输入另列为诊断，**不等价于两种负载同时达标**。调度和帧间隔均保留 50 ms P95、150 ms 最大值标准。产品侧同一帧内合并布局、累计倍率，换卡或关闭时取消排队中的缩放。

## 可复跑的检查

在同一个工作区先构建再启动探针。只用本仓库的 Debug 程序、临时库与合成数据。三组需要鼠标的检查单独运行，留出空闲、可交互桌面；两次运行各自读取退出码和报告，下一次会覆盖临时 `results.txt`。

```powershell
dotnet build src/Shiyu.App/Shiyu.App.csproj -c Debug --no-restore
if ($LASTEXITCODE) { throw "Debug build failed" }
foreach ($names in @(
    'preview-workbench,preview-anchor,preview-zoom-perf',
    'bar-newest,bar-keys2,interactions,library,translation-log,panel-templates,overlay-pin,result-editor,preview-pin,preview-multipin,preview-image,window-resize,stream-jank,reverse-select,bar-dock-start,bar-slide,preview-churn,preview-decode-cost'
)) {
    powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools/probes/run-all.ps1 -SkipCoexistence -Strict -Name $names
    if ($LASTEXITCODE) { throw "Window probes: $LASTEXITCODE" }
}
```

2026-12-12 本地结果：

- Debug 应用、Release 解决方案构建均 0 警告、0 错误。Release `dotnet test --no-build`：Core 2210、Windows 26，均无失败或跳过。硬编码令牌、静默异常、Release 探针检查通过；App、Core、Windows 三个程序集均未检出调试环境变量名。汇总器 14 项均符合预期退出码。两份方案通过 TSX 语法检查，CI 工作流通过本地 YAML 解析。
- 21 组合跑先得到 129 PASS / 16 FAIL / 2 SKIP。失败和跳过全部来自 `preview-anchor`、`preview-zoom-perf`，`SetCursorPos` 返回 false 且错误码为 0；两组在同一 Debug 构建单独重跑 18 PASS / 0 FAIL / 0 SKIP。没有把未定位到鼠标的轮次计入成功，也没有判定操作系统的失败原因。
- 最后按上方两批重新跑了全部所选范围：鼠标组 42 PASS / 0 FAIL / 0 SKIP（70 秒）；其余组 105 PASS / 0 FAIL / 0 SKIP（202 秒）。合计 21 组 147 项，两个严格模式进程均返回 0；不含并存检查或未列出的其他探针。4K 和小图的放大输入 P95 分别为 15、18 ms，逐帧观察时的输入 P95 分别为 51、61 ms，帧间隔 P95 都是 29 ms。窄条滑出帧间隔中位 14.7 ms，最长 31.5 ms。
- 原图 800×500 在 150% 屏实测 800×500；4K 源解码 1339×753 → 3840×2160，1:1 屏幕占用 3840×2161。单独重跑时，4K / 900×300 放大输入 P95 为 16 / 17 ms，帧间隔 P95 为 30 / 25 ms；**持续逐帧观察时的输入 P95 仍为 65 / 53 ms**，此项超出 50 ms，混合负载未验收。另测四格同时滚动只布局一次，倍率 2.441406。
- 模拟流式文章 5040 字符，整段和逐句两种视图输入 P95 为 2 / 6 ms，整段内容与重新排版结果一致，逐句 24 对。这里测客户端响应，不是在线模型耗时。30 次预览切换后句柄增量 0；不能外推到长时常驻。

## 仍需独立验证

- 真实中文输入法、屏幕阅读器、跨应用粘贴目标与用户中途复制、混合 DPI、多屏拖动、真机长图、连续 8 小时常驻和混合负载。单机短时结果不代表这些场景已通过。
- 未用真实历史或联网模型。历史条目传入来源时可重查来源规则；并非每个生成结果都有原始应用标识。服务商首包、首个可读正文、公开推理摘要能力、切换服务商提示和端到端延迟另测。
- 其余任务按规格标记的验证、后续或候选推进。2 万条检索样本、OCR 和清理压力、双语复用用户试验、运行时迁移、安装、升级、备份恢复、签名与发布未在本轮执行。
