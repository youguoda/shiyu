namespace Shiyu.Core.Tests;

public class ExpressionBookTests : IDisposable
{
    private readonly TempDatabase _db = new();
    private readonly EntryStore _store;
    private readonly TestClock _clock = new(DateTimeOffset.Parse("2026-12-12T12:00:00Z"));
    private readonly ExpressionBook _book;
    private readonly ExclusionPolicy _rules = ExclusionPolicy.WithPresets();
    private readonly DateTimeOffset _then = DateTimeOffset.Parse("2026-11-02T12:00:00Z");

    public ExpressionBookTests()
    {
        _store = EntryStore.Open(_db.FilePath);
        _book = new ExpressionBook(_store, () => _rules, _clock);
    }

    public void Dispose()
    {
        _store.Dispose();
        _db.Dispose();
    }

    [Fact]
    public void Translation_log_favorite_and_automatic_copies_are_not_opt_in()
    {
        var source = _store.Append("已复现", "notes", _then);
        _store.LogTranslation(source.Text, "Reproduced.", TranslationOrigin.Panel, "standard", _then);
        var auto = _store.AppendTranslation("Reproduced.", "Shiyu", _then, source.Id);
        _store.SetFavorite(auto.Id, true);
        Assert.Empty(_book.Lookup("复现"));
        Assert.Empty(_book.Lookup("Reproduced"));
        Assert.Empty(_store.Find(new HistoryFilter { Expressions = ExpressionFilter.All }, 10));

        Assert.Equal(ExpressionSave.Saved, _book.Save(source.Text, auto.Text, "notes"));
        var kept = Assert.Single(_book.Lookup("复现"));
        Assert.Equal(auto.Id, kept.Id);
        Assert.Equal(source.Id, kept.TranslatedFrom);
        Assert.True(kept.Favorite);
        Assert.Equal(ExpressionSave.Existing, _book.Save(source.Text, auto.Text, "notes"));
        Assert.Equal(2, _store.Count());
        Assert.Equal(1, _store.ClearTranslationLog());
        Assert.Equal(kept.Id, Assert.Single(_book.Lookup("Reproduced")).Id);
    }

    [Fact]
    public void A_log_row_can_only_be_promoted_while_it_still_exists_and_does_not_bypass_log_retention()
    {
        _store.LogTranslation("常用", "frequent", TranslationOrigin.ReverseInput, "standard", _then);
        var first = _store.TranslationLog().Single();
        Assert.Empty(_book.Lookup(""));
        Assert.Equal(ExpressionSave.Stale, _book.SaveRecord(first with { Translated = "edited outside the log" }));
        Assert.Equal(ExpressionSave.Saved, _book.SaveRecord(first));
        Assert.Equal("frequent", Assert.Single(_book.Lookup("常用")).Text);
        _store.LogTranslation("短暂", "temporary", TranslationOrigin.Panel, "standard", _then.AddMinutes(1));
        var next = _store.TranslationLog().First();
        _store.ClearTranslationLog();
        Assert.Equal(ExpressionSave.Stale, _book.SaveRecord(next));
        Assert.Equal("frequent", Assert.Single(_book.Lookup("")).Text);
        Assert.Equal(0, _store.CountTranslationLog());
    }

    [Fact]
    public void The_local_picker_searches_the_pair_not_the_app_name_or_private_notes()
    {
        _book.Save("周五发布", "Release on Friday");
        var row = Assert.Single(_book.Lookup("周五 Friday"));
        _store.SetNote(row.Id, "private memo");
        Assert.Empty(_book.Lookup("private"));
        Assert.Empty(_book.Lookup("Shiyu"));
        Assert.Single(_store.Find(new HistoryFilter { Query = "private" }, 5));
    }

    [Fact]
    public void One_explicit_entry_works_without_a_clipboard_source_and_never_uses_a_note_for_paste()
    {
        const string zh = "已经复现，暂时不要发布 v2.1";
        const string en = "Reproduced. Do NOT release v2.1 yet.";
        Assert.Equal(ExpressionSave.Saved, _book.Save(zh, en));
        var kept = Assert.Single(_store.Recent(10));
        Assert.Null(kept.TranslatedFrom);
        Assert.Equal(zh, kept.Expression!.Original);
        Assert.Equal(en, kept.Text);
        Assert.True(kept.Favorite);
        _store.SetNote(kept.Id, "project");
        _store.AddTag(kept.Id, "work");
        var filter = new HistoryFilter { Query = "复现 release", Favorite = true, Tag = "work" };
        var found = Assert.Single(_store.Find(filter, 10));
        Assert.Equal(1, _store.CountMatching(filter));
        Assert.Equal(["表达原文", "正文"], HistoryQuery.Parse(filter.Query)!.Highlights(found).Select(hit => hit.Field));
        Assert.Equal(en, found.Text);
        Assert.Equal("project", found.Note);
        Assert.Equal(0, _store.CountTranslationLog());
        Assert.Empty(_book.Lookup("v2.2"));
    }

