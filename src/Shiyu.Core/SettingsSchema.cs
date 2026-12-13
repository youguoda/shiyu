namespace Shiyu.Core;

public enum SettingsControl
{
    /// <summary>Exclusive choice shown as one row of joined buttons.</summary>
    Segmented,

    Toggle,
    Number,
    Text,

    /// <summary>A secret: never echoed back, blank means keep the stored one.</summary>
    Password,

    /// <summary>A hotkey combination, written like Ctrl+Shift+Z.</summary>
    Hotkey,

    /// <summary>An ordered list of named actions, comma separated.</summary>
    Actions,

    /// <summary>Free-form text across lines.</summary>
    Multiline,

    /// <summary>A folder path, with a browse affordance.</summary>
    Directory,

    /// <summary>Shown, not edited.</summary>
    ReadOnly,

    /// <summary>A row the window builds itself (e.g. the backup buttons).</summary>
    Custom,

    /// <summary>A dropdown: exactly one of <see cref="SettingsItem.ChoiceList"/>, picked not typed.</summary>
    Choice,

    /// <summary>A read-only reference card that jumps to the item's real home (§5.1 引用卡).</summary>
    Link,
}

/// <summary>
/// One setting as data: what it is, how it is edited, where its words live.
/// The interface renders the tree and nothing else — adding a setting adds a
/// leaf here plus a value binding, and the renderer never learns about it.
/// </summary>
/// <param name="Unit">数值项的单位后缀（天、毫秒、行、px、条），数值必带单位（U-14）。</param>
/// <param name="Icon">Fluent 字形码位（如 "E713"），设置卡左缘 20 DIP 图标。</param>
/// <param name="FullBleed">编辑器占满卡的整行（标签与说明在上方）——给天生高瘦的编辑器（三层排除、动作清单）用。</param>
public sealed record SettingsItem(
    string Id,
    string Label,
    SettingsControl Control,
    string? Hint = null,
    double Min = 0,
    double Max = 0,
    string[]? Choices = null,
    string? Parent = null,
    string[]? Keywords = null,
    string? Unit = null,
    string? Icon = null,
    bool FullBleed = false,
    bool More = false)
{
    public string[] ChoiceList => Choices ?? [];
    public string[] KeywordList => Keywords ?? [];

    public bool TryReadNumber(string text, out int value) =>
        int.TryParse(text, out value) && Control == SettingsControl.Number && value >= Min && value <= Max;
}

public sealed record SettingsSection(string Id, string Title, params SettingsItem[] Items);

/// <param name="Icon">导航字形码位；关于页固定在导航底部（§5.1）。</param>
/// <param name="Description">页标题下的一句话（§6.3 内容层级第二行），可空。</param>
public sealed record SettingsPage(
    string Id,
    string Title,
    string Icon = "",
    string? Description = null,
    params SettingsSection[] Sections);

