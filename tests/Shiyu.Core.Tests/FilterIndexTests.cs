using Shiyu.Core;

namespace Shiyu.Core.Tests;

/// <summary>
/// 10WH：筛选/查词路径的增量索引（见 docs/10wh/filter-indexes.md）。
/// 收藏、子类型、类型筛选以前全扫 idx_entries_order 或全表 COUNT；翻译记录的
/// LatestTranslationId/InVocabulary/RemoveFromVocabulary 以前全表扫。这些测试钉住：
///  - 查询计划真的走新索引（且不再 SCAN 全表 / 不再 TEMP B-TREE）；
///  - 结果与语义不变（排序、游标、大小写、JSON 形状、NULL）；
///  - 被 0.18.6 标成 18 的库与旧库重开时幂等补建，v11 夹具升级后含新索引。
/// </summary>
public class FilterIndexTests
{
    private static readonly DateTimeOffset Noon = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    private const string NewIndexNames =
        "'idx_entries_favorite','idx_entries_subtype','idx_entries_kind','idx_entries_kind_created'," +
        "'idx_translation_log_original','idx_translation_log_vocab'";

    private static List<string> Plan(EntryStore store, string sql)
    {
        using var command = store.Connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        using var reader = command.ExecuteReader();
        var steps = new List<string>();
        while (reader.Read())
        {
            steps.Add(reader.GetString(3));
        }

        return steps;
    }

    private static long Scalar(EntryStore store, string sql)
    {
        using var command = store.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private const string Narrow =
        "id, text, source_app, created_at, kind, original_path, pinned, sub_type, files, favorite, note, use_count, group_id, " +
        "translated_from, image_width, image_height, ocr_text, expression_original, expression_app, expression_term";
    private const string Tags =
        "(SELECT group_concat(t.name, char(31)) FROM tags t JOIN entry_tags et ON et.tag_id = t.id WHERE et.entry_id = entries.id)";
    private const string Order = "ORDER BY pinned DESC, created_at DESC, id DESC LIMIT 100";

    private static string FindSql(string where) => $"SELECT {Narrow}, {Tags} FROM entries WHERE {where} {Order};";

    [Fact]
    public void Filter_queries_read_through_the_new_indexes_without_table_scans_or_sorts()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        store.Append("https://example.com", "test", Noon);
        store.Append("plain", "test", Noon.AddSeconds(1));
        store.AppendImage("图片", [1], "C:/x.png", "test", Noon.AddSeconds(2));

        var favoriteFind = Plan(store, FindSql("favorite = 1"));
        Assert.Contains(favoriteFind, step => step.Contains("idx_entries_favorite", StringComparison.Ordinal));
        Assert.DoesNotContain(favoriteFind, step => step.Trim() == "SCAN entries");
        Assert.DoesNotContain(favoriteFind, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));

        var favoriteCount = Plan(store, "SELECT COUNT(*) FROM entries WHERE favorite = 1;");
        Assert.Contains(favoriteCount, step => step.Contains("COVERING INDEX idx_entries_favorite", StringComparison.Ordinal));
        Assert.DoesNotContain(favoriteCount, step => step.Trim() == "SCAN entries");