    [Fact]
    public void Both_sides_and_the_real_source_must_pass_the_current_rules()
    {
        _rules.Add(ExclusionRule.ForContentPattern("hidden"));
        _store.Append("same", "KeePassXC", _then);
        Assert.Equal(ExpressionSave.Excluded, _book.Save("same", "test"));
        Assert.Equal(ExpressionSave.Excluded, _book.Save("clear", "test", "KeePassXC"));
        Assert.Equal(ExpressionSave.Excluded, _book.Save("hidden", "test"));
        Assert.Equal(ExpressionSave.Excluded, _book.Save("ok", "hidden"));
        Assert.Equal(ExpressionSave.Invalid, _book.Save(" ", "test"));
        Assert.Equal(ExpressionSave.Invalid, _book.Save("ok", "\r\n"));
        Assert.Equal(1, _store.Count());
        Assert.Equal(ExpressionSave.Saved, _book.Save("term", "术语", "fixture"));
        var row = Assert.Single(_book.Lookup("术语"));
        _rules.Add(ExclusionRule.ForSourceApp("fixture"));
        Assert.Empty(_book.Lookup("术语"));
        Assert.False(_book.CanUse(row));
        Assert.Equal(ExpressionSave.Excluded, _book.Edit(row, "new", "更新", true));
        Assert.Equal(ExpressionSave.Removed, _book.Forget(row));
        Assert.Null(_store.Get(row.Id)!.Expression);
    }

    [Fact]
    public void Newly_excluded_content_cannot_be_edited_into_a_new_pair_but_can_still_be_removed()
    {
        _book.Save("restricted", "example");
        var row = Assert.Single(_book.Lookup(""));
        _rules.Add(ExclusionRule.ForContentPattern("restricted"));
        Assert.Equal(ExpressionSave.Excluded, _book.Edit(row, "new", "replacement", true));
        Assert.Equal(ExpressionSave.Removed, _book.Forget(row));
    }

    [Fact]
    public void Editing_preserves_organization_but_cannot_change_the_original_or_overwrite_a_newer_edit()
    {
        var source = _store.Append("上位机", "test", _then);
        _book.Save(source.Text, "Host PC");
        var before = Assert.Single(_book.Lookup("上位机"));
        var group = _store.CreateGroup("automation", null);
        _store.SetEntryGroup(before.Id, group);
        _store.AddTag(before.Id, "设备");
        _store.SetNote(before.Id, "local note");
        Assert.Equal(ExpressionSave.Saved, _book.Edit(before, "主控端", "Host Station", true));
        Assert.Equal("上位机", _store.Get(source.Id)!.Text);
        var after = Assert.Single(_book.Lookup("主控端"));
        Assert.True(after.Expression!.IsTerm);
        Assert.Null(after.TranslatedFrom);
        Assert.Equal("Host Station", after.Text);
        Assert.Equal("local note", after.Note);
        Assert.Equal(["设备"], after.Tags);
        Assert.Equal(group, after.GroupId);
        Assert.False(_book.CanUse(before));
        Assert.Equal(ExpressionSave.Stale, _book.Forget(before));
        Assert.Equal(ExpressionSave.Stale, _book.Edit(before, "old", "draft", false));
        Assert.Empty(_book.Lookup("Host PC"));
        Assert.Empty(_store.Search("Host PC", 10));
        Assert.Equal(ExpressionSave.Removed, _book.Forget(after));
        Assert.Empty(_book.Lookup("主控端"));
        Assert.Equal("Host Station", _store.Get(after.Id)!.Text);
        Assert.True(_store.Get(after.Id)!.Favorite);
    }

    [Fact]
    public void The_pair_is_a_snapshot_owned_by_its_favorite_entry_and_follows_existing_protection()
    {
        var source = _store.Append("已复现", "work", _then);
        _book.Save(source.Text, "Reproduced");
        var kept = Assert.Single(_book.Lookup("复现"));
        Assert.True(_store.Delete(source.Id));
        var snapshot = Assert.Single(_book.Lookup("复现"));
        Assert.Null(snapshot.TranslatedFrom);
        Assert.False(_store.Delete(kept.Id, keepFavorites: true, keepPinned: false));
        Assert.Equal(0, _store.DeleteAll(keepFavorites: true));
        Assert.True(_store.Delete(kept.Id));
        Assert.Empty(_book.Lookup("复现"));
        Assert.False(_book.CanUse(snapshot));
        _store.ImportEntry(snapshot, null);
        Assert.Equal("Reproduced", Assert.Single(_book.Lookup("复现")).Text);
    }

