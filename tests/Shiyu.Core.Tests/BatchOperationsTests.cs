using Shiyu.Core;

namespace Shiyu.Core.Tests;

/// <summary>
/// 10WH：历史窗口多选动作的批量写入口。逐条公开方法保持原样；批量方法必须与逐条等价、
/// 整批一个事务、最多广播一次、失败整批回滚且不广播。
/// </summary>
public class BatchOperationsTests
{
    private static readonly DateTimeOffset Noon = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    private static EntryStore Seed(TempDatabase database, int count, string prefix = "row")
    {
        var store = EntryStore.Open(database.FilePath);
        store.AppendMany(Enumerable.Range(0, count)
            .Select(index => new NewEntry($"{prefix} {index:D3}", "fixture", Noon.AddSeconds(-index))));
        return store;
    }

    private static List<long> Ids(EntryStore store, int count)
        => store.Page(count).Select(entry => entry.Id).ToList();

    [Fact]
    public void Batch_marker_edits_match_the_per_item_loop_field_for_field()
    {
        using var single = new TempDatabase();
        using var batched = new TempDatabase();
        using var one = Seed(single, 20);
        using var many = Seed(batched, 20);
        var oneIds = Ids(one, 20);
        var manyIds = Ids(many, 20);

        foreach (var id in oneIds)
        {
            one.SetFavorite(id, true);
            one.SetPinned(id, id % 2 == 0);
            one.SetNote(id, "  memo  ");
            one.BumpUse(id);
            one.BumpUse(id);
        }

        var groupOne = one.CreateGroup("甲");
        var groupMany = many.CreateGroup("甲");
        foreach (var id in oneIds)
        {
            one.SetEntryGroup(id, groupOne);
        }

        // Two calls on purpose: BumpUseMany adds once per id per call, like two
        // BumpUse calls do, and a duplicate id inside one call still counts once.
        Assert.Equal(20, many.SetFavoriteMany(manyIds, true));
        Assert.Equal(10, many.SetPinnedMany(manyIds.Where(id => id % 2 == 0).ToList(), true));
        Assert.Equal(20, many.SetNoteMany(manyIds, "  memo  "));
        Assert.Equal(20, many.BumpUseMany(manyIds));
        Assert.Equal(20, many.BumpUseMany([.. manyIds, manyIds[0], 999_999]));
        Assert.Equal(20, many.SetEntryGroupMany(manyIds, groupMany));

        var oneRows = one.Page(30).OrderBy(entry => entry.Id).ToList();
        var manyRows = many.Page(30).OrderBy(entry => entry.Id).ToList();
        Assert.Equal(20, oneRows.Count);
        Assert.Equal(oneRows.Count, manyRows.Count);
        for (var i = 0; i < oneRows.Count; i++)
        {
            Assert.Equal(oneRows[i].Id, manyRows[i].Id);
            Assert.Equal(oneRows[i].Favorite, manyRows[i].Favorite);
            Assert.Equal(oneRows[i].IsPinned, manyRows[i].IsPinned);
            Assert.Equal(oneRows[i].Note, manyRows[i].Note);
            Assert.Equal(oneRows[i].UseCount, manyRows[i].UseCount);
            Assert.Equal(oneRows[i].GroupId, manyRows[i].GroupId);
        }
    }

    [Fact]
    public void Marker_batches_ignore_vanished_ids_and_report_affected_rows()
    {
        using var database = new TempDatabase();
        using var store = Seed(database, 5);
        var ids = Ids(store, 5);
        var group = store.CreateGroup("组");

        // One live id and one that never existed: only the live row moves.
        Assert.Equal(1, store.SetFavoriteMany([ids[0], 424_242], true));
        Assert.Equal(1, store.SetPinnedMany([ids[1], 424_242], true));
        Assert.Equal(1, store.SetNoteMany([ids[2], 424_242], "note"));
        Assert.Equal(1, store.BumpUseMany([ids[3], 424_242]));
        Assert.Equal(1, store.SetEntryGroupMany([ids[4], 424_242], group));
        Assert.Equal(0, store.SetFavoriteMany([424_242], true));
        Assert.Equal(0, store.SetNoteMany([], "anything"));
        Assert.Equal(0, store.SetEntryGroupMany([], null));

        var rows = store.Page(10).ToDictionary(entry => entry.Id);
        Assert.True(rows[ids[0]].Favorite);
        Assert.True(rows[ids[1]].IsPinned);
        Assert.Equal("note", rows[ids[2]].Note);
        Assert.Equal(1, rows[ids[3]].UseCount);
        Assert.Equal(group, rows[ids[4]].GroupId);
        Assert.False(rows[ids[1]].Favorite);
    }

