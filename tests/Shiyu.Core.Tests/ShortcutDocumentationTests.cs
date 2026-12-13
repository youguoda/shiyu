using System.Text.RegularExpressions;
using Shiyu.Core;

namespace Shiyu.Core.Tests;

// Check the actual hotkey tables, not occurrences elsewhere: old defaults and
// examples elsewhere in the README must never make a wrong mapping pass.
public class ShortcutDocumentationTests
{
    private sealed record Row(string[] Keys, string Description, bool Hold);

    private static List<Row[]> Tables(bool english)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Shiyu.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var lines = File.ReadAllLines(Path.Combine(root.FullName, english ? "README.en.md" : "README.md"));
        var heading = english ? "### Hotkeys" : "### 快捷键";
        var start = Array.IndexOf(lines, heading);
        Assert.True(start >= 0, heading);
        var result = new List<Row[]>();
        for (int i = start + 1; i < lines.Length && !lines[i].StartsWith('#'); i++)
        {
            if (!lines[i].StartsWith('|')) continue;
            Assert.Equal("| --- | --- |", lines[++i]);
            var rows = new List<Row>();
            while (++i < lines.Length && lines[i].StartsWith('|'))
            {
                var cells = lines[i].Trim('|').Split('|', StringSplitOptions.TrimEntries);
                Assert.Equal(2, cells.Length);
                var keys = Regex.Matches(cells[0], @"`([^`]+)`").Select(m => m.Groups[1].Value).ToArray();
                if (keys.Length == 0) Assert.Equal(english ? "(none by default)" : "（默认不设）", cells[0]);
                rows.Add(new Row(keys, cells[1], cells[0].StartsWith(english ? "Hold " : "按住 ", StringComparison.Ordinal)));
            }
            result.Add(rows.ToArray());
        }
        Assert.Equal(3, result.Count);
        return result;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Global_table_matches_fresh_install_by_action(bool english)
    {
        var rows = Tables(english)[0];
        var defaults = new AppSettings();
        var (bindings, problems) = HotkeyPlan.Build(defaults);
        Assert.Empty(problems);
        var labels = new Dictionary<HotkeyAction, string>
        {
            [HotkeyAction.QuickBar] = "Quick paste",
            [HotkeyAction.CaptureSelection] = "Translate selection",
            [HotkeyAction.ClipboardTranslate] = "Translate clipboard",
            [HotkeyAction.ReverseInput] = "Reverse input",
            [HotkeyAction.Library] = "Open History",
        };
        var actions = Enum.GetValues<HotkeyAction>();
        Assert.Equal(actions.Length + 1, rows.Length);
        foreach (var action in actions)
        {
            var label = english ? labels[action] : HotkeyPlan.ActionNames[action];
            var row = Assert.Single(rows, item => item.Description.StartsWith(label, StringComparison.Ordinal));
            var key = bindings.SingleOrDefault(b => b.Action == action)?.Spec.ToString();
            Assert.Equal(key, KeyMap.Combination(action, defaults));
            if (key is null) Assert.Empty(row.Keys);
            else Assert.Equal(key, Assert.Single(row.Keys));
        }
        Assert.False(defaults.TakeOverWinV);
        var optional = Assert.Single(rows, item => item.Keys.SequenceEqual(["Win+V"]));
        Assert.Contains(english ? "off by default" : "默认关", optional.Description);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bar_table_includes_pin_preview_filter_keys_and_their_actions(bool english)
    {
        var rows = Tables(english)[1];
        void Expect(string id, string zh, string en)
        {
            var binding = KeyMap.Find(id)!.Bar!;
            var key = binding.Replace("按住 ", "");
            var row = Assert.Single(rows, r => r.Keys.SequenceEqual([key]));
            Assert.Equal(binding.StartsWith("按住 ", StringComparison.Ordinal), row.Hold);
            Assert.Contains(english ? en : zh, row.Description, StringComparison.OrdinalIgnoreCase);
        }

        Expect("pin-preview", "钉住", "pin");
        Expect("favorite-filter", "只看收藏", "favorites only");
        Expect("paste", "粘贴", "paste");
        Expect("plain", "纯文本", "formatting");
        Expect("preview", "预览", "preview");
        Expect("search", "搜索", "search");
        Expect("tag", "标签", "tag");
        Expect("bar-commands", "操作区", "controls");
        Expect("hints", "键帽", "key hints");
        Expect("escape", "退出", "back out");
        foreach (var ids in new[] { "copy open pin favorite", "note group delete undo" })
        {
            var expected = ids.Split(' ').Select(id => KeyMap.Find(id)!.Bar!);
            var row = Assert.Single(rows, r => r.Keys.SequenceEqual(expected));
            string[] terms = ids.StartsWith("copy")
                ? english ? ["copy", "open", "pin", "favorite"] : ["复制", "打开", "置顶", "收藏"]
                : english ? ["note", "group", "delete", "undo"] : ["备注", "归组", "删除", "撤销"];
            var actions = row.Description.Split('/', StringSplitOptions.TrimEntries);
            Assert.Equal(terms.Length, actions.Length);
            for (var i = 0; i < terms.Length; i++)
                Assert.StartsWith(terms[i], actions[i], StringComparison.OrdinalIgnoreCase);
        }
        Assert.Single(rows, r => string.Concat(r.Keys) == KeyMap.Find("kind")!.Bar);
        Assert.Single(rows, r => string.Join(' ', r.Keys) == KeyMap.Find("move-selection")!.Bar);
        Assert.Single(rows, r => string.Concat(r.Keys) == KeyMap.Find("numbered")!.Bar!.Replace("–", "").Replace("、", ""));
        // Two grouped rows teach four actions each, all other rows teach one.
        Assert.Equal(KeyMap.ForSurface(KeySurface.Bar).Count, rows.Length + 6);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reverse_reference_uses_each_key_once_with_its_own_action(bool english)
    {
        var rows = Tables(english)[2];
        var terms = new Dictionary<string, (string Zh, string En)>
        {
            ["reverse-enter"] = ("贴回", "paste"),
            ["reverse-line"] = ("换行", "new line"),
            ["reverse-direction"] = ("方向", "direction"),
            ["reverse-commands"] = ("操作区", "controls"),
            ["reverse-lookup"] = ("查找", "lookup"),
            ["reverse-template"] = ("模板", "template"),
            ["reverse-escape"] = ("关闭", "close"),
        };
        var reference = KeyMap.ForSurface(KeySurface.ReverseInput);
        Assert.Equal(reference.Count, rows.Length);
        Assert.Equal(terms.Count, rows.Length);
        foreach (var entry in reference)
        {
            var key = KeyMap.EffectiveKey(entry, KeySurface.ReverseInput);
            var row = Assert.Single(rows, r => r.Keys.Where(k => k != "↵").SequenceEqual([key]));
            var words = terms[entry.Id];
            Assert.Contains(english ? words.En : words.Zh, row.Description, StringComparison.OrdinalIgnoreCase);
            if (entry.Id == "reverse-template")
                Assert.Contains(english ? "your own API key" : "仅自备密钥", row.Description);
        }
    }
}
