# 拾语测试追溯矩阵（test-map）

> 总纲：[`test-plan.md`](test-plan.md)。**每张票合入时改这里**：§2 的格子只写文件名或检查名；§3 的缺口做掉了改状态、不删行；
> §4 预算、§5 人工核心回归、§6 每版指标各追加一行。
> 基线：2026-10-16，`master @ 8eb1b90`（v0.16.1）。

---

## 1. 列的含义

| 列 | 含义 | 格子里写什么 |
|---|---|---|
| L1 | Core 单元测试 `tests/Shiyu.Core.Tests` | `XxxTests` 文件名（省略 `.cs`） |
| L2 | 平台层测试 `tests/Shiyu.Windows.Tests` | 同上 |
| L3 | App 组件测试 `tests/Shiyu.App.Tests` | 同上；普通组件不启动应用，离屏 STA 单列 |
| L4 | 界面探针 `tools/probes/probe-*.ps1` | 脚本名（省略 `probe-`）或检查名前缀 |
| L5 | 场景探针（虚拟机 / 无人在场） | 脚本名 |
| L6 | 外部契约 | 脚本名 / 定时任务 |
| L7 | 安装、升级、更新 | 脚本名 / 流水线步骤 |
| L8 | 性能与可靠性 | 脚本名 / 预算编号 |
| L9 | 人工验收 | [v7 核心回归与兼容矩阵](../manual-test-v7.md)的路径编号；旧版编号仅作追溯 |
| 缺口 | `G-xx`，详见 §3 | 编号 |

---

## 2. 区域 × 层

G-17：现行 L9 入口是 [v7](../manual-test-v7.md)，按 §5 的编号和 X1–X8 执行。[记录工具](../../tools/checks/manual-acceptance.cs)仅核对候选记录；`ManualAcceptanceTests` 和 `test-manual-acceptance.ps1` 检查手册和判断规则，不代签任何一格。