public static class SettingsSchema
{
    /// <summary>
    /// The whole settings surface, organised by what the user came to do —
    /// the five pages of §5.1 plus About pinned at the bottom of the
    /// navigation. Page names are directions ("翻译"), never module names
    /// ("服务"); an action list belongs to the bar, not to a page of its own.
    ///
    /// Every id that existed before the five-page redesign still exists with
    /// the same meaning — pages moved around their items, items never
    /// renamed underneath the settings file, the search keywords, or the
    /// deep links. 例外只有随常驻窄条一起退役的三项（用户需求 2026-10-10）：
    /// hotkey.bar、bar.at-cursor、look.bar-topmost 并进了 bar.pinned——功能
    /// 本身没了，不是改名，没有深链指着它们。
    /// </summary>
    public static readonly IReadOnlyList<SettingsPage> Tree =
    [
        new SettingsPage("general", "常规", "E713", "启动、外观，以及数据放在哪。",
            new SettingsSection("general.startup", "启动",
                new SettingsItem(
                    "store.start-with-windows", "开机自启", SettingsControl.Toggle,
                    Hint: "登录 Windows 后自动在后台运行。",
                    Keywords: ["开机", "自启", "启动", "开机自动"],
                    Icon: "E7E8")),
            new SettingsSection("general.appearance", "外观",
                new SettingsItem(
                    "theme", "主题", SettingsControl.Segmented,
                    Choices: ["跟随系统", "浅色", "深色"],
                    Hint: "界面配色跟随 Windows，或固定一档。",
                    Keywords: ["主题", "深色", "浅色", "夜间", "夜间模式", "变暗"],
                    Icon: "E790"),
                new SettingsItem(
                    "look.content-size", "内容字号", SettingsControl.Segmented,

                    // 顺序钉在 ContentFontSize 的声明顺序上：分段存下标、设置存枚举（ContentRampTests）。
                    Choices: ["较小", "小", "标准", "大", "特大"],
                    Hint: "被阅读的文字有多大：窄条卡片、预览、翻译面板的译文与反向输入框跟着变；按钮、菜单与设置项保持原样。",
                    Keywords: ["字号", "字体", "文字", "大小", "放大", "缩小", "看不清", "阅读", "字太小", "字太大", "调大字体"],
                    Icon: "E8D2",
                    FullBleed: true),

                // 用户需求 2026-10-14：来源图标可以关。关掉后那一格收起；开着而某个应用取不到图标时，
                // 那一格留空——不再拿拾语的标志顶上（用户选定「什么都不放」）。
                new SettingsItem(
                    "look.source-icons", "来源图标", SettingsControl.Toggle,
                    Hint: "窄条卡片和历史列表里，用图标标出内容是从哪个应用复制来的。关掉后不显示；取不到图标的应用，那一格空着。历史窗口的说明行仍会写出来源应用的名字。",
                    Keywords: ["图标", "来源", "应用", "程序", "隐藏", "显示", "卡片", "窄条", "历史", "管理窗", "复制来源"],
                    Icon: "E71D",
                    More: true)),
            new SettingsSection("general.performance", "性能",
                new SettingsItem(
                    "look.lightweight", "轻量模式", SettingsControl.Toggle,
                    Hint: "窄条隐藏后释放界面资源、压缩常驻内存；期间复制的内容照常记录。",
                    Keywords: ["内存", "占用", "轻量", "后台", "常驻"],
                    Icon: "E713"),

                // 两类人：在意常驻内存、用远程桌面或显卡驱动不稳的人关掉；要动画最顺的人开着。
                new SettingsItem(
                    "look.hardware-acceleration", "硬件加速", SettingsControl.Toggle,
                    Hint: "用显卡绘制界面。关掉改用 CPU 绘制：常驻内存与系统句柄明显减少，显卡驱动越重越明显；动画与长译文出字改由 CPU 承担。远程桌面、显卡驱动不稳或在意内存时可以关。重启拾语后生效。",
                    Keywords: ["硬件加速", "显卡", "GPU", "渲染", "软件渲染", "绘制", "内存", "占用", "句柄", "远程桌面", "卡顿"],
                    Icon: "E7F4",
                    More: true)),
            new SettingsSection("general.data", "数据",
                new SettingsItem(
                    "store.directory", "数据位置", SettingsControl.Directory,
                    Hint: "选择空文件夹或已有的拾语历史库。留空用默认位置。重启后切换，不会自动搬移数据。",
                    Keywords: ["位置", "目录", "数据", "移动", "迁移", "换盘", "历史存在哪", "保存在哪里", "换个盘", "移动数据库"],
                    Icon: "E8B7",
                    FullBleed: true),
                new SettingsItem(
                    "store.usage", "磁盘占用", SettingsControl.Custom,
                    Hint: "当前使用的数据库和原图占用，可直接打开当前文件夹。",
                    Keywords: ["占用", "磁盘", "大小", "空间", "多少"],
                    Icon: "E7C3"),
                new SettingsItem(
                    "store.backup", "备份", SettingsControl.Custom,
                    Hint: "导出全部历史（含图片识别文字）、保留的原图和设置。可加密，导入可合并或覆盖。",
                    Keywords: ["备份", "导出", "导入", "加密"],
                    Icon: "E74E"),

                // 评审 2026-10-16 F-20：历史越久越值钱，手动备份总有忘的时候。
                new SettingsItem(
                    "store.auto-backup", "定期备份", SettingsControl.Toggle,
                    Hint: "每周把历史（含图片识别文字）、保留的原图和设置备份到指定文件夹，保留最近几份。失败时记日志并提示一次。",
                    Keywords: ["备份", "定期", "自动", "每周", "加密", "文件夹", "网盘", "丢失"],
                    Icon: "E777"),
                new SettingsItem(
                    "store.auto-backup-target", "备份到", SettingsControl.Custom,
                    Parent: "store.auto-backup",
                    Hint: "选一个文件夹（可以是同步盘里的）；可设口令加密。口令只存在本机，换电脑后恢复备份要用它。",
                    Keywords: ["文件夹", "位置", "口令", "密码", "加密", "立即备份"],
                    Icon: "E8B7"),
                new SettingsItem(
                    "store.auto-backup-keep", "保留份数", SettingsControl.Number,
                    Min: 1, Max: AutoBackupSchedule.MaxKeep,
                    Parent: "store.auto-backup",
                    Hint: "文件夹里只留最近这么多份自动备份，更早的删掉；手动导出的备份不受影响。",
                    Keywords: ["保留", "份数", "几份", "旧备份", "删除"],
                    Unit: "份",
                    Icon: "E81C"))),

        new SettingsPage("bar", "快速粘贴", "E77F", "按快速粘贴键在光标旁呼出的那条取用面板（窄条）：去留、密度与悬停动作。",
            new SettingsSection("bar.behaviour", "呼出与钉住",
                new SettingsItem(
                    "bar.pinned", "常驻钉住", SettingsControl.Toggle,
                    Hint: "窄条由快速粘贴在输入光标旁呼出。关闭时选一条贴完就收起，点别处也收起；开启后贴完、点别处都不收，留在原地并保持在其他窗口之上，按 Esc 收起。窄条右上角的图钉随时切换。",
                    Keywords: ["钉住", "常驻", "图钉", "置顶", "最前", "保持在最前", "窄条不消失", "一直显示", "收起", "遮挡", "浮在最上层", "固定窄条"],
                    Icon: "E718"),
                new SettingsItem(
                    "bar.edge-dock", "贴边隐藏", SettingsControl.Toggle,
                    Parent: "bar.pinned",
                    Hint: "常驻钉住的窄条缩进屏幕顶缘，只露一条细边；鼠标靠近顶缘时展开。看全屏视频/游戏时不展开。开启后把窄条拖到屏幕顶端松手即收起；拖到别处的窄条照常显示，拖回顶端再收起。需要窄条常在、又不想常占屏幕时开。",
                    Keywords: ["贴边", "隐藏", "自动隐藏", "顶", "顶部", "边缘", "吸附", "展开", "细条", "常驻", "拖到顶部", "缩到屏幕顶部"],
                    Icon: "E718")),
            new SettingsSection("bar.density", "密度",
                new SettingsItem(
                    "bar.text-lines", "文本行数", SettingsControl.Number, Min: 1, Max: 20,
                    Hint: "窄条里每张文本卡最多显示的行数。",
                    Keywords: ["行数", "密度", "文本"],
                    Unit: "行",
                    Icon: "E8D2",
                    More: true),
                new SettingsItem(
                    "bar.image-height", "图片高度", SettingsControl.Number, Min: 40, Max: 400,
                    Hint: "窄条里图片卡的显示高度。",
                    Keywords: ["图片", "高度", "密度"],
                    Unit: "px",
                    Icon: "E8B9",
                    More: true),
                new SettingsItem(
                    "bar.file-count", "文件条数", SettingsControl.Number, Min: 1, Max: 10,
                    Hint: "文件卡里最多列出的文件行数。",
                    Keywords: ["文件", "条数", "密度"],
                    Unit: "条",
                    Icon: "E8B7",
                    More: true),
                new SettingsItem(
                    "look.preview-on-hover", "悬停自动预览", SettingsControl.Toggle,
                    Hint: "鼠标在卡片上停一会儿就弹出完整预览；关闭后只在按住空格时预览。",
                    Keywords: ["预览", "悬停", "自动", "鼠标", "空格", "完整"],
                    Icon: "E7B3"),
                new SettingsItem(
                    "look.preview-hover", "悬停预览延迟", SettingsControl.Number, Min: 100, Max: 2000,
                    Hint: "鼠标在卡片上停留多少毫秒后弹出完整预览。",
                    Parent: "look.preview-on-hover",
                    Keywords: ["预览", "悬停", "停留", "完整", "延迟"],
                    Unit: "毫秒",
                    Icon: "E823",
                    More: true),
                new SettingsItem(
                    "bar.card-tooltips", "悬停教学提示", SettingsControl.Toggle,
                    Hint: "预览面板底部的一行操作提示：双击、Enter 粘贴，拖出到哪里；关闭后预览不再显示这一行。",
                    Keywords: ["提示", "悬停", "教学", "拖放", "拖出", "预览", "双击"],
                    Icon: "E823",
                    More: true)),
            new SettingsSection("bar.actions", "悬停动作",
                new SettingsItem(
                    "bar.actions", "动作清单", SettingsControl.Actions,
                    Hint: "悬停卡片时托盘里出现的动作与顺序；关闭的动作不再出现。上下拖动调整顺序。",
                    Keywords: ["悬停", "托盘", "按钮", "复制", "粘贴", "删除", "动作", "顺序"],
                    Icon: "E8C8",
                    FullBleed: true),
                new SettingsItem(
                    "action.sound", "完成提示音", SettingsControl.Toggle,
                    Hint: "动作完成后播放一声提示；默认只显示对勾。",
                    Keywords: ["声音", "提示音", "反馈", "音效", "关闭提示音", "关掉声音", "静音"],
                    Icon: "E767",
                    More: true))),

        new SettingsPage("privacy", "记录与隐私", "E72E", "什么被记录、什么绝不记录、留多久。",
            new SettingsSection("privacy.record", "记录什么",
                new SettingsItem(
                    "record.text", "记录文本", SettingsControl.ReadOnly,
                    Hint: "默认保存在本机。右键托盘图标可暂停新增记录，排除规则始终生效。",
                    Keywords: ["文本", "记录", "暂停记录", "恢复记录", "暂停剪贴板", "不再记录"],
                    Icon: "E8D2"),
                new SettingsItem(
                    "record.images", "记录图片", SettingsControl.Toggle,
                    Hint: "复制图片内容时是否入库。",
                    Keywords: ["图片", "截图", "记录", "不记录截图", "不保存图片", "不记录图片"],
                    Icon: "E8B9"),
                new SettingsItem(
                    "record.files", "记录文件", SettingsControl.Toggle,
                    Hint: "复制文件时是否入库（文件列表与图片文件预览）。",
                    Keywords: ["文件", "记录", "不记录文件", "不保存文件"],
                    Icon: "E8B7")),
            new SettingsSection("privacy.exclusions", "排除",
                new SettingsItem(
                    "exclusions", "排除规则", SettingsControl.Custom,
                    Hint: "内置清单始终生效。可添加应用或内容正则，用样例试算当前规则。",
                    Keywords: ["排除", "隐私", "密码", "不记录", "敏感", "正则", "密码管理器", "试算", "检查样例", "测试规则", "排除某个应用", "忽略应用", "不记录密码"],
                    Icon: "E72E",
                    FullBleed: true)),
            new SettingsSection("privacy.retention", "保留与保护",
                new SettingsItem(
                    "store.history-retention", "历史保留", SettingsControl.Segmented,
                    Hint: "早于这个时间的剪贴板历史整条自动删除（文字、文件、图片都算）；受删除保护的不删。选「永不」则一直保留。",
                    Choices: ["7 天", "30 天", "90 天", "永不"],
                    Keywords: ["保留", "清理", "历史", "文本", "文字", "多久删", "过期", "自动删除", "隐私", "周期"],
                    Icon: "E823"),
                new SettingsItem(
                    "store.retention-days", "图片保留", SettingsControl.Number, Min: 1, Max: 36500,
                    Hint: "天后清理原图，缩略图留着；整条什么时候删看「历史保留」。",
                    Keywords: ["保留", "清理", "图片", "原图", "多久删", "过期", "几天", "占用"],
                    Unit: "天",
                    Icon: "E823",
                    More: true),
                new SettingsItem(
                    "store.protect", "删除保护", SettingsControl.Toggle,
                    Hint: "受收藏/置顶保护的条目不参与自动清理与批量删除，也不显示删除入口；取消标记即可删除。",
                    Keywords: ["保护", "收藏", "置顶", "删除", "误删", "防手滑"],
                    Icon: "E73E"),
                new SettingsItem(
                    "store.protect-favorites", "保护收藏", SettingsControl.Toggle,
                    Parent: "store.protect",
                    Keywords: ["保护", "收藏", "星标"],
                    Icon: "E734"),
                new SettingsItem(
                    "store.protect-pinned", "保护置顶", SettingsControl.Toggle,
                    Parent: "store.protect",
                    Keywords: ["保护", "置顶", "钉住"],
                    Icon: "E718"))),

        new SettingsPage("translate", "翻译", "E774",
            "翻译和 AI 操作会把指定内容发给所选服务。不会自动上传整个剪贴板历史。",
            new SettingsSection("translate.languages", "语言",
                new SettingsItem(
                    "service.target-language", "译文语言", SettingsControl.Choice,
                    Hint: "翻译结果使用的语言。",
                    Choices: ["中文", "英语", "日语", "韩语", "俄语", "法语", "德语", "西班牙语"],
                    Keywords: ["语言", "翻译", "目标", "译文"],
                    Icon: "E8C1"),
                new SettingsItem(
                    "service.source-language", "源语言", SettingsControl.Choice,
                    Hint: "「自动检测」适合大多数情况。",
                    Choices: ["自动检测", "中文", "英语", "日语", "韩语", "俄语", "法语", "德语", "西班牙语"],
                    Keywords: ["语言", "源", "自动"],
                    Icon: "E774")),
            new SettingsSection("translate.backend", "翻译方式",
                new SettingsItem(
                    "service.backend-kind", "翻译方式", SettingsControl.Segmented,

                    // 两段：免费引擎、自备密钥（评审 2026-10-16 F-05：公共通道不再显示）。分段下标与
                    // 枚举经 TranslationBackendChoices 对上，不再靠声明顺序。
                    Choices: [.. TranslationBackendChoices.Labels],

                    // 披露写在这里（ADR-0013）：文本发给谁、没有账号、不是正式 API、历史不出机器；
                    // 以及升级路径——更好的质量与 AI 动作要自备密钥。
                    Hint: "免费引擎：被翻译的文本发给微软必应翻译的网页接口，不可用时改发腾讯交互翻译，无需账号。这是网页接口而非正式 API，可能随时变更或限流。自备密钥：使用你自己的 OpenAI 兼容接口与凭据，被翻译的文本直接发给你选的服务商；更好的质量与 AI 动作需要自备密钥。剪贴板历史本身不出机器。",
                    Keywords: ["免费", "免费引擎", "翻译", "后端", "密钥", "零配置", "隐私", "自备", "必应", "bing", "微软", "腾讯", "无需账号", "网页接口"],
                    Icon: "E72E"),

                // 评审 2026-10-16 F-14：免费引擎坏了只能等发版，至少让人看得到它刚才怎样。只在选着免费引擎时露面
                // （其余子项只在自备密钥时露面，见设置窗的 SegmentedParentOn）。
                new SettingsItem(
                    "service.free-status", "免费引擎状态", SettingsControl.Custom,
                    Parent: "service.backend-kind",
                    Hint: "显示本次启动以来的成功和失败时间、所用引擎及下次可重试时间。到时只更新状态，不自动重发。这里不记录原文和译文。",
                    Keywords: ["状态", "引擎", "免费引擎", "微软", "必应", "腾讯", "失败", "成功", "不可用", "坏了", "没反应",
                        "腾讯超时", "免费翻译失败", "译文不完整", "限流", "繁忙", "冷却", "暂停请求"],
                    Icon: "E9D9"),
                new SettingsItem(
                    "service.preset", "服务商预设", SettingsControl.Custom,
                    Parent: "service.backend-kind",
                    Hint: "选中即填好服务地址与模型；手改地址或模型则视为自定义。「测试连接」检查配置，「流式测速」确认后发送一次固定样例。",
                    Keywords: ["预设", "服务商", "百炼", "阿里云", "deepseek", "智谱", "glm", "硅基流动", "kimi", "测试连接", "申请密钥", "自定义", "流式测速", "模型测速", "首包", "首字", "翻译慢", "翻译很慢", "出字慢", "响应时间"],
                    Icon: "E713"),
                new SettingsItem(
                    "service.base-url", "服务地址", SettingsControl.Text,
                    Parent: "service.backend-kind",
                    Hint: "自备密钥时使用：OpenAI 兼容接口地址。",
                    Keywords: ["接口", "地址", "服务", "后端"],
                    Icon: "E8C1"),
                new SettingsItem(
                    "service.model", "模型", SettingsControl.Text,
                    Parent: "service.backend-kind",
                    Hint: "自备密钥时使用。",
                    Keywords: ["模型", "服务", "换模型", "切换模型"],
                    Icon: "E8D2"),
                new SettingsItem(
                    "service.api-key", "凭据", SettingsControl.Password,
                    Parent: "service.backend-kind",
                    Hint: "自备密钥时使用。每家服务商各存一份，打码显示，点「显示」才看得到完整的密钥。填入后点「保存凭据」。",
                    Keywords: ["凭据", "密钥", "api", "key", "显示", "复制", "更换"],
                    Icon: "E72E"),

                // 用户需求 2026-10-10：配过的服务商一目了然，点一下就切过去，不用重填。
                new SettingsItem(
                    "service.saved-providers", "已保存的服务商", SettingsControl.Custom,
                    Parent: "service.backend-kind",
                    Hint: "保存过凭据的服务商都在这里。点「切换」就用它的地址、模型和凭据；不再需要的可以删除。",
                    Keywords: ["服务商", "切换", "已保存", "凭据", "密钥", "多个", "删除"],
                    Icon: "E8FD",
                    FullBleed: true)),
            new SettingsSection("translate.templates", "提示词模板",
                new SettingsItem(
                    "translate.templates", "提示词模板", SettingsControl.Custom,
                    Hint: "决定面板与反向输入框怎样处理当下这段文字：标准、口语、正式是翻译，换个语气；提示词优化把随手写的需求整理成给 AI 编程助手的提示词。「面板默认」管面板启动时用哪个，「输入框默认」管反向输入框。只对自备密钥的大模型生效。",
                    Keywords: ["提示词", "prompt", "模板", "口语", "正式", "优化", "vibe coding", "润色", "风格", "语气", "人设", "反向输入", "输入框默认"],
                    Icon: "E70F",
                    FullBleed: true)),
            new SettingsSection("translate.results", "译文",
                new SettingsItem(
                    "translate.auto-copy", "自动复制译文", SettingsControl.Toggle,
                    Hint: "翻译完成后，译文自动复制到剪贴板并存入历史，在窄条里就能找到。反向输入框贴回后，译文也留在剪贴板上，不再还原成原来的内容。提示词优化的结果不在此列。",
                    Keywords: ["译文", "复制", "自动", "剪贴板", "历史", "窄条", "保存", "存入", "反向输入", "不自动复制", "关闭自动复制", "保留原剪贴板"],
                    Icon: "E8C8")),

            // 用户需求 2026-10-09：翻译记录与剪贴板历史分开存、分开清。周期与清空不挂在开关下面——
            // 关掉保存后，已有的记录仍要能按周期清、能一键清。
            new SettingsSection("translate.log", "翻译记录",
                new SettingsItem(
                    "translate.log", "保存翻译记录", SettingsControl.Toggle,
                    Hint: "翻译框与反向输入框的每一次翻译都记下原文、译文、时间、来自哪个框和所用模板，在历史窗口的「翻译记录」页查找、复制、删除。只存在本机，与剪贴板历史分开，不进窄条。",
                    Keywords: ["翻译记录", "翻译历史", "历史", "记录", "保存", "原文", "译文", "反向输入", "翻译框", "找回"],
                    Icon: "E81C"),
                new SettingsItem(
                    "translate.log-retention", "自动清空", SettingsControl.Segmented,
                    Hint: "早于这个时间的普通翻译记录自动删除；生词保留。选「永不」则一直保留。",
                    Choices: ["7 天", "30 天", "90 天", "永不"],
                    Keywords: ["清空", "周期", "保留", "过期", "自动删除", "翻译记录", "翻译历史"],
                    Icon: "E823"),
                new SettingsItem(
                    "translate.log-clear", "立即清空", SettingsControl.Custom,
                    Hint: "清空普通翻译记录，保留生词本和剪贴板历史。",
                    Keywords: ["清空", "删除", "翻译记录", "立即", "一键", "清空翻译记录", "删除翻译记录"],
                    Icon: "E74D")),
            // 用户需求 2026-10-13：徽标先有总开关，默认关——关着时复制、拖选都不弹「译」。拖选那条
            // 折成它的子项（子行只显示标签），鼠标钩子的开销于是写进总开关的说明里。
            new SettingsSection("translate.trigger", "翻译徽标",
                new SettingsItem(
                    "translate.badge", "翻译徽标", SettingsControl.Toggle,
                    Hint: "复制外语后，光标旁浮现「译」徽标，点击才翻译。默认关闭，关着时什么都不弹，翻译照样能用快捷键。打开后还能选「拖选文字后也弹出」，它要常驻全局鼠标监听，每一次鼠标事件都会多绕一段拾语。",
                    Keywords: ["徽标", "译", "翻译按钮", "按钮", "小窗", "弹出", "弹窗", "复制", "外语", "打扰", "开关"],
                    Icon: "F2B7"),
                new SettingsItem(
                    "hotkeys.selection-badge", "拖选文字后也弹出", SettingsControl.Toggle,
                    Parent: "translate.badge",
                    Hint: "在任意应用里拖选文字后，光标旁浮现「译」徽标，点击才翻译，无需记快捷键。需要常驻全局鼠标监听（低级鼠标钩子，每一次鼠标事件都会多绕一段拾语），默认关闭；关闭即刻摘钩，拾语退出时钩子自动还给系统。与「划词翻译」热键并存，互不影响。",
                    Keywords: ["划词", "拖选", "选中", "徽标", "翻译", "鼠标", "钩子", "监听", "开销"],
                    Icon: "E721"),
                new SettingsItem(
                    "translate.hotkey-ref", "划词翻译快捷键", SettingsControl.Link,
                    Hint: "与拖选徽标是同一件事的两种触发方式；按键在「快捷键」页修改。",
                    Keywords: ["划词", "快捷键", "引用"],
                    Icon: "E765"))),

        new SettingsPage("hotkeys", "快捷键", "E765", "全局按键。点一下卡片，直接按下组合键。",
            new SettingsSection("hotkeys.all", "全局",
                new SettingsItem(
                    "hotkey.quickbar", "快速粘贴", SettingsControl.Hotkey,
                    Hint: "呼出窄条：在输入光标旁出现（取不到就在鼠标处），打字过滤，Enter 或编号键贴回原处。贴完、点别处即收起；想让它一直留着，点窄条右上角的图钉，或在「快速粘贴」页打开「常驻钉住」。",
                    Keywords: ["快速粘贴", "粘贴", "窄条", "呼出", "快捷键", "快捷键冲突", "热键被占用", "改快捷键", "呼不出来"],
                    Icon: "E8C8"),
                new SettingsItem(
                    "winv.takeover", "也用 Win+V 呼出", SettingsControl.Toggle,
                    Parent: "hotkey.quickbar",
                    Hint: "让 Win+V 也呼出窄条，代替系统剪贴板面板——选一条、粘贴。默认关闭；关闭即刻还原，拾语退出或被强杀时 Win+V 自动回到系统行为。与「快速粘贴」热键并存：两者都开时，Win+V 与该热键呼出的是同一扇窄条。其它 Win 组合键不受影响。",
                    Keywords: ["win", "winv", "接管", "系统", "剪贴板", "面板", "热键"],
                    Icon: "E765"),
                new SettingsItem(
                    "hotkey.capture", "划词翻译", SettingsControl.Hotkey,
                    Hint: "抓取当前选中的文字并翻译。",
                    Keywords: ["划词", "翻译", "快捷键"],
                    Icon: "E774"),
                new SettingsItem(
                    "hotkey.clipboard", "翻译剪贴板", SettingsControl.Hotkey,
                    Hint: "翻译剪贴板里最新的内容。",
                    Keywords: ["剪贴板", "翻译", "快捷键"],
                    Icon: "E8D2"),
                new SettingsItem(
                    "hotkey.library", "打开历史", SettingsControl.Hotkey,
                    Hint: "打开历史窗口；默认不设。",
                    Keywords: ["管理", "管理窗", "历史", "快捷键"],
                    Icon: "E8B7"),
                new SettingsItem(
                    "hotkey.reverse", "反向输入", SettingsControl.Hotkey,
                    Hint: "在当前输入框旁呼出一个小框：打中文，出英文（或按提示词模板改写），Enter 贴回原处。注意：全局快捷键会盖掉其他应用里的同名快捷键，并且不会报冲突。例如 Microsoft 365（Word、Excel、PowerPoint、Outlook）里 Alt+Q 是「跳到搜索框」——0.16.1 及以前装的拾语默认就是 Alt+Q，常用 Office 的话在这里改键即可；录到常见冲突时这里会提醒。",
                    Keywords: ["反向输入", "反向", "输入框", "回帖", "回复", "写英文", "翻译", "快捷键", "alt+q", "office", "搜索框"],
                    Icon: "E70F")),
            new SettingsSection("hotkeys.cheatsheet", "窗口内按键",
                new SettingsItem(
                    "hotkeys.cheatsheet", "按键速查", SettingsControl.Custom,
                    Hint: "选择正在使用的窗口或页签，查看当前可用的按键。全局快捷键在上方修改。",
                    Keywords: ["速查", "键位", "键位速查", "按键", "键盘", "键帽", "快捷键", "口诀", "F1", "钉住预览", "复制原文"],
                    Icon: "E765",
                    FullBleed: true)),
            new SettingsSection("hotkeys.defaults", "默认",
                new SettingsItem(
                    "hotkeys.reset", "恢复全部默认", SettingsControl.Custom,
                    Hint: "把上面的全局按键恢复成安装时的默认组合。",
                    Keywords: ["恢复", "默认", "重置", "快捷键"],
                    Icon: "E72C"))),

        new SettingsPage("about", "关于", "E946", null,
            new SettingsSection("about.app", "拾语",
                new SettingsItem(
                    "about.brand", "拾语", SettingsControl.Custom,
                    Hint: "剪贴板历史、划词翻译与悬停动作——一切只在这台电脑上。",
                    Keywords: ["品牌", "拾语"],
                    Icon: "E946"),
                new SettingsItem(
                    "about.version", "版本", SettingsControl.ReadOnly,
                    Keywords: ["版本"],
                    Icon: "E946"),
                new SettingsItem(
                    "about.update-auto", "自动检查更新", SettingsControl.Toggle,
                    Hint: "启动后悄悄查一次 GitHub Releases；发现新版本只提醒，安装永远要你亲手点。",
                    Keywords: ["更新", "升级", "版本", "检查", "github"],
                    Icon: "E72C"),
                new SettingsItem(
                    "about.update-check", "检查更新", SettingsControl.Custom,
                    Keywords: ["更新", "检查", "手动"],
                    Icon: "E72C")),
            new SettingsSection("about.help", "帮助",
                new SettingsItem(
                    "about.onboarding", "新手引导", SettingsControl.Custom,
                    Hint: "练习找回复制过的文字，查看离线翻译示例。不会更改设置。",
                    Keywords: ["引导", "首次", "新手", "重看教学", "练习", "找回", "教程", "怎么用"],
                    Icon: "E765"),
                new SettingsItem(
                    "about.logs", "打开日志目录", SettingsControl.Custom,
                    Hint: "日志只在本机，用于排查问题。",
                    Keywords: ["日志", "log", "目录", "排查"],
                    Icon: "E8B7")),
            new SettingsSection("about.privacy", "隐私",
                new SettingsItem(
                    "about.privacy-note", "隐私说明", SettingsControl.Custom,
                    Hint: "剪贴板历史与设置保存在本机；备份是否带走密钥由你在导出时决定。翻译、解释和 AI 操作会把指定内容发送到所选服务。",
                    Keywords: ["隐私", "数据", "发送"],
                    Icon: "E72E"))),
    ];