    [Fact]
    public void Batch_marker_edits_trim_notes_and_clear_them_with_null_or_blank()
    {
        using var database = new TempDatabase();
        using var store = Seed(database, 3);
        var ids = Ids(store, 3);

        Assert.Equal(3, store.SetNoteMany(ids, "  shared  "));
        Assert.All(store.Page(10), entry => Assert.Equal("shared", entry.Note));

        Assert.Equal(3, store.SetNoteMany(ids, "   "));
        Assert.All(store.Page(10), entry => Assert.Null(entry.Note));

        store.SetNoteMany(ids, "again");
        Assert.Equal(3, store.SetNoteMany(ids, null));
        Assert.All(store.Page(10), entry => Assert.Null(entry.Note));

        Assert.Equal(3, store.SetEntryGroupMany(ids, null));
        Assert.All(store.Page(10), entry => Assert.Null(entry.GroupId));
    }

    [Fact]
    public void Tag_batches_trim_create_once_and_only_count_new_links()
    {
        using var database = new TempDatabase();
        using var store = Seed(database, 6);
        var ids = Ids(store, 6);

        store.AddTag(ids[0], "Work");
        var raised = 0;
        store.Changed += () => raised++;

        // "work" is the same tag as "Work" (case-insensitive): only the five
        // missing links are new, and the existing one is not double counted.
        Assert.Equal(5, store.AddTagMany(ids, "  work  "));
        Assert.Equal(1, raised);
        Assert.Single(store.AllTags());
        Assert.All(ids, id => Assert.Equal(["Work"], store.TagsOf(id)));

        // Calling it again adds nothing and keeps one tag row.
        Assert.Equal(0, store.AddTagMany(ids, "work"));
        Assert.Equal(2, raised);
        Assert.Single(store.AllTags());

        // Removed from the named rows only; the tag survives because the rest still carry it.
        var removed = store.RemoveTagMany([ids[0], ids[1], 424_242], "work");
        Assert.Equal(2, removed);
        Assert.Equal(3, raised);
        Assert.Empty(store.TagsOf(ids[0]));
        Assert.Empty(store.TagsOf(ids[1]));
        Assert.Equal(["Work"], store.TagsOf(ids[2]));
        Assert.Equal(["Work"], store.AllTags());

        // Removing the last links leaves the tag row itself in the table but
        // invisible to AllTags, exactly as RemoveTag does per item.
        Assert.Equal(4, store.RemoveTagMany(ids.Skip(2).ToList(), "Work"));
        Assert.Empty(store.AllTags());
        Assert.Equal(0, store.RemoveTagMany(ids, "Work"));
        Assert.Equal(0, store.RemoveTagMany(ids, "   "));
        Assert.Equal(0, store.AddTagMany(ids, "   "));
    }

    [Fact]
    public void Tag_batches_ignore_unknown_ids_without_minting_an_orphan_tag()
    {
        using var database = new TempDatabase();
        using var store = Seed(database, 2);
        var ids = Ids(store, 2);

        // An id that no longer exists neither links nor creates the tag word.
        Assert.Equal(0, store.AddTagMany([424_242], "ghost"));
        Assert.Empty(store.AllTags());
        Assert.Equal(0, store.RemoveTagMany([424_242], "ghost"));

        // Mixed live and dead ids: the live ones get the tag.
        Assert.Equal(2, store.AddTagMany([ids[0], ids[1], 424_242], "kept"));
        Assert.All(ids, id => Assert.Equal(["kept"], store.TagsOf(id)));
        Assert.Equal(0, store.AddTagMany([], "kept"));
        Assert.Equal(0, store.RemoveTagMany([], "kept"));
    }