G-02 / G-09 / G-10：2026-12-13 本地按 [Core 覆盖率门禁](test-plan.md#附录-b--配置片段)最新复采 147 个文件，9253/9503 行（97.369%），最低 `PasteDelivery.cs` 31/39（79.487%），无豁免。`ListPreviewTests` 覆盖长文截断、分配量与空白折叠；`LiveHotkeyTests` 和 `RelativeTimeTests` 覆盖回调归属、撤销及跨日边界，`HoverActionTests`、`UpdateStagingTests`、`RelayBackendTests` 增补操作矩阵、暂存清理及响应正文取消。下方各区域原有百分比为历史基线，本轮各文件见[复测记录](../../.scratch/experience-1212/stability.md)。覆盖率不代表真实安装、系统热键或线上服务已验。

### REC · 记录管道

| L1 | L2 | L3 | L4 | L5 | L6 | L7 | L8 | L9 | 缺口 |
|---|---|---|---|---|---|---|---|---|---|
| ClipboardPipelineTests · ContentClassifierTests · TextBoundaryProperties · SubtypeClassifierTests · SubtypeStoreTests · ClipboardHtmlTests · FormattedEntryTests · FileEntryTests · ImageEntryTests · PngSizeTests · RetentionTests · SourceIconTests · BackfillTests · EntryStoreConcurrencyTests · StorageScaleTests | ClipboardMonitorTests · ClipboardReadQueueTests（合成通知、虚拟 700 ms、100 次混合入库） | — | source-icons · bar-sharp · preview-image · recording | capture-restore（主动取词竞争，非被动监听） | — | — | storage-bench | R1–R4 · X1 · X6 | G-04 · G-18 · G-24 |

### PRIV · 隐私、排除、凭据

| L1 | L2 | L3 | L4 | L5 | L6 | L7 | L8 | L9 | 缺口 |
|---|---|---|---|---|---|---|---|---|---|
| ExclusionTests · CaptureGateTests · ClipboardWriteGateTests · LogTests（公开签名无 string）· SecretProtectionTests · StoredKeyGateTests · KeyOriginTests · SavedProvidersTests · BackupTests（剥密 / 加密）· UserDataRemovalTests · UpdateSignatureTests | （DpapiSecretProtector 仅被引用） | — | credentials（`credential-disk` 明文为 False）· tray（`tray-has-no-bar-row` 菜单无剪贴板内容） | — | — | smoke-installer `-DestructiveChecks`（删数据）· scan-release-overrides | — | R2–R4 · R11 · R18 · X3 | G-04（排除标记真剪贴板）· G-16（出网白名单） |

### PLAT · 取词与剪贴板借还

| L1 | L2 | L3 | L4 | L5 | L6 | L7 | L8 | L9 | 缺口 |
|---|---|---|---|---|---|---|---|---|---|
| SelectionCaptureTests · SelectionDebtTests · CaptureRestoreTests · ClipboardRestoreTests · RestoreQueueTests · SelectionDragTests · SelectionBadgeFilterTests · ScopedHoldTests（`FakeCapturePlatform`：被占重试、格式往返、排除标记、序列号） | ClipboardWriterTests（内存写入端口） | — | badge | capture-restore（6 场景：淡出时被占 700 ms、用户自己 Ctrl+C、截图不借、热键连取 8 次、写完就占、全屏置顶蒙版） | — | — | — | R5 · R10 · R14–R16 · X6 | G-04 · G-06 · G-14（取词→面板预算） |

### HOOK · 钩子与热键

| L1 | L2 | L3 | L4 | L5 | L6 | L7 | L8 | L9 | 缺口 |
|---|---|---|---|---|---|---|---|---|---|
| WinVFilterTests · HotkeyPlanTests · LiveHotkeyTests · KeyMapTests · ShortcutDocumentationTests · ManualAcceptanceTests | HotkeyRegistryTests · HotkeyScopeTests · FullScreenOverlayTests | — | tray（左键入口）· shortcuts · expressions · interactions | — | — | — | — | R6 · R17 · X6 | G-01 · G-06 |

### BAR · 窄条

| L1 | L2 | L3 | L4 | L5 | L6 | L7 | L8 | L9 | 缺口 |
|---|---|---|---|---|---|---|---|---|---|
| BarKeyboardTests · BarPlacementTests · BarRefreshPolicyTests · HoverActionTests · KeyMapTests · PreviewPlacementTests · PreviewPolicyTests · PreviewSizingTests · PreviewTeachingTests · CardImageFitTests · EmptyStateTests · HistoryBrowserTests · HistoryFilterTests · HistoryGroupsTests · EntryStoreQueryTests · TagsAndPinningTests · EntryGroupTests · FavoritesNotesUsageTests · DeleteProtectionTests · ContentRampTests · ListPreviewTests | FileTypeIconsTests | BarCardLayoutTests | bar · bar-newest · bar-sharp · bar-pin · quickbar · preview · preview-image · preview-workbench-local · preview-multipin · caret · tooltip · scroll-lane · content-size · source-icons · interactions · recording | — | — | — | measure-cold-summon · measure-hot-summon · storage-bench | R5–R9 · X1 · X2 | G-14 · G-15 · G-20 · G-25（A6、B1–B2、H1–H6） |

### LIB · 管理窗与翻译记录

| L1 | L2 | L3 | L4 | L5 | L6 | L7 | L8 | L9 | 缺口 |
|---|---|---|---|---|---|---|---|---|---|
| LibraryKeyboardTests · TranslationLogTests · TranslationHistoryTests · AgentActionTests · HistoryFilterTests · ResultDraftTests · ResultTrailTests · ExpressionBookTests · VocabularyTests · ExportTests · ListPreviewTests | — | — | library（含 `a11y:library-command-names`）· translation-log（`flow:log-*`）· bar-newest（长文摘要与分配）· editor-flow · result-editor · expressions · vocabulary | — | — | — | — | R9 · R12 · R13 · X4 · X5 | G-25（D4–D17）· G-15 · 双语表达真人隔日找回 |

### PANEL · 翻译面板、词典、流式

| L1 | L2 | L3 | L4 | L5 | L6 | L7 | L8 | L9 | 缺口 |
|---|---|---|---|---|---|---|---|---|---|
| TranslationTests · TranslationSessionThreadingTests · StreamingBackendTests · StreamingTimeoutTests · StreamBoundaryProperties · ModelSpeedTestTests · TextBoundaryProperties · TranslationEchoTests · TranslationUserErrorTests · SentenceAlignTests · DictionaryApiTests · DictionaryWordTests · FallbackDictionaryTests · LanguageGuessTests · LanguageDisplayTests · MarkdownTextTests（88%）· RenderCadenceTests · BadgePlacementTests · TemplatePromptTests · StandardPromptPinTests · PromptTemplateCustomTests · PromptTemplateEditTests · PromptTemplateLibraryTests · TemplateSessionTests · ProviderPresetTests · FreeEngineBackendTests · FreeEngineChunkerTests · FreeEngineErrorTests · FreeEngineLanguagesTests · FreeEngineSettingsTests · BingWebTranslatorTests（fixture 页面）· TransmartTranslatorTests · RelayBackendTests（77%） | — | MarkdownBoxTests · MarkdownStreamTests · ControlLayoutTests | panel（含 `a11y:panel-*`）· panel-templates · markdown · stream-jank（`perf:stream-*`）· badge · translation-log · model-speed | — | free-engines（直连 / 代理） | — | stream-jank 预算（已达标） | R10–R13 · X3 | G-13 · G-25（C2、C6） |

### REV · 反向输入框与回贴

| L1 | L2 | L3 | L4 | L5 | L6 | L7 | L8 | L9 | 缺口 |
|---|---|---|---|---|---|---|---|---|---|
| ReverseInputSessionTests · ReverseInputRunnerTests · ReverseInputPlacementTests · ReverseInputTemplateTests · ReverseDirectionTests · ReversePasteTests · ForegroundReclaimTests · ClipboardRestoreTests · RestoreQueueTests | （WindowsReversePasteClipboard 仅被引用） | — | reverse-select · reverse-enter · markdown（reverse 侧）· translation-log（`flow:log-reverse`） | reverse（真记事本回贴） | — | — | — | R14–R16 · X4 | G-05（提权）· G-05 场景 · 目标应用矩阵（test-plan L5） |

### AGENT · AI 动作与批量翻译

| L1 | L2 | L3 | L4 | L5 | L6 | L7 | L8 | L9 | 缺口 |
|---|---|---|---|---|---|---|---|---|---|
| AgentActionTests · HistoryAiPlanTests · TranslationHistoryTests（批量、异常终态、保存） | — | — | library-ai（AI 子菜单、范围确认、标签与失败重试，内存模型） | — | — | — | — | R13 · X5 | G-25（D13 实际鼠标、键盘与真实服务仍需另验） |

### SET · 设置、引导、主题、字号

`ui-layout` 贯穿 SET、BAR、LIB、PANEL、反向输入和钉住预览：双主题五档的控件几何、命令焦点与设置失败回退。属于 L4 隔离检查，不替代混合 DPI 和讲述人实机验收。

`MonitorLayoutTests` 覆盖负坐标、任务栏、极小工作区、100/150/200% 尺寸与收边冲突。`monitors` 用真实窗口检查 BAR、PANEL、反向输入、徽标与钉住图文预览逐屏往返、尺寸偏好、缩放和贴边重建；`bar-dock-start` 另验真实进程启动。不同缩放或多屏硬件缺失时只记跳过。

`DesignTokenTests` 检查三组自定义系统色的角色与对比度。`accessibility` 将 WPF 实际资源和自动化节点与窗口动效、历史命令及隔离库联测。检查的是应用发出活区通知，不是讲述人收到或念出了通知。真实 Windows 个性化环境与外部读屏仍属实机缺口。

`LibraryStartupTests` 与 `BackupTests` 覆盖受限页数的真实 SQLite 写入、切换失败、暂存隔离与旧备份保全。`LibraryFileIdTests` 使用真实 Windows 文件标识，`location` 在隔离进程内重载设置并操作恢复窗口。`UserDataRemovalTests` 核对待切换与换盘后的删除范围，未调用真实卸载器。外置盘、系统卷配额与故障重启另验。

`SettingsIntegrityTests` 与 `BackupTests` 验证启动和覆盖时先检查文档、缺失字段与空值分开处理、重复字段及错误编码不得静默改写。`location` 在独立进程复测启动阻断，`backup-nonempty` 通过真实确认窗口验证设置被占用、保留、仅重试设置及提交后同步异常。文件选择器及系统弹窗按 X7 另验。

G-11：`UpgradeFixtureTests` 加载[合成历史样本](../../tests/Shiyu.Core.Tests/Fixtures/Upgrades/README.md)。第 1–17 版库均通过启动路径迁移、改写再重开，23 个正式版本各自核对设置。`generate-upgrades.cs -- --check` 独立重建样本，`verify-library.cs` 从本地 Git 对象编译 v0.18.5 并双向验证归档和数据库，后者已加入两份工作流。旧版安装器实测仍属于 G-12 及交付验收。

| L1 | L2 | L3 | L4 | L5 | L6 | L7 | L8 | L9 | 缺口 |
|---|---|---|---|---|---|---|---|---|---|
| AppSettingsTests · SettingsStoreTests · SettingsIntegrityTests · SettingsSchemaTests · SettingsSearchTests · SettingsSupportTests · OnboardingGatingTests · OnboardingPracticeTests · RecordingPauseTests · DataLocationTests · UpgradeFixtureTests · FreeEngineSettingsTests · DesignTokenTests（WCAG 对比度）· MotionTokenTests · ContentRampTests · TextTokenHygieneTests · ZBandTests · ThemeFollowPolicy（仅引用） | HotkeySettingsTests · ClipboardReadQueueTests | SettingsBindingsTests · ExclusionEditTests · HintTests · StartupTests · BuildIsolationTests · ControlLayoutTests | settings · settings-more · practice · recording · location · settings-front · credentials · content-size · scroll-lane · tooltip | — | — | verify-library（0.18.5 Core，非安装器） | — | R4 · R17–R18 · X4 · X6 · X7 | G-25（E7–E12、F1–F7 部分覆盖，真人首用待验） |

### UPD · 更新、安装、卸载

| L1 | L2 | L3 | L4 | L5 | L6 | L7 | L8 | L9 | 缺口 |
|---|---|---|---|---|---|---|---|---|---|
| UpdateFeedTests · UpdateOrchestratorTests · UpdateDownloadSourceTests · UpdateInterruptionTests · UpdateStagingTests · UpdateApplyTests · UpdateSignatureTests · ReleasePackagingDrillTests（需另外提供演练包）· UserDataRemovalTests | InstallRegistrationTests | — | update-flow | — | 更新 feed 形状（发布清单，手动） | smoke-installer（CI 每次推送 + release）· release.yml 公钥复验 · verify-library · verify-handoff（临时 Debug 双进程） | — | R19 · X7–X8 · release-checklist | G-12 · G-23 |

### NET · 外部接口

| L1 | L2 | L3 | L4 | L5 | L6 | L7 | L8 | L9 | 缺口 |
|---|---|---|---|---|---|---|---|---|---|
| BingWebTranslatorTests · TransmartTranslatorTests · FreeEngineBackendTests · FreeEngineStatusTests · ReverseInputRunnerTests · DictionaryApiTests · RelayBackendTests · UpdateFeedTests · ProviderPresetTests（ConnectionProbe）· ModelSpeedTestTests（分片计时与异常终态）· server/test（78，vitest） | — | — | model-speed（模拟 HTTP、冷却到期）· paste-delivery（缺行保护） | — | test-free-response（离线判定）· free-engines（手动网络） | — | — | R10–R11 · R19 · X3 | G-13 · G-21；腾讯真实连通性仍待验 |

### A11Y · 可访问性

| L1 | L2 | L3 | L4 | L5 | L6 | L7 | L8 | L9 | 缺口 |
|---|---|---|---|---|---|---|---|---|---|
| DesignTokenTests（对比度）· TextTokenHygieneTests | — | — | `a11y:panel-button-names` · `a11y:panel-infobar-readable` · `a11y:library-command-names` | — | — | — | — | R20 · X6 | G-15 |

### PERF · 性能与常驻

| L1 | L2 | L3 | L4 | L5 | L6 | L7 | L8 | L9 | 缺口 |
|---|---|---|---|---|---|---|---|---|---|
| StorageScaleTests · RenderCadenceTests · EntryStoreConcurrencyTests | — | — | stream-jank | — | — | — | storage-bench · measure-cold-summon · stream-jank | X1–X2 · X6 | G-14 · G-18 · G-24 |

---

## 3. 缺口清单

> 状态：`open` / `in-progress（票号）` / `done（日期，资产名已挪进 §2）`。优先级与工作量沿用 test-plan 的定义。

| # | 缺口 | 层 | 优先级 | 量 | 状态 |
|---|---|---|---|---|---|
| G-01 | `Shiyu.Windows.Tests` 进 CI 阻断 | L2 | P0 | S | done（2026-10-21，ci.yml「平台层单测」· release.yml「平台层测试」，26 个） |
| G-02 | 覆盖率收集进 CI；`coverlet.runsettings` 剔除生成代码；`coverage-gate.ps1`（总 ≥ 90%，文件 ≥ 60%） | L0 | P0 | S | done（2026-12-13，Windows CI 已配置，19 项脚本回归与本地实测通过，远端待验） |
| G-03 | 探针 nightly 进 CI（含 runner 上 PrintWindow / 字体的 spike；缺字体标 `SKIP(ci-no-font)`） | L4 | P0 | S–M | open |
| G-04 | 剪贴板平台测试：`WindowsClipboardWriter` 格式往返（含排除标记）、`WindowsClipboardMonitor` 被占重试、`WindowsCapturePlatform` 序列号 / owner；场景面加多格式还原 | L2 / L5 | P0 | M | in-progress（E2，2026-12-13：读写端口与管道隔离通过；系统竞争、跨进程归属和多格式往返待验） |
| G-05 | 提权目标：完整性级别判定（L2）+ 管理员记事本回贴与划词场景（L5） | L2 / L5 | P0 | M | in-progress（L2：ProcessIntegrityTests 随 G-01 进 CI，2026-10-21；L5 场景未做，票 30） |
| G-06 | 钩子线程：`LowLevelHookThread` 安装 / 失败 / 卸钩线程 / Dispose；`WinVHook` 锁屏后 Win 键状态（0.15.0 回归） | L2 / L5 | P0 | M | open |
| G-07 | `tests/Shiyu.App.Tests` 建项并覆盖原 8 个非窗口文件的决策；`SettingsBindings.cs` 行覆盖 100% | L3 | P1 | S–M | done（2026-12-13，本地 Debug 111、Release 107；设置绑定 220/220 行，非全 App。已接 CI / 发布配置，远端待验） |
| G-08 | App STA 离屏组件：`MarkdownBox`、`TemplateMenu`、`ItemEditors` / `SettingsCards`、`BarCards` 测量、`InfoBar` | L3 | P1 | M–L | done（2026-12-13，98 项离屏测试；[L3 对应范围](test-plan.md)，远端和实机另验） |
| G-09 | 补最低覆盖：`HoverActions` 40 → 85、`UpdateStaging` 60 → 85、`RelayBackend` 77 → 90、`UpdateOrchestrator`、`OpenAiCompatibleBackend`、`SettingsStore`、`LlmDictionaryApi` | L1 | P1 | S×7 | done（2026-12-13，7 文件均达到本项行覆盖目标；高风险文件 90% 与更新全流程另验） |
| G-10 | 属性测试与模糊：`MarkdownText`、`ClipboardHtml`、`SentenceAlign`、`StreamingSlicer`、`FreeEngineChunker`、`ServerSentEvents`、`ContentClassifier`、`LanguageGuess` | L1 | P1 | M | done（2026-12-13，[固定种子与断言](test-plan.md)，含字节截断、内存模型流到历史/待贴回/测速、32 份 STA 对照；未替代外部契约与真剪贴板） |
| G-11 | 升级黄金 fixture：历史 schema 小库 + 各版本 `settings.json`；迁移后断言；改 schema / 设置字段必加 fixture | L1 / L7 | P1 | M | done（2026-12-13，`UpgradeFixtureTests` 44 项、双向 `verify-library` 14 项，含 0.18.5 写出的两类排除规则；远端执行另核） |
| G-12 | 应用内更新端到端：本地假 GitHub API → 下载 → 三种 .sig → 暂存 → 终替 → 回滚 | L7 | P1 | M | open（[窗口与进程分段验证](../../tools/probes/README.md#更新与回滚g-12)通过；同源码双 Debug，不是从正式旧版托盘发起的完整升级；远端未跑） |
| G-13 | 契约定时任务 `contract.yml`：必应 / 腾讯 8 语、dictionaryapi.dev、GitHub feed 形状、5 家预设可达性；红了自动开 issue | L6 | P1 | S | open |
| G-14 | 性能预算与趋势：热呼出、冷呼出、取词→面板、启动→托盘、1 h 工作集；脚本统一输出 JSON；`trend.ps1` | L8 | P1 | M | in-progress（E1/E3：[本地 JSONL 与近 30 点趋势](../../tools/probes/README.md)、启动交叠、首窗事件、两区首行视口及 Debug 1 h 外部采集已接通；首次建窗和图片缩放超标，正式版实机及远端未验） |
| G-15 | a11y 全窗扫描：全部可交互元素有名、Tab 顺序、焦点环像素、文本缩放 150% | L4 | P1 | M | open |
| G-16 | 出网白名单探针：探针实例经本地代理，断言只访问允许的主机 | L5 | P1 | M | open |
| G-17 | 人工核心回归清单（≈ 20 项）+ 兼容矩阵（OS × DPI × 主题 × IME × 文本缩放）；v3 / v4 退役 | L9 | P1 | S | done（2026-12-13，[手册及记录工具](../manual-test-v7.md)已建立，旧版留档；不代表实机、季度或候选通过） |
| G-18 | 24 h soak：合成复制器 + 内存 / 句柄 / GDI 趋势 + 日志零 error | L8 | P1 | M | open（[进程内三类复制与回放校验](../../tools/probes/README.md#24-小时本地轮换与离线核对g-18)已接入，实际 24 h 与系统剪贴板待验） |
| G-19 | Stryker.NET 对 Core 高风险模块做一次变异测试评估，结果写进本表 §6 | L1 | P2 | S–M | open |
| G-20 | 六个稳定面的黄金截图 + 感知差分（遮罩时间戳），基线存本机 `%LOCALAPPDATA%` | L4 | P2 | M | open |
| G-21 | 服务端与 `RelayBackend` 共用契约 fixture（成功 + 各错误码 JSON） | L1 / server | P2 | S | open |
| G-22 | README 快捷键表、托盘菜单、键位速查与 `KeyMap` 的一致性测试 | L0 / L4 | P2 | S | done（2026-12-13，中英文三张表、注册替身、五个区域及两种宽度 [本地复测](../../.scratch/experience-1212/stability.md)；系统热键、实机及远端另验） |
| G-23 | 升级矩阵（发版流水线）：zip 接管、旧安装包→新、卸载保留重装、卸载删数据 | L7 | P2 | M | open |
| G-24 | 混沌：库文件被占 / 只读 / 损坏、图片目录被删、磁盘满；不崩、有日志、有一次提示、恢复后继续 | L8 | P2 | M | open |
| G-25 | 视觉矩阵改写为断言探针并入 `run-all`：`visual-matrix.ps1` 里只拍图不断言的场景（A6、B1–B2、C2、C6、D4–D17、E7–E12、F1–F7、G、H、I）；`visual-matrix.ps1` 保留为人看图工具并入 nightly artifact | L4 | P2 | 按场景 S | open |

---

## 4. 性能预算

| 指标 | 预算 | 现状（日期） | 脚本 | 首次达标 |
|---|---|---|---|---|
| 热呼出：窄条隐藏后再呼出 → 可操作 | P95 ≤ 150 ms | [2026-12-13 Debug 复测](../../.scratch/experience-1212/stability.md)：2 万条，默认渲染轻量开 / 关各 100 次，P95 88.981 / 93.407 ms；桌面与 Release 待验 | measure-hot-summon（`-LocalFocus` 只测 WPF） | — |
| 冷呼出：轻量模式释放后再开 | P95 ≤ 600 ms | 2026-12-13 Debug：默认 / 软件各 20 次，134.390 / 100.604 ms，已核实卡片和历史分页均释放，非进程重启 | measure-cold-summon | — |
| 首次建窗：进程启动 / 首次呼出 → 可操作 | P95 各 ≤ 600 ms | 同批默认档 1364.842 / 771.977 ms，软件档 1229.682 / 639.953 ms，**均超预算**。进入 `OnSourceInitialized` 前中位数分别为 201.801 / 81.889 ms | measure-cold-summon | — |
| 划词热键 → 面板可见（假后端） | P95 ≤ 400 ms | Debug 内存取词 100 次 44.084 ms，首次 431.698 ms 另计；系统热键与跨应用未测 | measure-capture-to-panel（G-14） | — |
| 启动 → 托盘就绪（冷） | ≤ 1.5 s | Debug 默认 / 软件各 20 次注册成功最慢 523.364 / 508.585 ms，不代表托盘图标已绘制 | measure-cold-summon（G-14） | — |
| 流式：输入等待 max / p95 | ≤ 150 / ≤ 50 ms | 2026-12-13 G-10 Debug 三轮最差：整段 79.277 / 2.041，逐句 49.828 / 1.689 ms | probe-stream-jank | 2026-10-15 |
| 流式：最长 UI 操作 | ≤ 100 ms | 同批整段 58.827、逐句 61.768 ms | probe-stream-jank | 2026-10-15 |
| 预览滚轮：输入等待 max / P95 | ≤ 150 / ≤ 50 ms | [2026-12-13 Debug 同构建各 3 轮](../../.scratch/experience-1212/stability.md)：默认档 55/57，滚轮最差 67.966 / **58.567 ms**；软件档 53/57，117.773 / **53.628 ms**。持续帧回调下均超 P95 预算。逐格诊断另计 | probe-preview-zoom-perf -LocalInput，软件档另加 -Software | — |
| 10 万条：启动首页 / 搜索 / 入库 / v11 升级 | 票 12 承诺值 | 见 `.scratch/shiyu-v3/issues/12` | storage-bench | 2026-10-02 |
| 工作集：空闲 1 h | ≤ 120 MiB | 2026-12-13 外部采样 121/121，前一批 Debug 83.94 MiB；另一份较早 Debug 8 h 961/961，末次 77 MiB。[两组范围](../../.scratch/experience-1212/stability.md)均不替代正式版 | measure-memory / probe-soak -Idle | — |
| 24 h soak：工作集增长 / 日志 error | ≤ 20% / 0 | 仅 1 h：360 条按序写入、零错误，工作集 77.08 → 95.68 MiB（+24.13%），第 10 分钟为 95.50 MiB。全天未验，系统剪贴板和唤醒另测 | probe-soak -LocalCopies（G-18；仅内存监视器） | — |

---

## 5. 人工核心回归清单（索引）

> 正文见 [v7 核心回归](../manual-test-v7.md#核心回归)（G-17）；这里只记编号与最近一次全勾的版本。组合键按新安装默认值列出，升级或改键后另核对实际注册状态。2026-12-13 建档时本轮无正式候选证据，实机 0/20，季度 0/72，未验。

| 编号段 | 内容 | 最近全勾 |
|---|---|---|
| R1–R4 | 记：三种格式入历史；密码管理器不记；排除规则；托盘与暂停记录 | — |
| R5–R9 | 取：Win+Alt+V 呼出后贴回；1–9、0 直贴；Space 预览；钉住贴回原窗；管理窗搜索与撤销删除 | — |
| R10–R13 | 懂：Win+Alt+Z 免费引擎划词；自备密钥划词；单词词典卡与朗读；逐句对照 | — |
| R14–R16 | 说：Win+Alt+Q 中→英贴回专用接收窗；提示词优化两段式；提权窗口提示 | — |
| R17–R20 | 壳：设置即改即生效；备份导出导入；检查更新；深色主题一轮 + 讲述人读窄条 | — |

---

## 6. 每版指标

| 版本 | 日期 | Core 用例 / 秒 | Core 行覆盖（剔除生成） | 平台 / App 用例 | 探针 PASS / FAIL / SKIP / 秒 | 契约最近绿 | 预算达标 | 人工核心回归 | 已知问题最大挂龄 | 备注 |
|---|---|---|---|---|---|---|---|---|---|---|
| 0.16.1 | 2026-10-16 | 1963 / 7 | ≈ 94%（原始 88.5%） | 18 / 0 | 135 / 0 / 1 / 206 | 无定时 | 1 / 8 已测 | 无清单 | 7 版 | 基线 |
| 0.17.5+ | 2026-10-21 | 2111 / 8 | 未测 | 26 / 0 | 未跑（10-20 票 26 记 162 / 0 / 1） | 无定时 | 1 / 8 达标（热、冷呼出与工作集超预算） | 无清单 | — | 接手基线（本机 .NET SDK 9.0.319）：全量 Core 原有 1 个偶发红（设置保存，cd0e769 已修），连跑 5 遍全绿 |
