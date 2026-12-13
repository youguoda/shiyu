using Shiyu.Core.Tests.Fakes;

namespace Shiyu.Core.Tests;

public class HistoryAiPlanTests
{
    private static readonly AppSettings Settings = new AppSettings
    {
        BackendBaseUrl = "https://fixture.invalid/custom/v1",
        BackendModel = "fixture-model",
        TargetLanguage = "Chinese",
        ExclusionRules = [new StoredExclusionRule(ExclusionRuleKind.ContentPattern, "^hidden")],
    }.WithApiKey("never-show");

    private static Entry Row(long id, string text, string app = "notes")
        => new(id, text, app, DateTimeOffset.UnixEpoch.AddSeconds(id));

    [Theory]
    [InlineData(AgentActionKind.Summarise)]
    [InlineData(AgentActionKind.MergeIntoNote)]
    [InlineData(AgentActionKind.Rewrite)]
    [InlineData(AgentActionKind.SuggestTags)]
    [InlineData(null)]
    public void Disclosure_matches_the_actual_payload_without_carrying_file_names_or_ocr(AgentActionKind? action)
    {
        Entry[] rows =
        [
            Row(10, "second") with { Note = "do not send", Html = "secret markup" },
            Row(3, "hidden entry"), Row(7, "fixture", "KeePassXC"),
            Row(2, "files") with { Kind = EntryKind.Files, Files = ["private"] },
            Row(6, "picture") with { Kind = EntryKind.Image, OcrText = "private" },
            Row(9, "first"), Row(4, "already translated") with { TranslatedFrom = 5 }, Row(11, " \t"),
        ];
        var plan = HistoryAiPlan.Create(Settings, action, rows);
        Assert.Equal("https://fixture.invalid", plan.Origin);
        Assert.Equal("fixture-model", plan.Model);
        Assert.Equal(8, plan.SelectedIds.Count);
        Assert.Equal(action is null ? 6 : 5, plan.Skipped);
        Assert.Equal(2, plan.Excluded);
        Assert.Equal(action is null ? new long[] { 10, 9 } : [10, 9, 4], plan.Sources.Select(s => s.Id));
        Assert.All(plan.Sources, e => { Assert.Null(e.Note); Assert.Null(e.Html); });
        Assert.DoesNotContain("never-show", plan.ToString());
        Assert.DoesNotContain("hidden", plan.ToString());
    }

    [Fact]
    public void Confirm_is_bound_to_order_content_destination_and_language_not_just_the_count()
    {
        var a = Row(1, "a");
        var b = Row(2, "b");
        var plan = HistoryAiPlan.Create(Settings, null, [a, b]);
        Assert.True(plan.Matches(HistoryAiPlan.Create(Settings, null, [a with { Favorite = true }, b])));
        foreach (var changed in new[]
        {
            Settings with { BackendBaseUrl = Settings.BackendBaseUrl + "/other" },
            Settings with { BackendModel = "other" },
            Settings with { SourceLanguage = "English" },
            Settings with { TargetLanguage = "Japanese" },
            Settings with { ExclusionRules = [new StoredExclusionRule(ExclusionRuleKind.ContentPattern, "^a")] },
        })
            Assert.False(plan.Matches(HistoryAiPlan.Create(changed, null, [a, b])));

        Assert.False(plan.Matches(HistoryAiPlan.Create(Settings, null, [b, a])));
        Assert.False(plan.Matches(HistoryAiPlan.Create(Settings, null, [a with { Text = "new" }, b])));
        Assert.False(plan.Matches(HistoryAiPlan.Create(Settings, null, [a with { SourceApp = "other" }, b])));
        Assert.False(plan.Matches(HistoryAiPlan.Create(Settings, null, [a, b with { Id = 3 }])));
        Assert.False(plan.Matches(HistoryAiPlan.Create(Settings, AgentActionKind.Summarise, [a, b])));
    }

    [Fact]
    public void Rechecking_rules_cannot_silently_swap_the_only_eligible_entry()
    {
        Entry[] rows = [Row(1, "a"), Row(2, "hidden")];
        var first = HistoryAiPlan.Create(Settings, AgentActionKind.Rewrite, rows);
        var changed = Settings with { ExclusionRules = [new StoredExclusionRule(ExclusionRuleKind.ContentPattern, "^a")] };
        var next = HistoryAiPlan.Create(changed, AgentActionKind.Rewrite, rows);
        Assert.Equal(first.Skipped, next.Skipped);
        Assert.False(first.Matches(next));
    }

    [Fact]
    public void Revalidation_reads_the_store_and_does_not_depend_on_the_list_cache()
    {
        using var db = new TempDatabase();
        using var store = EntryStore.Open(db.FilePath);
        var original = store.Append("sample", "test", DateTimeOffset.UtcNow);
        var plan = HistoryAiPlan.Create(Settings, null, [original]);
        Assert.True(store.HasCurrentSources(plan.Sources));
        store.SetNote(original.Id, "local only");
        Assert.True(store.HasCurrentSources(plan.Sources));
        Assert.False(store.HasCurrentSources([original with { SourceApp = "other" }]));
        Assert.False(store.HasCurrentSources([original with { Text = "different" }]));
        Assert.False(store.HasCurrentSources([original with { TranslatedFrom = 123 }]));
        store.Delete(original.Id);
        Assert.False(store.HasCurrentSources(plan.Sources));
    }
}