    [Fact]
    public void Each_batch_edit_broadcasts_Changed_exactly_once_for_twenty_rows()
    {
        using var database = new TempDatabase();
        using var store = Seed(database, 20);
        var ids = Ids(store, 20);
        var group = store.CreateGroup("组");

        var raised = 0;
        store.Changed += () => raised++;

        store.SetFavoriteMany(ids, true);
        Assert.Equal(1, raised);
        store.SetPinnedMany(ids, true);
        Assert.Equal(2, raised);
        store.SetNoteMany(ids, "batch note");
        Assert.Equal(3, raised);
        store.BumpUseMany(ids);
        Assert.Equal(4, raised);
        store.SetEntryGroupMany(ids, group);
        Assert.Equal(5, raised);
        store.AddTagMany(ids, "batch");
        Assert.Equal(6, raised);
        store.RemoveTagMany(ids, "batch");
        Assert.Equal(7, raised);
        Assert.Equal(20, store.DeleteMany(ids));
        Assert.Equal(8, raised);
    }

    [Fact]
    public void A_batch_that_fails_midway_rolls_back_and_broadcasts_nothing()
    {
        using var database = new TempDatabase();
        using var store = Seed(database, 6);
        var ids = Ids(store, 6);
        var raised = 0;
        store.Changed += () => raised++;

        // group_id has a foreign key to groups: a missing group makes SQLite
        // reject the update. Nothing of the batch may land, and no broadcast
        // may describe a state a rollback then un-happens.
        Assert.ThrowsAny<Microsoft.Data.Sqlite.SqliteException>(
            () => store.SetEntryGroupMany(ids, 987_654));
        Assert.Equal(0, raised);
        Assert.All(store.Page(10), entry => Assert.Null(entry.GroupId));

        // Same story inside an explicit outer transaction: a later throw rolls
        // the whole batch back.
        Assert.Throws<InvalidOperationException>(() => store.RunInTransaction(() =>
        {
            store.SetFavoriteMany(ids, true);
            store.AddTagMany(ids, "rolled back");
            throw new InvalidOperationException("boom");
        }));
        Assert.Equal(0, raised);
        Assert.All(store.Page(10), entry => Assert.False(entry.Favorite));
        Assert.Empty(store.AllTags());

        // And the store still accepts writes afterwards.
        Assert.Equal(6, store.SetFavoriteMany(ids, true));
        Assert.Equal(1, raised);
        Assert.All(store.Page(10), entry => Assert.True(entry.Favorite));
    }

    [Fact]
    public void DeleteMany_spares_protected_rows_and_keeps_fts_tags_and_blobs_in_step()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var plain = store.Append("plain deletable sentence", "fixture", Noon).Id;
        var starred = store.Append("starred survivor sentence", "fixture", Noon.AddSeconds(1)).Id;
        var pinned = store.Append("pinned survivor sentence", "fixture", Noon.AddSeconds(2)).Id;
        var other = store.Append("untouched other sentence", "fixture", Noon.AddSeconds(3)).Id;
        store.SetFavorite(starred, true);
        store.SetPinned(pinned, true);
        var group = store.CreateGroup("keep");
        foreach (var id in new[] { plain, starred, pinned })
        {
            store.AddTag(id, "tagged");
            store.SetEntryGroup(id, group);
        }

        var image = store.AppendImage("deletable image", [1, 2, 3], "C:\\nowhere\\img.png", "fixture", Noon.AddSeconds(4));
        store.AddTag(image.Id, "tagged");
        var removed = store.DeleteMany(
            [plain, starred, pinned, image.Id, 424_242],
            keepFavorites: true, keepPinned: true);

        Assert.Equal(2, removed); // plain + image; other is not in the selection
        Assert.Null(store.Get(plain));
        Assert.Null(store.Get(image.Id));
        Assert.NotNull(store.Get(starred));
        Assert.NotNull(store.Get(pinned));
        Assert.NotNull(store.Get(other));
        Assert.Equal(3, store.Count());

        // FTS follows the DELETE trigger: the removed words find nothing, the
        // survivors stay searchable, and the untouched row keeps its text.
        Assert.Empty(store.Search("deletable", limit: 10));
        Assert.Empty(store.Search("plain", limit: 10));
        Assert.Single(store.Search("starred survivor", limit: 10));
        Assert.Single(store.Search("pinned survivor", limit: 10));
        Assert.Single(store.Search("untouched other", limit: 10));

