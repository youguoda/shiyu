namespace Shiyu.Core;

/// <summary>
/// 键位按实际接收输入的区域区分。历史和翻译记录虽是同一窗口，
/// 但字母、预览等按键的含义并不相同。
/// </summary>
public enum KeySurface
{
    /// <summary>窄条（BarWindow）：卡片动作、筛选行、教学键帽。</summary>
    Bar,

    /// <summary>设置窗（SettingsWindow）：搜索、导航、速查。</summary>
    Settings,

    /// <summary>
    /// 管理窗（LibraryWindow）：与窄条一套动词。速查、键帽、菜单加速键列
    /// 全部从这列渲染（票 24 的静态表已收编于此）。
    /// </summary>
    Library,
    TranslationLog,
    ReverseInput,
}

/// <summary>
/// 动作在哪些窗里存在（键位表的适用面）。键列空与动作不存在是两件事：
/// Library 键列空 = "与窄条同键"（回落），不在 <see cref="KeySurfaceSet.Library"/>
/// 里 = 管理窗根本没有这个动作（编号直达、只看收藏），速查不该印它。
/// </summary>
[Flags]
public enum KeySurfaceSet
{
    None = 0,
    Bar = 1,
    Settings = 2,
    Library = 4,
    TranslationLog = 8,
    ReverseInput = 16,
}

/// <summary>
/// 键位即数据的一行（§5.2）：动作 Id、名称、字形、各窗按键、适用条件——
/// 与 <see cref="SettingsSchema"/> 同构的数据，界面不改表就改不了键帽。
/// </summary>
/// <param name="Id">动作 Id。悬停托盘的动作与 <see cref="HoverActions"/> 同名（copy、pin…）。</param>
/// <param name="Glyph">Fluent 字形码位（"E8C8"），速查行左缘图标；可空。</param>
/// <param name="Bar">窄条里的按键（"C"、"Ctrl+F"、"按住 Space"）。</param>
/// <param name="Settings">设置窗里的按键。</param>
/// <param name="Library">管理窗的按键；与窄条同键的行省略（回落 Bar），只在真正不同的地方写（标签 T）。</param>
/// <param name="On">动作存在哪些窗里（默认窄条）——速查按它过滤，键列回落管不着"存不存在"。</param>
/// <param name="Badge">
/// 按住 Ctrl 时键帽的短形（默认取 <see cref="Bar"/> 原文）：搜索的完整键是
/// Ctrl+F，而键帽浮出时 Ctrl 正被按住，帽上只写 F。
/// </param>
/// <param name="Condition">按键成立的条件（"删除后的片刻内"），速查行如实转述。</param>
/// <param name="Log">翻译记录独有的键；共用动作按历史列回落。</param>
/// <param name="Reverse">反向输入的键，不继承卡片动作。</param>
public sealed record KeyMapRow(
    string Id,
    string Name,
    string? Glyph = null,
    string? Bar = null,
    string? Settings = null,
    string? Library = null,
    KeySurfaceSet On = KeySurfaceSet.Bar,
    string? Badge = null,
    string? Condition = null,
    string? Log = null,
    string? Reverse = null);

