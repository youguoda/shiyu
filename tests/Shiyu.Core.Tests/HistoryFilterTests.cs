using Shiyu.Core;

namespace Shiyu.Core.Tests;

public class HistoryFilterTests
{
    private static readonly DateTimeOffset Noon =
        new(2026, 9, 22, 12, 0, 0, TimeSpan.Zero);

    private static EntryStore Seeded(TempDatabase database)
    {
        var store = EntryStore.Open(database.FilePath);
        store.Append("a note from last month", "notepad", Noon.AddDays(-32));
        store.Append("a note from last week", "notepad", Noon.AddDays(-6));
        store.Append("a note from today", "notepad", Noon);
        store.AppendImage("图片 800×600", [1], "C:/nowhere/old.png", "snipping", Noon.AddDays(-6));
        store.AppendImage("图片 640×480", [2], "C:/nowhere/new.png", "snipping", Noon);
        return store;
    }

    [Fact]
    public void An_empty_filter_returns_everything()
    {
        using var database = new TempDatabase();
        using var store = Seeded(database);

        Assert.Equal(5, store.Find(HistoryFilter.None, limit: 50).Count);
    }

    [Fact]
    public void Filtering_by_type_narrows_to_that_type()
    {
        using var database = new TempDatabase();
        using var store = Seeded(database);

        var images = store.Find(new HistoryFilter { Kind = EntryKind.Image }, limit: 50);

        Assert.Equal(2, images.Count);
        Assert.All(images, entry => Assert.Equal(EntryKind.Image, entry.Kind));
    }

    [Fact]
    public void Filtering_by_date_range_excludes_both_sides()
    {
        using var database = new TempDatabase();
        using var store = Seeded(database);

        var lastWeek = store.Find(
            new HistoryFilter { From = Noon.AddDays(-7), To = Noon.AddDays(-1) },
            limit: 50);

        Assert.Equal(2, lastWeek.Count);
        Assert.All(lastWeek, entry => Assert.InRange(entry.CreatedAt, Noon.AddDays(-7), Noon.AddDays(-1)));
    }

    [Fact]
    public void A_keyword_and_a_date_range_narrow_together()
    {
        using var database = new TempDatabase();
        using var store = Seeded(database);

        var found = store.Find(
            new HistoryFilter { Query = "note", From = Noon.AddDays(-7) },
            limit: 50);

        // Combining has to narrow the whole history — not just whatever the
        // keyword happened to return first.
        Assert.Equal(2, found.Count);
        Assert.All(found, entry => Assert.Contains("note", entry.Text));
    }

    [Fact]
    public void That_image_from_last_week_is_findable_with_type_and_date_together()
    {
        using var database = new TempDatabase();
        using var store = Seeded(database);

        var found = store.Find(
            new HistoryFilter
            {
                Kind = EntryKind.Image,
                From = Noon.AddDays(-7),
                To = Noon.AddDays(-1),
            },
            limit: 50);

        var entry = Assert.Single(found);
        Assert.Equal("图片 800×600", entry.Text);
    }

    [Fact]
    public void Wildcards_in_a_filtered_query_are_still_taken_literally()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        store.Append("100% done", "test", Noon);
        store.Append("nothing alike", "test", Noon);

        var found = store.Find(new HistoryFilter { Query = "100%" }, limit: 50);