        var linkFind = Plan(store, FindSql("sub_type = $subtype"));
        Assert.Contains(linkFind, step => step.Contains("idx_entries_subtype", StringComparison.Ordinal));
        Assert.DoesNotContain(linkFind, step => step.Trim() == "SCAN entries");
        Assert.DoesNotContain(linkFind, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));

        var linkCount = Plan(store, "SELECT COUNT(*) FROM entries WHERE sub_type = $subtype;");
        Assert.Contains(linkCount, step => step.Contains("COVERING INDEX idx_entries_subtype", StringComparison.Ordinal));
        Assert.DoesNotContain(linkCount, step => step.Trim() == "SCAN entries");

        // 路径筛选是 IN 两个值：索引定位后只对命中的少数行合并排序（TEMP B-TREE 只排命中集）。
        var pathFind = Plan(store, FindSql("sub_type IN ('LocalPath', 'UncPath')"));
        Assert.Contains(pathFind, step => step.Contains("idx_entries_subtype", StringComparison.Ordinal));
        Assert.DoesNotContain(pathFind, step => step.Trim() == "SCAN entries");

        var pathCount = Plan(store, "SELECT COUNT(*) FROM entries WHERE sub_type IN ('LocalPath', 'UncPath');");
        Assert.Contains(pathCount, step => step.Contains("COVERING INDEX idx_entries_subtype", StringComparison.Ordinal));
        Assert.DoesNotContain(pathCount, step => step.Trim() == "SCAN entries");

        foreach (var kind in new[] { 0, 1, 2 })
        {
            var find = Plan(store, FindSql($"kind = {kind}"));
            Assert.Contains(find, step => step.Contains("idx_entries_kind", StringComparison.Ordinal));
            Assert.DoesNotContain(find, step => step.Trim() == "SCAN entries");

            var count = Plan(store, $"SELECT COUNT(*) FROM entries WHERE kind = {kind};");
            Assert.Contains(count, step => step.Contains("idx_entries_kind_created", StringComparison.Ordinal));
            Assert.DoesNotContain(count, step => step.Trim() == "SCAN entries");
        }

        // 图片维护扫描不再排序（否则 kind 前缀夹着 pinned 的那条索引会让它们变慢）。
        var awaiting = Plan(store, """
            SELECT id, original_path FROM entries
            WHERE kind = 1 AND ocr_text IS NULL AND original_path IS NOT NULL
            ORDER BY created_at DESC, id DESC LIMIT 200;
            """);
        Assert.Contains(awaiting, step => step.Contains("idx_entries_kind_created", StringComparison.Ordinal));
        Assert.DoesNotContain(awaiting, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));

        var between = Plan(store, $"""
            SELECT {Narrow}, {Tags} FROM entries
            WHERE kind = 1 AND original_path IS NOT NULL AND created_at BETWEEN 0 AND 2000000000000
              AND NOT (0);
            """);
        Assert.Contains(between, step => step.Contains("idx_entries_kind_created (kind=? AND created_at>? AND created_at<?)", StringComparison.Ordinal));

        // 翻译记录：LatestTranslationId 走 original 索引；生词查询走部分索引。
        var latest = Plan(store, """
            SELECT id FROM translation_log WHERE original = $original
            ORDER BY created_at DESC, id DESC LIMIT 1;
            """);
        Assert.Contains(latest, step => step.Contains("COVERING INDEX idx_translation_log_original", StringComparison.Ordinal));
        Assert.DoesNotContain(latest, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));
        Assert.DoesNotContain(latest, step => step.Trim() == "SCAN translation_log");

        var inVocabulary = Plan(store, """
            SELECT 1 FROM translation_log
            WHERE vocabulary IS NOT NULL AND json_extract(vocabulary, '$.Headword') = $headword LIMIT 1;
            """);
        // 小表上计划器可能扫部分索引、大表上则按表达式定位；两种都只碰 vocabulary 非空的小索引。
        Assert.Contains(inVocabulary, step => step.Contains("idx_translation_log_vocab", StringComparison.Ordinal));
        Assert.DoesNotContain(inVocabulary, step => step.Trim() == "SCAN translation_log");
        Assert.DoesNotContain(inVocabulary, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));

        var countVocabulary = Plan(store, "SELECT COUNT(*) FROM translation_log WHERE vocabulary IS NOT NULL;");
        // 部分索引的 WHERE 列不在索引键里：计划器扫的是只装非空行的小索引，不是全表。
        Assert.Contains(countVocabulary, step => step.Contains("idx_translation_log_vocab", StringComparison.Ordinal));
        Assert.DoesNotContain(countVocabulary, step => step.Trim() == "SCAN translation_log");

        var remove = Plan(store, """
            UPDATE translation_log SET vocabulary = NULL
            WHERE vocabulary IS NOT NULL AND json_extract(vocabulary, '$.Headword') = $headword;
            """);
        Assert.Contains(remove, step => step.Contains("idx_translation_log_vocab", StringComparison.Ordinal));
        Assert.DoesNotContain(remove, step => step.Trim() == "SCAN translation_log");
    }

    [Fact]
    public void Filters_return_the_same_rows_and_order_with_the_new_indexes()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var older = store.Append("https://older.example", "test", Noon.AddDays(-2));
        var newer = store.Append("https://newer.example", "test", Noon);
        var pinned = store.Append("https://pinned.example", "test", Noon.AddDays(-1));
        store.SetPinned(pinned.Id, true);
        var path = store.Append("C:\\Users\\me\\file.txt", "test", Noon.AddSeconds(5));
        var unc = store.Append("\\\\server\\share\\doc.txt", "test", Noon.AddSeconds(6));
        var color = store.Append("#ff00aa", "test", Noon.AddSeconds(7));
        var image = store.AppendImage("图片", [1], "C:/x.png", "test", Noon.AddSeconds(8));
        var file = store.AppendFiles(["C:\\a.txt"], "test", Noon.AddSeconds(9));
        store.SetFavorite(image.Id, true);
        store.SetFavorite(older.Id, true);
        store.SetFavorite(path.Id, true);

        // 置顶在前，其余按 created_at DESC, id DESC。
        Assert.Equal([pinned.Id, newer.Id, older.Id],
            store.Find(new HistoryFilter { Subtype = EntrySubtype.Link }, 50).Select(e => e.Id));
        Assert.Equal([image.Id, path.Id, older.Id],
            store.Find(new HistoryFilter { Favorite = true }, 50).Select(e => e.Id));
        Assert.Equal([older.Id],
            store.Find(new HistoryFilter { Subtype = EntrySubtype.Link, Favorite = true }, 50).Select(e => e.Id));
        Assert.Equal([unc.Id, path.Id],
            store.Find(new HistoryFilter { Subtype = EntrySubtype.LocalPath }, 50).Select(e => e.Id));
        Assert.Equal([color.Id],
            store.Find(new HistoryFilter { Subtype = EntrySubtype.Color }, 50).Select(e => e.Id));
        Assert.Equal([file.Id], store.Find(new HistoryFilter { Kind = EntryKind.Files }, 50).Select(e => e.Id));
        Assert.Equal([image.Id], store.Find(new HistoryFilter { Kind = EntryKind.Image }, 50).Select(e => e.Id));
        Assert.Equal([pinned.Id, color.Id, unc.Id, path.Id, newer.Id, older.Id],
            store.Find(new HistoryFilter { Kind = EntryKind.Text }, 50).Select(e => e.Id));

        // 列表与计数同口径。
        Assert.Equal(3, store.CountMatching(new HistoryFilter { Favorite = true }));
        Assert.Equal(3, store.CountMatching(new HistoryFilter { Subtype = EntrySubtype.Link }));
        Assert.Equal(2, store.CountMatching(new HistoryFilter { Subtype = EntrySubtype.LocalPath }));
        Assert.Equal(1, store.CountMatching(new HistoryFilter { Subtype = EntrySubtype.Color }));
        Assert.Equal(1, store.CountMatching(new HistoryFilter { Kind = EntryKind.Files }));
        Assert.Equal(1, store.CountMatching(new HistoryFilter { Kind = EntryKind.Image }));
        Assert.Equal(6, store.CountMatching(new HistoryFilter { Kind = EntryKind.Text }));
        Assert.Equal(1, store.CountMatching(new HistoryFilter { Subtype = EntrySubtype.Link, Favorite = true }));
    }

    [Fact]
    public void Favorite_filter_pages_by_cursor_without_repeating_or_skipping()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var ids = new List<long>();
        for (var i = 0; i < 7; i++)
        {
            var entry = store.Append($"fav {i}", "test", Noon.AddSeconds(i));
            store.SetFavorite(entry.Id, true);
            ids.Add(entry.Id);
        }

        store.SetPinned(ids[2], true);

        var seen = new List<long>();
        PageCursor? cursor = null;
        while (true)
        {
            var page = store.Find(new HistoryFilter { Favorite = true }, 2, cursor);
            if (page.Count == 0)
            {
                break;
            }

            seen.AddRange(page.Select(e => e.Id));
            cursor = PageCursor.Of(page[^1]);
        }

        Assert.Equal([ids[2], ids[6], ids[5], ids[4], ids[3], ids[1], ids[0]], seen);
        Assert.Equal(7, store.CountMatching(new HistoryFilter { Favorite = true }));
    }

    [Fact]
    public void Translation_log_lookups_and_vocabulary_operations_keep_their_semantics()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        store.LogTranslation("hello", "你好", TranslationOrigin.Panel, "标准", Noon);
        store.LogTranslation("hello", "您好", TranslationOrigin.Panel, "标准", Noon.AddSeconds(5));
        store.LogTranslation("Hello", "你好", TranslationOrigin.Panel, "标准", Noon.AddMinutes(1));
        store.LogTranslation("world", "世界", TranslationOrigin.Panel, "标准", Noon.AddMinutes(2));
        store.LogTranslation("a whole sentence", "一整句", TranslationOrigin.Panel, "标准", Noon.AddMinutes(3));

        // LatestTranslationId 仍是大小写敏感的 =，取 created_at DESC, id DESC 的第一条。
        var latestHello = store.LatestTranslationId("hello");
        Assert.NotNull(latestHello);
        Assert.Equal("您好", store.TranslationLog().Single(r => r.Id == latestHello).Translated);
        Assert.NotEqual(latestHello, store.LatestTranslationId("Hello"));
        Assert.Null(store.LatestTranslationId("missing"));

        // 收词：星标打在最近一条记录上；InVocabulary 大小写敏感。
        var word = new VocabularyWord("hello", "/həˈləʊ/", "int. 你好", "Hello there.", ["基础"]);
        Assert.True(store.SetVocabulary(latestHello!.Value, word));
        Assert.True(store.InVocabulary("hello"));
        Assert.False(store.InVocabulary("Hello"));
        Assert.False(store.InVocabulary("missing"));
        Assert.Equal(1, store.CountTranslationLog(vocabularyOnly: true));
        Assert.Equal(5, store.CountTranslationLog());
        var only = Assert.Single(store.TranslationLog(vocabularyOnly: true));
        Assert.Equal("hello", only.Word!.Headword);

        // 同词头两条记录都收：全部摘掉，记录本身留着。
        store.LogTranslation("world", "世界!", TranslationOrigin.Panel, "标准", Noon.AddMinutes(4));
        var rows = store.TranslationLog().Where(r => r.Original == "world").ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal(rows[0].Id, store.LatestTranslationId("world"));
        Assert.True(store.SetVocabulary(rows[0].Id, new VocabularyWord("world", null, "n. 世界", null, [])));
        Assert.True(store.SetVocabulary(rows[1].Id, new VocabularyWord("world", null, "n. 世界", null, [])));
        Assert.Equal(3, store.CountTranslationLog(vocabularyOnly: true));
        Assert.Equal(2, store.RemoveFromVocabulary("world"));
        Assert.False(store.InVocabulary("world"));
        Assert.Equal(1, store.CountTranslationLog(vocabularyOnly: true));
        Assert.Equal(6, store.CountTranslationLog());

        // 没有 Headword 的 JSON、以及 JSON5 形状（json_extract 能读）都保持原来的判定。
        using (var raw = store.Connection.CreateCommand())
        {
            raw.CommandText = """
                INSERT INTO translation_log (original, translated, origin, template, created_at, vocabulary)
                VALUES ('nohead', '无词头', 'Panel', '标准', 1, '{"Phonetic":null}'),
                       ('json5', 'JSON5', 'Panel', '标准', 2, '{Headword:''json5''}');
                """;
            raw.ExecuteNonQuery();
        }

        Assert.Equal(3, store.CountTranslationLog(vocabularyOnly: true));
        Assert.False(store.InVocabulary("nohead"));
        Assert.True(store.InVocabulary("json5"));
        Assert.Equal(8, store.CountTranslationLog());

        // 摘掉 hello 的星标；记录删掉再撤销还原，星标随记录一起回来。
        var starred = store.TranslationLog().First(r => r.Id == latestHello);
        Assert.Equal(1, store.RemoveFromVocabulary("hello"));
        Assert.False(store.InVocabulary("hello"));
        store.DeleteTranslationRecord(starred.Id);
        Assert.Equal(0, store.RemoveFromVocabulary("nohead"));
        store.RestoreTranslationRecords([starred]);
        Assert.True(store.InVocabulary("hello"));
        Assert.Equal("hello", store.TranslationLog().Single(r => r.Id == starred.Id).Word!.Headword);
    }

    [Fact]
    public void A_database_stamped_current_gains_the_indexes_idempotently()
    {
        using var database = new TempDatabase();
        using (var first = EntryStore.Open(database.FilePath))
        {
            first.Append("only row", "test", Noon);
            first.LogTranslation("你好", "Hello", TranslationOrigin.Panel, "标准", Noon);
            using var drop = first.Connection.CreateCommand();
            drop.CommandText = $"""
                DROP INDEX IF EXISTS idx_entries_favorite;
                DROP INDEX IF EXISTS idx_entries_subtype;
                DROP INDEX IF EXISTS idx_entries_kind;
                DROP INDEX IF EXISTS idx_entries_kind_created;
                DROP INDEX IF EXISTS idx_translation_log_original;
                DROP INDEX IF EXISTS idx_translation_log_vocab;
                """;
            drop.ExecuteNonQuery();
        }

        long schemaBefore;
        using (var upgraded = EntryStore.Open(database.FilePath))
        {
            Assert.Equal(6, Scalar(upgraded, $"SELECT COUNT(*) FROM sqlite_schema WHERE type='index' AND name IN ({NewIndexNames});"));
            Assert.Equal(EntryStore.SchemaVersion, Scalar(upgraded, "PRAGMA user_version;"));
            schemaBefore = Scalar(upgraded, "PRAGMA schema_version;");
            Assert.Equal("only row", upgraded.Find(HistoryFilter.None, 5)[0].Text);
        }

        // 第二次打开：没有 DDL，没有重排，结果一致。
        using (var reopened = EntryStore.Open(database.FilePath))
        {
            Assert.Equal(schemaBefore, Scalar(reopened, "PRAGMA schema_version;"));
            Assert.Equal(6, Scalar(reopened, $"SELECT COUNT(*) FROM sqlite_schema WHERE type='index' AND name IN ({NewIndexNames});"));
        }
    }

    [Fact]
    public void An_older_library_gets_the_indexes_and_correct_results_when_it_upgrades()
    {
        using var database = new TempDatabase();
        using (var first = EntryStore.Open(database.FilePath))
        {
            var link = first.Append("https://example.com", "test", Noon);
            first.SetFavorite(link.Id, true);
            first.AppendImage("图片", [1], "C:/x.png", "test", Noon.AddSeconds(1));
            first.LogTranslation("hello", "你好", TranslationOrigin.Panel, "标准", Noon);
            first.SetVocabulary(first.LatestTranslationId("hello")!.Value,
                new VocabularyWord("hello", null, "int. 你好", null, []));

            // v11-ish state: current rows, new indexes absent, version stamped back.
            using var command = first.Connection.CreateCommand();
            command.CommandText = $"""
                DROP INDEX IF EXISTS idx_entries_favorite;
                DROP INDEX IF EXISTS idx_entries_subtype;
                DROP INDEX IF EXISTS idx_entries_kind;
                DROP INDEX IF EXISTS idx_entries_kind_created;
                DROP INDEX IF EXISTS idx_translation_log_original;
                DROP INDEX IF EXISTS idx_translation_log_vocab;
                PRAGMA user_version = 11;
                """;
            command.ExecuteNonQuery();
        }

        using var upgraded = EntryStore.Open(database.FilePath);
        Assert.Equal(6, Scalar(upgraded, $"SELECT COUNT(*) FROM sqlite_schema WHERE type='index' AND name IN ({NewIndexNames});"));
        Assert.Equal(EntryStore.SchemaVersion, Scalar(upgraded, "PRAGMA user_version;"));
        Assert.Equal([1L], upgraded.Find(new HistoryFilter { Favorite = true }, 10).Select(e => e.Id));
        Assert.Equal(1, upgraded.CountMatching(new HistoryFilter { Subtype = EntrySubtype.Link }));
        Assert.Equal(1, upgraded.CountMatching(new HistoryFilter { Kind = EntryKind.Image }));
        Assert.True(upgraded.InVocabulary("hello"));
        Assert.NotNull(upgraded.LatestTranslationId("hello"));
    }

    [Fact]
    public void Image_maintenance_scans_keep_their_order_and_results_with_the_kind_indexes()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var firstImage = store.AppendImage("图1", [1], "C:/1.png", "test", Noon);
        store.SetOcrText(firstImage.Id, "已认");
        var secondImage = store.AppendImage("图2", [2], "C:/2.png", "test", Noon.AddSeconds(1));
        var thirdImage = store.AppendImage("图3", [3], "C:/3.png", "test", Noon.AddSeconds(2));
        store.Append("text", "test", Noon.AddSeconds(3));

        var awaiting = store.ImagesAwaitingText(10);
        Assert.Equal([thirdImage.Id, secondImage.Id], awaiting.Select(row => row.Id));

        var between = store.ImagesCreatedBetween(Noon.AddSeconds(-1), Noon.AddSeconds(5));
        Assert.Equal(3, between.Count);
        Assert.Equal([firstImage.Id, secondImage.Id, thirdImage.Id], between.Select(entry => entry.Id).Order());
        Assert.All(between, entry => Assert.Equal(EntryKind.Image, entry.Kind));

        var before = store.ImagesWithOriginalsBefore(Noon.AddSeconds(10), 10);
        Assert.Equal([firstImage.Id, secondImage.Id, thirdImage.Id], before.Select(row => row.Id));
    }
}