/// <summary>
/// 键位的单一来源（§5.2、O-42）：窗口内按键是一张静态表，全局热键按
/// <see cref="HotkeyAction"/> 从设置读现值。窄条键帽、卡片菜单加速键列、
/// 设置速查、托盘菜单加速键列、引导第 2 屏、L2 鼠标提示，全部从这渲染——
/// 改一个键，处处同时变，单测钉住这份一致。
/// </summary>
public static class KeyMap
{
    /// <summary>
    /// 窗口内按键表。字母行（copy=C…）与键盘处理（BarKeys/BarKeyHandling）
    /// 一一对应；跨窗同键的动词（搜索 Ctrl+F）一行两列并排可见。
    /// </summary>
    public static readonly IReadOnlyList<KeyMapRow> Rows =
    [
        // 一套动词，跨窗同键（§5.2 表 1）。管理窗同键的行不写 Library 列
        // （EffectiveKey 回落 Bar）；只在与窄条真正不同处写：复制多了
        // Enter 主动作、删除认 Delete、撤销认 Ctrl+Z。
        new("search", "搜索", "E721", Bar: "Ctrl+F", Settings: "Ctrl+F",
            On: KeySurfaceSet.Bar | KeySurfaceSet.Settings | KeySurfaceSet.Library | KeySurfaceSet.TranslationLog, Badge: "F"),
        new("paste", "粘贴（主动作）", "E77F", Bar: "Enter", Condition: "对选中的卡片"),
        new("plain", "纯文本粘贴", "E8D2", Bar: "Ctrl+Enter", Condition: "选中文字卡片时，不带 HTML 和 RTF 格式"),
        new("open-result", "打开搜索结果（主动作）", "E721", Settings: "Enter",
            On: KeySurfaceSet.Settings, Condition: "搜索有结果时"),

        // 窄条卡片动作：字母即悬停托盘键帽（HoverActions 同名）。管理窗
        // 命令栏与 ⋯ 菜单读同一批字母（Library 列回落 Bar）。
        new("copy", "复制", "E8C8", Bar: "C", Library: "C / Enter",
            On: KeySurfaceSet.Bar | KeySurfaceSet.Library),
        new("open", "打开", "E8E5", Bar: "O", Condition: "仅适用于可打开的条目"),
        new("pin", "置顶", "E718", Bar: "P", On: KeySurfaceSet.Bar | KeySurfaceSet.Library),
        new("favorite", "收藏", "E735", Bar: "S", On: KeySurfaceSet.Bar | KeySurfaceSet.Library),
        new("note", "备注", "E70B", Bar: "N", On: KeySurfaceSet.Bar | KeySurfaceSet.Library),
        new("group", "归组", "E8B7", Bar: "G", On: KeySurfaceSet.Bar | KeySurfaceSet.Library),
        new("delete", "删除", "E74D", Bar: "D", Library: "D / Delete",
            On: KeySurfaceSet.Bar | KeySurfaceSet.Library | KeySurfaceSet.TranslationLog),
        new("undo", "撤销", "E10E", Bar: "Z", Library: "Z / Ctrl+Z",
            On: KeySurfaceSet.Bar | KeySurfaceSet.Library | KeySurfaceSet.TranslationLog, Condition: "删除后的片刻内"),
        new("preview", "预览全文", "E823", Bar: "按住 Space",
            On: KeySurfaceSet.Bar | KeySurfaceSet.Library),
        new("pin-preview", "钉住预览", "E718", Bar: "Ctrl+T", Condition: "开着的预览直接钉；没开就把选中的卡片钉成一扇，可同时钉多扇"),
        new("numbered", "编号直达", null, Bar: "1–9、0", Condition: "呼出或挑选时直贴；点击搜索框或 Ctrl+F 后输入数字，Ctrl+数字直贴"),

        // 窄条筛选行。标签在管理窗是 T（Tab 留给焦点导航，§5.2），动作同名
        // 同键——名字只留一个（"标签"），两窗的自动化名都从这里出。
        new("kind", "切换类型", "E8A9", Bar: "←→"),
        new("favorite-filter", "只看收藏", "E734", Bar: "Alt+S"),
        new("tag", "标签", "E8EC", Bar: "Tab", Library: "T",
            On: KeySurfaceSet.Bar | KeySurfaceSet.Library),
        new("bar-commands", "切换操作区", Bar: "F6", Condition: "操作区内 Tab 选按钮，F6 返回搜索"),

        // 两个列表页共用导航和部分动作，字母 O 只在翻译记录中复制原文。
        new("move-selection", "移动选择", Bar: "↑ ↓", On: KeySurfaceSet.Bar | KeySurfaceSet.Library | KeySurfaceSet.TranslationLog),
        new("extend-selection", "连选", Library: "Shift+↑ / Shift+↓", On: KeySurfaceSet.Library | KeySurfaceSet.TranslationLog),
        new("select-all", "全选", "E8FD", Library: "Ctrl+A", On: KeySurfaceSet.Library | KeySurfaceSet.TranslationLog),
        new("cycle-region", "区域循环", null, Library: "F6", On: KeySurfaceSet.Library),
        new("close-window", "关闭窗口", null, Library: "Ctrl+W", On: KeySurfaceSet.Library | KeySurfaceSet.TranslationLog),
        new("switch-page", "切换页签", null, Library: "Ctrl+Tab", Condition: "剪贴板历史 / 翻译记录",
            On: KeySurfaceSet.Library | KeySurfaceSet.TranslationLog),
        new("copy-translation", "复制译文", "E8C8", Log: "C / Enter", On: KeySurfaceSet.TranslationLog),
        new("copy-original", "复制原文", "E8C8", Log: "O", On: KeySurfaceSet.TranslationLog),

        new("reverse-enter", "翻译或贴回", Reverse: "Enter", On: KeySurfaceSet.ReverseInput,
            Condition: "改写先生成，再按一次贴回；查找表达时只复制"),
        new("reverse-line", "换行", Reverse: "Shift+Enter", On: KeySurfaceSet.ReverseInput),
        new("reverse-direction", "切换方向", Reverse: "Tab", On: KeySurfaceSet.ReverseInput,
            Condition: "在输入框中使用；改写时切换输出语言"),
        new("reverse-commands", "切换操作区", Reverse: "F6", On: KeySurfaceSet.ReverseInput,
            Condition: "操作区用 Tab 或 Shift+Tab 选按钮，F6 返回输入"),
        new("reverse-lookup", "查找表达", Reverse: "Ctrl+F", On: KeySurfaceSet.ReverseInput,
            Condition: "在本地查找已保存的表达和术语"),
        new("reverse-template", "切换提示词模板", Reverse: "Ctrl+E", On: KeySurfaceSet.ReverseInput,
            Condition: "仅自备密钥模式"),
        new("reverse-escape", "分层退出", Reverse: "Esc", On: KeySurfaceSet.ReverseInput,
            Condition: "先退出查找或菜单；钉住时先取消钉住，同时取消待贴回"),

        // 两窗共用的教学与速查动作（§5.2 四级教学 L1）。
        new("hints", "显示键帽", "E765", Bar: "按住 Ctrl", Settings: "按住 Ctrl",
            On: KeySurfaceSet.Bar | KeySurfaceSet.Settings | KeySurfaceSet.Library),
        new("cheatsheet", "键位速查", "E765", Settings: "F1 / ?", Library: "F1 / ?", Log: "F1",
            Condition: "输入文字时请用 F1",
            On: KeySurfaceSet.Settings | KeySurfaceSet.Library | KeySurfaceSet.TranslationLog),
        new("nav", "切换设置页", null, Settings: $"Ctrl+1–{SettingsSchema.Tree.Count}", On: KeySurfaceSet.Settings),
        new("search-move", "选择搜索结果", Settings: "↑ ↓", On: KeySurfaceSet.Settings),
        new("escape", "分层退出", null, Bar: "Esc", On: KeySurfaceSet.Bar | KeySurfaceSet.Library | KeySurfaceSet.TranslationLog),
    ];

