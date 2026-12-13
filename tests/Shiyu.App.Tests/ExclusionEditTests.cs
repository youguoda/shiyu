using Shiyu.Core;

namespace Shiyu.App.Tests;

public sealed class ExclusionEditTests
{
    private static StoredExclusionRule App(string value) => new(ExclusionRuleKind.SourceApp, value);
    private static StoredExclusionRule Pattern(string value) => new(ExclusionRuleKind.ContentPattern, value);

    [Fact]
    public void Only_explicit_changes_survive_a_concurrent_restore()
    {
        var original = new[] { "old", "shared", "deleted" };
        var edited = new[] { "old", "shared", "draft", "both" };
        var current = new[] { "imported", "shared", "deleted", "both" };
        Assert.Equal(["imported", "shared", "both", "draft"],
            ExclusionEdits.MergePatterns(original, edited, current));
    }

    [Fact]
    public void Reordering_is_honoured_when_the_latest_patterns_have_not_changed()
    {
        string[] original = ["B", "a"];
        Assert.Equal(["a", "B", "b"], ExclusionEdits.MergePatterns(original, ["a", "B", "b"], original));
        Assert.Empty(ExclusionEdits.MergePatterns(original, [], original));
        Assert.Equal(["new"], ExclusionEdits.MergePatterns(original, [], ["new"]));
    }

    [Fact]
    public void Editing_patterns_cannot_reclassify_an_application_named_like_a_rule()
    {
        var current = new AppSettings { ExclusionRules = [App("re:browser"), Pattern("old")] };
        var changed = ExclusionEdits.ApplyPatterns(current, ["old"], ["^draft"]);
        Assert.Equal([App("re:browser"), Pattern("^draft")], changed.ExclusionRules);
        Assert.True(changed.BuildExclusionPolicy().Excludes(new("text", "re:browser", false)));
        Assert.False(changed.BuildExclusionPolicy().Excludes(new("browser", "other", false)));
    }

    [Fact]
    public void The_pattern_editor_accepts_the_legacy_prefix_and_skips_blank_patterns()
        => Assert.Equal(["^fixture", "other"], ExclusionEdits.ParsePatterns(" RE: ^fixture\r\nre: \t\nother  "));
}