        // An unescaped "%" here would quietly return the whole history.
        var entry = Assert.Single(found);
        Assert.Equal("100% done", entry.Text);
    }

    [Fact]
    public void All_keywords_must_match_the_same_entry_across_body_note_source_and_ocr()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var text = store.Append("Project Atlas", "Code", Noon);
        store.SetNote(text.Id, "设计 复核");
        var image = store.AppendImage("截图", [1], "fake.png", "Code", Noon.AddSeconds(1));
        store.SetOcrText(image.Id, "Atlas 设计稿");
        store.Append("Project Atlas", "Code", Noon.AddSeconds(2));
        store.Append("Atlas 设计", "mail", Noon.AddSeconds(3));

        var query = new HistoryFilter { Query = "  设计  atlas CODE " };
        Assert.Equal([image.Id, text.Id], store.Find(query, 10).Select(item => item.Id));
        Assert.Equal(2, store.CountMatching(query));
        var imagesOnly = query with { Kind = EntryKind.Image };
        Assert.Equal(image.Id, Assert.Single(store.Find(imagesOnly, 10)).Id);
        Assert.Equal(1, store.CountMatching(imagesOnly));
        Assert.Empty(store.Find(query with { Query = "设计 mail Code" }, 10));
    }

    [Fact]
    public void Literal_phrases_and_special_characters_do_not_turn_into_query_operators()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var first = store.Append("a_b 100% rate limit", "mail", Noon);
        store.Append("aXb 1000 limit per rate", "mail", Noon);
        Assert.Equal(2, store.CountMatching(new HistoryFilter { Query = "rate limit" }));
        foreach (var term in new[] { "\"rate limit\"", "a_b 100%", "_ %", "100% mail" })
            Assert.Equal(first.Id, Assert.Single(store.Find(new HistoryFilter { Query = term }, 10)).Id);
    }

    [Fact]
    public void Exact_text_follows_pinned_entries_and_cursor_paging_survives_removal_of_the_boundary()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var exact = store.Append("BETA-17", "test", Noon);
        var recent = store.Append("beta-170", "test", Noon.AddDays(2));
        var pinned = store.Append("release beta-17", "test", Noon.AddDays(1));
        store.SetPinned(pinned.Id, true);
        var query = new HistoryFilter { Query = "beta-17" };
        var first = store.Find(query, 2);
        Assert.Equal([pinned.Id, exact.Id], first.Select(row => row.Id));
        Assert.Equal([pinned.Id, recent.Id, exact.Id], store.Find(HistoryFilter.None, 10).Select(row => row.Id));
        var cursor = PageCursor.Of(first[^1]);
        store.Delete(exact.Id);
        Assert.Equal(recent.Id, Assert.Single(store.Find(query, 2, cursor)).Id);
    }

    [Fact]
    public void Search_snippets_explain_cross_field_hits_without_replacing_the_original()
    {
        var entry = new Entry(1, "请在周五前提交", "ms-Teams", Noon) { Note = "客户验收" };
        var hits = HistoryQuery.Parse("客户 周五 teams")!.Highlights(entry);
        Assert.Equal(["备注", "正文", "来源"], hits.Select(hit => hit.Field));
        Assert.Equal(["客户", "周五", "Teams"], hits.Select(hit => hit.Value));
        Assert.Equal("请在周五前提交", entry.Text);
    }

    [Fact]
    public void Ocr_excerpt_reaches_a_late_match_and_preserves_unicode_boundaries()
    {
        var entry = new Entry(1, "图片", null, Noon)
        {
            Kind = EntryKind.Image, OcrText = new string('图', 550) + "😀" + "12345" + "验收" + "\r\n已完成",
        };
        var hit = Assert.Single(HistoryQuery.Parse("验收")!.Highlights(entry));
        Assert.Equal("图中文字", hit.Field);
        Assert.Equal("验收", hit.Value);
        Assert.StartsWith("…", hit.Before);
        Assert.Contains("已完成", hit.After);
        Assert.DoesNotContain('\n', hit.After);
        Assert.DoesNotContain('\r', hit.After);
        Assert.Equal(hit.Before, System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(hit.Before)));
    }

    [Fact]
    public void Two_unicode_characters_do_not_require_a_trigram()
    {
        using var database = new TempDatabase();
        using var store = Seeded(database);
        var target = store.Append("sample 😀图", "fixture", Noon);
        Assert.Equal(target.Id, Assert.Single(store.Find(new HistoryFilter { Query = "😀图" }, 10)).Id);
    }

    [Fact]
    public void A_filter_that_matches_nothing_returns_nothing()
    {
        using var database = new TempDatabase();
        using var store = Seeded(database);

        Assert.Empty(store.Find(new HistoryFilter { Query = "nowhere to be found" }, limit: 50));
    }

    [Fact]
    public void Results_stay_newest_first_however_they_were_narrowed()
    {
        using var database = new TempDatabase();
        using var store = Seeded(database);

        var found = store.Find(new HistoryFilter { Query = "note" }, limit: 50);

        Assert.Equal(
            new[] { "a note from today", "a note from last week", "a note from last month" },
            found.Select(entry => entry.Text));
    }

    [Fact]
    public void A_filter_with_nothing_set_reports_itself_as_empty()
    {
        Assert.True(HistoryFilter.None.IsEmpty);
        Assert.True(new HistoryFilter { Query = "   " }.IsEmpty);
        Assert.False(new HistoryFilter { Kind = EntryKind.Image }.IsEmpty);
    }
}