    /// <summary>托盘菜单里全局动作的行文（§5.2 的菜单结构）。</summary>
    public static string TrayLabel(HotkeyAction action) => action switch
    {
        HotkeyAction.QuickBar => "快速粘贴",
        HotkeyAction.ClipboardTranslate => "翻译剪贴板",
        HotkeyAction.Library => "历史…",
        _ => HotkeyPlan.ActionNames[action],
    };

    /// <summary>一个全局动作现在的组合键；空串或未设给 null。</summary>
    public static string? Combination(HotkeyAction action, AppSettings settings) => action switch
    {
        HotkeyAction.CaptureSelection => NonEmpty(settings.CaptureHotkey),
        HotkeyAction.QuickBar => NonEmpty(settings.QuickBarHotkey),
        HotkeyAction.ClipboardTranslate => NonEmpty(settings.ClipboardTranslateHotkey),
        HotkeyAction.Library => NonEmpty(settings.LibraryHotkey),
        HotkeyAction.ReverseInput => NonEmpty(settings.ReverseInputHotkey),
        _ => null,
    };

    private static string? NonEmpty(string text)
        => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>
    /// 静态配置预览，未设键的行只有标签。此处无法得知注册是否成功；
    /// 实际托盘菜单的加速键必须读取 SettingsStore.RegisteredHotkeys()。
    /// </summary>
    public static string TrayMenuLine(HotkeyAction action, AppSettings settings)
        => Combination(action, settings) is { Length: > 0 } key
            ? $"{TrayLabel(action)}\t{key}"
            : TrayLabel(action);

    /// <summary>
    /// 悬停按钮的小键帽只显示单个字母。粘贴和纯文本粘贴保留图标，
    /// 菜单与工具提示另用 HintKey 展示 Enter 和 Ctrl+Enter。
    /// </summary>
    public static string? TrayKey(string actionId) => actionId switch
    {
        "copy" or "open" or "pin" or "favorite" or "note" or "group" or "delete"
            => Find(actionId)?.Bar,
        _ => null,
    };

    /// <summary>按住 Ctrl 时键帽上的短形文本；没有该行给 null。</summary>
    public static string? BadgeText(string rowId)
        => Find(rowId) is { } row ? row.Badge ?? row.Bar : null;