    [Fact]
    public void An_unlinked_pair_is_not_an_original_for_a_batch_and_its_hidden_side_is_not_in_the_prompt()
    {
        _book.Save("原文不要发送", "Use this output.", "notes");
        var entry = Assert.Single(_book.Lookup("原文"));
        var settings = new AppSettings();
        Assert.Empty(HistoryAiPlan.Create(settings, null, [entry]).Sources);
        var send = HistoryAiPlan.Create(settings, AgentActionKind.Summarise, [entry]);
        var prompt = AgentActions.BuildContent(send.Sources);
        Assert.DoesNotContain("原文", prompt);
        Assert.Contains(entry.Text, prompt);
        var changed = settings with { ExclusionRules = [new StoredExclusionRule(ExclusionRuleKind.SourceApp, "notes")] };
        Assert.Empty(HistoryAiPlan.Create(changed, AgentActionKind.Summarise, [entry]).Sources);
        Assert.Equal(ExpressionSave.Removed, _book.Forget(entry));
        Assert.False(_store.HasCurrentSources(send.Sources));
    }

    [Fact]
    public void Both_sides_are_literal_and_search_pages_do_not_duplicate_ties()
    {
        for (var i = 0; i < 110; i++) _book.Save($"测试_% {i}", $"Test #{i}");
        _book.Save("测试zz", "No match");
        var filter = new HistoryFilter { Query = "测试_%", Expressions = ExpressionFilter.All };
        var browser = new HistoryBrowser(_store, pageSize: 7) { Filter = filter };
        while (browser.HasMore) browser.LoadMore();
        Assert.Equal(110, _store.CountMatching(filter));
        Assert.Equal(110, browser.Loaded.Select(row => row.Id).Distinct().Count());
        Assert.Equal(110, browser.Loaded.Count);
    }

    [Fact]
    public void Local_term_hints_match_both_directions_but_not_larger_identifiers_or_numbers()
    {
        _book.Save("上位机", "Host PC", isTerm: true);
        _book.Save("工位 2", "Station 2", isTerm: true);
        _book.Save("错误码", "ERR_IO", isTerm: true);
        _book.Save("普通表达", "normal");
        Assert.Equal("Host PC", Assert.Single(_book.TermsIn("上位机无法连接。")).Text);
        Assert.Equal("上位机", Assert.Single(_book.TermsIn("Do not restart the Host PC.")).Expression!.Original);
        Assert.Single(_book.TermsIn("检查 `ERR_IO`。"));
        Assert.Empty(_book.TermsIn("ERR_IO_TIMEOUT; Station 20; 工位 23; normal"));
        Assert.Empty(_book.TermsIn("Station 2.5; 工位 2,000"));
        Assert.Single(_book.TermsIn("Station 2.5 is not Station 2."));
        Assert.Equal(3, _store.CountMatching(new HistoryFilter { Expressions = ExpressionFilter.Terms }));
    }

    [Fact]
    public void A_version_term_is_not_a_prefix_or_suffix_of_a_different_version()
    {
        _book.Save("版本二", "2.1", isTerm: true);
        Assert.Empty(_book.TermsIn("1.2.1 or 2.1.3"));
        Assert.Single(_book.TermsIn("Do not deploy 2.1."));
    }

    [Theory]
    [InlineData("温度不应超过 50°C", "Do not exceed 50°C.")]
    [InlineData("不要删除 `item_id`", "Do NOT delete `item_id`.")]
    [InlineData("见第一行\r\n  A-007", "See line 1\r\n  A-007")]
    [InlineData("OpenAI 版本 v4.1", "OpenAI version v4.1")]
    public void Reuse_never_rewrites_numbers_case_negation_or_formatting(string original, string translation)
    {
        _book.Save(original, translation);
        Assert.Equal(translation, Assert.Single(_book.Lookup(original)).Text);
        Assert.Equal(original, Assert.Single(_book.Lookup(translation)).Expression!.Original);
    }

    [Fact]
    public void Migrating_an_older_library_never_treats_its_existing_translations_as_expressions()
    {
        _store.AppendTranslation("not opted in", "Shiyu", _then, null);
        using (var command = _store.Connection.CreateCommand())
        {
            command.CommandText = """
                DROP INDEX IF EXISTS idx_entries_expression;
                ALTER TABLE entries DROP COLUMN expression_original;
                ALTER TABLE entries DROP COLUMN expression_app;
                ALTER TABLE entries DROP COLUMN expression_term;
                PRAGMA user_version = 17;
                """;
            command.ExecuteNonQuery();
        }
        _store.Dispose();
        using var upgraded = EntryStore.Open(_db.FilePath);
        Assert.Null(Assert.Single(upgraded.Page(3)).Expression);
        var book = new ExpressionBook(upgraded, () => _rules, _clock);
        Assert.Empty(book.Lookup("not opted"));
        book.Save("复现", "reproduce");
        using (var stamp = upgraded.Connection.CreateCommand())
        {
            stamp.CommandText = "PRAGMA user_version = 17;";
            stamp.ExecuteNonQuery();
        }
        using var reopened = EntryStore.Open(_db.FilePath);
        Assert.Single(reopened.Find(new HistoryFilter { Expressions = ExpressionFilter.All }, 10));
    }
}
