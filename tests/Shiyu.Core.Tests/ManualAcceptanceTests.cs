using System.Text.RegularExpressions;
using Shiyu.Core;

namespace Shiyu.Core.Tests;

// The old manuals are historical evidence; a new candidate must use the
// same stable path IDs as the offline recorder and the current hotkey plan.
public class ManualAcceptanceTests
{
    private static string Docs()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Shiyu.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return Path.Combine(root.FullName, "docs");
    }

    private static string[] Manual(string name = "manual-test-v7.md")
        => File.ReadAllLines(Path.Combine(Docs(), name));

    [Fact]
    public void Every_core_path_is_present_once_unchecked_and_with_an_observable_result()
    {
        var lines = Manual();
        var checks = lines.Where(line => line.StartsWith("- [", StringComparison.Ordinal)).ToArray();
        Assert.Equal(20, checks.Length);
        for (int i = 0; i < checks.Length; i++)
        {
            Assert.StartsWith($"- [ ] **R{i + 1} ", checks[i]);
            Assert.Contains(" → ", checks[i]);
        }
        foreach (var heading in lines.Index().Where(pair => pair.Item.StartsWith("##", StringComparison.Ordinal)))
        {
            var source = lines.Skip(heading.Index + 1).First(line => !string.IsNullOrWhiteSpace(line));
            Assert.StartsWith("> 收编自", source);
            Assert.Contains("自动覆盖", source);
        }
    }

    [Fact]
    public void All_fifty_five_specs_have_a_manual_path_or_supplement()
    {
        var cases = Manual().Where(line => Regex.IsMatch(line, @"^- (?:\[ \] )?\*\*[RX]\d+ ")).ToArray();
        var supplements = cases.Where(line => line.StartsWith("- **X", StringComparison.Ordinal))
            .Select(line => Regex.Match(line, @"X\d+").Value);
        Assert.Equal(Enumerable.Range(1, 8).Select(i => $"X{i}"), supplements);
        var covered = new HashSet<int>();
        foreach (var line in cases)
        {
            var ids = Regex.Match(line, @"（规格 ([0-9]{2}(?:、[0-9]{2})*)）");
            Assert.True(ids.Success, line);
            foreach (var id in ids.Groups[1].Value.Split('、')) covered.Add(int.Parse(id));
        }
        Assert.Equal(Enumerable.Range(1, 55), covered.Order());
    }

    [Fact]
    public void Instructions_use_the_current_defaults_by_action()
    {
        var cases = Manual();
        var defaults = new AppSettings();
        foreach (var (id, hotkey) in new[] { (5, defaults.QuickBarHotkey), (10, defaults.CaptureHotkey),
                     (10, defaults.ClipboardTranslateHotkey), (14, defaults.ReverseInputHotkey) })
        {
            var path = Assert.Single(cases, line => line.StartsWith($"- [ ] **R{id} ", StringComparison.Ordinal));
            Assert.Contains($"`{hotkey}`", path);
        }
        var pin = KeyMap.HintKey("pin-preview", KeySurface.Bar);
        Assert.NotNull(pin);
        Assert.Contains($"`{pin}`", Assert.Single(cases, line => line.StartsWith("- [ ] **R7 ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("manual-test-v3.md")]
    [InlineData("manual-test-v4.md")]
    [InlineData("manual-test-v5.md")]
    [InlineData("manual-test-v6.md")]
    public void Older_checklists_point_to_the_current_one(string name)
        => Assert.Contains(Manual(name).Take(6), line => line.Contains("(manual-test-v7.md)"));

    [Fact]
    public void Release_checklist_links_the_manual_and_its_evidence_checker()
    {
        var checklist = string.Join('\n', Manual("release-checklist.md"));
        Assert.Contains("(manual-test-v7.md", checklist);
        Assert.Contains("manual-acceptance.cs", checklist);
    }

    [Fact]
    public void Manual_links_resolve_in_the_working_tree()
    {
        foreach (var line in Manual())
        {
            foreach (Match link in Regex.Matches(line, @"\]\(([^)]+)\)"))
            {
                var parts = link.Groups[1].Value.Split('#', 2);
                var target = Path.Combine(Docs(), parts[0] == "" ? "manual-test-v7.md" : parts[0]);
                Assert.True(File.Exists(target), link.Value);
                if (parts.Length == 2) Assert.Contains(File.ReadLines(target), text => text.TrimStart('#', ' ') == parts[1]);
            }
        }
    }
}