    /// <summary>组合键拆成键帽序列："Ctrl+Shift+B" → Ctrl、Shift、B；未设给空表。</summary>
    public static string[] Chips(string? combination)
        => string.IsNullOrWhiteSpace(combination)
            ? []
            : combination.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>速查区一行的文本：动作 · 各窗按键 ·（条件）。渲染与单测共用一个格式。</summary>
    public static string CheatSheetLine(KeyMapRow row)
    {
        var surfaces = new List<string>();
        foreach (var surface in Enum.GetValues<KeySurface>())
        {
            if (EffectiveKey(row, surface) is { } key) surfaces.Add($"{SurfaceName(surface)} {key}");
        }

        var line = $"{row.Name}：{string.Join(" · ", surfaces)}";
        return row.Condition is { Length: > 0 } ? $"{line}（{row.Condition}）" : line;
    }

    /// <summary>The whole cheatsheet as lines, in table order.</summary>
    public static IReadOnlyList<string> CheatSheetLines()
        => Rows.Select(CheatSheetLine).ToList();

    /// <summary>One row by action id, or null for an unknown id.</summary>
    public static KeyMapRow? Find(string id)
        => Rows.FirstOrDefault(row => row.Id == id);

    public static string SurfaceName(KeySurface surface) => surface switch
    {
        KeySurface.Bar => "窄条",
        KeySurface.Library => "历史",
        KeySurface.TranslationLog => "翻译记录",
        KeySurface.ReverseInput => "反向输入",
        KeySurface.Settings => "设置",
        _ => throw new ArgumentOutOfRangeException(nameof(surface)),
    };

    /// <summary>先判断动作是否属于当前页面，再解析共享按键。设置和反向输入不继承列表键。</summary>
    public static string? EffectiveKey(KeyMapRow row, KeySurface surface)
        => surface switch
        {
            KeySurface.Bar when row.On.HasFlag(KeySurfaceSet.Bar) => row.Bar,
            KeySurface.Settings when row.On.HasFlag(KeySurfaceSet.Settings) => row.Settings,
            KeySurface.Library when row.On.HasFlag(KeySurfaceSet.Library) => row.Library ?? row.Bar,
            KeySurface.TranslationLog when row.On.HasFlag(KeySurfaceSet.TranslationLog) => row.Log ?? row.Library ?? row.Bar,
            KeySurface.ReverseInput when row.On.HasFlag(KeySurfaceSet.ReverseInput) => row.Reverse,
            _ => null,
        };

    /// <summary>
    /// 键帽与菜单加速键列用的短形：等价键列表（"C / Enter"）只取第一个，
    /// "F1 / ?" 取 "F1"。帽子只有十几个 DIP 宽，装不下并列键；并列的
    /// 完整写法属于速查行。动作不存在于该窗（<see cref="KeyMapRow.On"/>
    /// 未含）时给 null——键帽不教一个窗里不存在的动作。
    /// </summary>
    public static string? HintKey(string id, KeySurface surface)
    {
        if (Find(id) is not { } row)
        {
            return null;
        }

        if (EffectiveKey(row, surface) is not { Length: > 0 } key)
        {
            return null;
        }

        return key.Split('/')[0].Trim();
    }

    /// <summary>
    /// 一个窗的速查行：该窗存在的动作里键非空的行，表序即显示序。管理窗
    /// 速查从这渲染——bar-only 的行（编号直达、只看收藏）不出现在别人的
    /// 速查里；"存在与否"由 <see cref="KeyMapRow.On"/> 判定，键的回落
    /// （同键不重写）由 <see cref="EffectiveKey"/> 判定，两件事分开。
    /// </summary>
    public static IReadOnlyList<KeyMapRow> ForSurface(KeySurface surface)
        => Rows.Where(row => EffectiveKey(row, surface) is { Length: > 0 }).ToList();

    /// <summary>
    /// 辅助技术念出的控件名（票 27 / U-29）：动作名带键，"复制（C）"。
    /// 键取该窗的短形（<see cref="HintKey"/>：等价键只念第一个）——念读
    /// 要快，"C / Enter" 全文属于速查行。名称单源：凡挂在图标钮上的
    /// <c>AutomationProperties.Name</c> 一律从这里取，界面不另写一份——
    /// 尤其是管理窗命令栏：按住 Ctrl 换键帽时可见文字消失，名字是键帽教学
    /// 期间屏幕阅读器唯一的真相。
    /// </summary>
    public static string AutomationName(string id, KeySurface surface = KeySurface.Bar)
        => Find(id) is not { } row
            ? id
            : HintKey(id, surface) is { Length: > 0 } key
                ? $"{row.Name}（{key}）"
                : row.Name;
}