        // entry_tags cascaded with the rows; the survivors keep their links.
        Assert.Empty(store.TagsOf(plain));
        Assert.Equal(["tagged"], store.TagsOf(starred));
        Assert.Equal(["tagged"], store.TagsOf(pinned));

        // Blob side table cascaded too.
        Assert.Empty(store.BlobsOf([image.Id]));
    }

    [Fact]
    public void DeleteMany_without_protection_removes_the_whole_selection()
    {
        using var database = new TempDatabase();
        using var store = Seed(database, 8);
        var ids = Ids(store, 8);
        store.SetFavorite(ids[0], true);
        store.SetPinned(ids[1], true);

        Assert.Equal(8, store.DeleteMany([.. ids, 424_242]));
        Assert.Equal(0, store.Count());
        Assert.Equal(0, store.CountMatching(HistoryFilter.None));
        Assert.Equal(0, store.DeleteMany(ids));
        Assert.Equal(0, store.DeleteMany([]));
    }

    [Fact]
    public void DeleteMany_unlinks_translations_instead_of_deleting_them()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var source = store.Append("来源句子", "fixture", Noon);
        var translation = store.AppendTranslation("translated", "fixture", Noon.AddSeconds(1), source.Id);

        Assert.Equal(1, store.DeleteMany([source.Id]));

        // The link is a reference, not a leash: deleting the source leaves the
        // translation standing, merely unlinked (ON DELETE SET NULL).
        var survivor = store.Get(translation.Id);
        Assert.NotNull(survivor);
        Assert.Null(survivor!.TranslatedFrom);
    }

    [Fact]
    public void Translation_log_batch_delete_reports_only_the_rows_it_actually_removed()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        for (var i = 0; i < 6; i++)
        {
            store.LogTranslation($"原文{i}", $"译文{i}", TranslationOrigin.Panel, "标准", Noon.AddMinutes(i));
        }

        var records = store.TranslationLog();
        var gone = records.Where(record => record.Translated is "译文1" or "译文3" or "译文5").ToList();
        var vocabulary = records.Single(record => record.Translated == "译文4");
        store.SetVocabulary(vocabulary.Id, new VocabularyWord("word", null, "释义", null, []));

        var logChanges = 0;
        store.TranslationLogChanged += () => logChanges++;

        // Vocabulary rows are deleted by id just like DeleteTranslationRecord
        // does — the batch method deliberately adds no extra filter.
        var ids = new List<long> { gone[0].Id, vocabulary.Id, gone[1].Id, gone[2].Id, 987_654 };
        var deleted = store.DeleteTranslationLogMany(ids);

        Assert.Equal([gone[0].Id, vocabulary.Id, gone[1].Id, gone[2].Id], deleted);
        Assert.Equal(1, logChanges);
        Assert.Equal(["译文2", "译文0"], store.TranslationLog().Select(record => record.Translated));
        Assert.Equal(0, store.CountTranslationLog(vocabularyOnly: true));

        // Calling again with ids that are already gone deletes nothing and says so.
        Assert.Empty(store.DeleteTranslationLogMany(ids));
        Assert.Equal(1, logChanges);
        Assert.Empty(store.DeleteTranslationLogMany([]));
        Assert.Equal(["译文2", "译文0"], store.TranslationLog().Select(record => record.Translated));
    }

    [Fact]
    public void Translation_log_batch_delete_keeps_unselected_records_and_can_be_undone()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        for (var i = 0; i < 4; i++)
        {
            store.LogTranslation($"原文{i}", $"译文{i}", TranslationOrigin.Panel, "标准", Noon.AddMinutes(i));
        }

        var before = store.TranslationLog();
        var chosen = before.Where(record => record.Translated is "译文0" or "译文2").ToList();
        var deleted = store.DeleteTranslationLogMany(chosen.Select(record => record.Id).ToList());
        Assert.Equal(chosen.Select(record => record.Id), deleted);
        Assert.Equal(["译文3", "译文1"], store.TranslationLog().Select(record => record.Translated));

        // Restore puts the exact same records back at their old positions.
        Assert.Equal(2, store.RestoreTranslationRecords(chosen));
        Assert.Equal(before.Select(record => record.Translated), store.TranslationLog().Select(record => record.Translated));
    }

    [Fact]
    public void Forgetting_many_removes_exactly_those_rows_and_keeps_the_rest_in_order()
    {
        using var database = new TempDatabase();
        using var store = Seed(database, 30);
        var browser = new HistoryBrowser(store, pageSize: 10);
        browser.Reset();
        browser.LoadMore();
        browser.LoadMore();
        Assert.Equal(30, browser.Loaded.Count);
        var original = browser.Loaded.Select(entry => entry.Id).ToList();

        var doomed = new[] { original[0], original[7], original[18], original[29] };
        var expected = original.Where(id => !doomed.Contains(id)).ToList();
        browser.ForgetMany(doomed);

        Assert.Equal(expected, browser.Loaded.Select(entry => entry.Id));
        browser.ForgetMany([]);
        Assert.Equal(expected, browser.Loaded.Select(entry => entry.Id));
        browser.ForgetMany([424_242]);
        Assert.Equal(expected, browser.Loaded.Select(entry => entry.Id));
    }

    [Fact]
    public void Forgetting_many_matches_calling_forget_once_per_id()
    {
        using var database = new TempDatabase();
        using var store = Seed(database, 40);
        var one = new HistoryBrowser(store, pageSize: 20);
        var many = new HistoryBrowser(store, pageSize: 20);
        one.Reset();
        many.Reset();
        var ids = one.Loaded.Select(entry => entry.Id).Where((_, index) => index % 3 != 0).ToList();

        foreach (var id in ids)
        {
            one.Forget(id);
        }

        many.ForgetMany(ids);
        Assert.Equal(one.Loaded.Select(entry => entry.Id), many.Loaded.Select(entry => entry.Id));
    }

    [Fact]
    public void ImportMany_restores_a_deleted_selection_in_one_transaction_and_one_broadcast()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var group = store.CreateGroup("恢复组");
        var original = store.Append("带格式的原文", "fixture", Noon, html: "<b>带格式的原文</b>");
        store.SetNote(original.Id, "备注");
        store.SetFavorite(original.Id, true);
        store.AddTag(original.Id, "标签甲");
        store.SetEntryGroup(original.Id, group);
        var second = store.Append("第二条", "fixture", Noon.AddSeconds(1));

        var groupName = store.Groups().Single(entry => entry.Id == group).Name;
        var snapshot = new List<(Entry Entry, string? Group)>
        {
            (store.Get(original.Id)!, groupName),
            (store.Get(second.Id)!, null),
        };
        store.DeleteMany([original.Id, second.Id]);
        Assert.Equal(0, store.Count());

        var raised = 0;
        store.Changed += () => raised++;
        Assert.Equal(2, store.ImportMany(snapshot));
        Assert.Equal(1, raised);

        var restored = store.Page(10).ToDictionary(entry => entry.Text);
        Assert.Equal(2, restored.Count);
        var first = restored["带格式的原文"];
        Assert.True(first.Favorite);
        Assert.Equal("备注", first.Note);
        Assert.Equal(group, first.GroupId);
        Assert.Equal(["标签甲"], first.Tags);
        Assert.Equal("<b>带格式的原文</b>", store.Get(first.Id)!.Html);
        Assert.Equal("fixture", first.SourceApp);
        Assert.Contains(store.Search("带格式", limit: 10), entry => entry.Id == first.Id);
        Assert.Null(restored["第二条"].GroupId);
    }

    [Fact]
    public void ImportMany_rejects_the_whole_batch_when_an_item_fails()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var raised = 0;
        store.Changed += () => raised++;

        // A null text cannot be bound for the NOT NULL column, so the second
        // row fails mid-batch. Nothing from the failed batch may land, and no
        // broadcast may fire.
        var bad = new List<(Entry Entry, string? Group)>
        {
            (new Entry(0, "good one", "fixture", Noon), null),
            (new Entry(0, null!, "fixture", Noon.AddSeconds(1)), null),
        };
        Assert.ThrowsAny<Exception>(() => store.ImportMany(bad));
        Assert.Equal(0, raised);
        Assert.Equal(0, store.Count());
    }
}