    /// <summary>
    /// 旧页 Id → 新页 Id（§5.1 落地要求）。深链只按 item Id 定位，页由
    /// <see cref="Find"/> 反查；这张表兜住还拿着旧页名跳转的调用方——
    /// 页可以改名，入口不可以断。
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> PageAliases =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["record"] = "privacy",
            ["actions"] = "bar",
            ["look"] = "bar",
            ["service"] = "translate",
            ["store"] = "general",
        };

    public static SettingsItem? Find(string id)
        => Tree.SelectMany(page => page.Sections)
            .SelectMany(section => section.Items)
            .FirstOrDefault(item => item.Id == id);

    /// <summary>An item's home page in the current tree, or null for an unknown id.</summary>
    public static SettingsPage? FindPageOf(string itemId)
        => Tree.FirstOrDefault(page => page.Sections
            .Any(section => section.Items.Any(item => item.Id == itemId)));

    /// <summary>
    /// A page by id, with the alias table as the fallback for pre-redesign
    /// page ids. The single door deep links walk through when all they have
    /// is a page name.
    /// </summary>
    public static SettingsPage? ResolvePage(string pageId)
        => Tree.FirstOrDefault(page => page.Id == pageId)
           ?? (PageAliases.TryGetValue(pageId, out var aliased)
               ? Tree.FirstOrDefault(page => page.Id == aliased)
               : null);
}
