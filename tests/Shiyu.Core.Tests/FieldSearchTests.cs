using Microsoft.Data.Sqlite;
using Shiyu.Core;

namespace Shiyu.Core.Tests;

/// <summary>
/// 10WH 字段搜索：note 走 entries_field_fts（trigram 外部内容表），source_app 走
/// entry_source_names 名表 + idx_entries_source_app，3+ 码点词用 OR-IN 形式。
/// 每个测试都钉住“与旧 LIKE 路径逐条等价”或“幂等/不抬版本”的契约。
/// </summary>
public sealed class FieldSearchTests : IDisposable
{
    private static readonly DateTimeOffset Noon = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly TempDatabase _database = new();

    public void Dispose() => _database.Dispose();

    private static long Scalar(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    /// <summary>
    /// 旧版 BuildFilterConditions 的等价 SQL：所有词都按 LIKE 拼（note/source）、正文/OCR 走
    /// entries_fts（3+ 码点）或 LIKE，表达式走 partial index LIKE。用作等价性对照的“金标准”。
    /// </summary>
    private static string LegacyQueryWhere(IReadOnlyList<string> terms, SqliteCommand command)
    {
        var parts = new List<string>();
        for (var i = 0; i < terms.Count; i++)
        {
            var term = terms[i];
            string match;
            if (term.EnumerateRunes().Take(3).Count() == 3)
            {
                command.Parameters.AddWithValue($"$legacyFts{i}", "\"" + term.Replace("\"", "\"\"") + "\"");
                match = $"id IN (SELECT rowid FROM entries_fts WHERE entries_fts MATCH $legacyFts{i})";
            }
            else
            {
                command.Parameters.AddWithValue($"$legacyText{i}", $"%{term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%");
                match = $"(text LIKE $legacyText{i} ESCAPE '\\' OR ocr_text LIKE $legacyText{i} ESCAPE '\\')";
            }

            command.Parameters.AddWithValue($"$legacyField{i}", $"%{term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%");
            var source = term.Length > 1 ? $" OR source_app LIKE $legacyField{i} ESCAPE '\\'" : "";
            parts.Add($"({match} OR id IN (SELECT id FROM entries WHERE expression_original IS NOT NULL AND expression_original LIKE $legacyField{i} ESCAPE '\\') OR note LIKE $legacyField{i} ESCAPE '\\'{source})");
        }

        return string.Join(" AND ", parts);
    }

    private static string EscapeForLike(string term)
        => term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>把 filter 的其它字段按旧版 BuildFilterConditions 的写法附加到旧查询上。</summary>
    private static string LegacyOtherConditions(HistoryFilter filter, SqliteCommand command, List<string> conditions)
    {
        if (filter.Expressions is { } expression)
        {
            conditions.Add("expression_original IS NOT NULL");
            if (expression == ExpressionFilter.Terms) conditions.Add("expression_term = 1");
        }

        if (filter.Favorite is { } favoriteOnly && favoriteOnly) conditions.Add("favorite = 1");
        if (filter.From is { } from)
        {
            conditions.Add("created_at >= $legacyFrom");
            command.Parameters.AddWithValue("$legacyFrom", from.ToUnixTimeMilliseconds());
        }

        if (filter.To is { } to)
        {
            conditions.Add("created_at <= $legacyTo");
            command.Parameters.AddWithValue("$legacyTo", to.ToUnixTimeMilliseconds());
        }

        if (filter.Kind is { } kind)
        {
            conditions.Add("kind = $legacyKind");
            command.Parameters.AddWithValue("$legacyKind", (int)kind);
        }

        if (!string.IsNullOrWhiteSpace(filter.Tag))
        {
            conditions.Add("id IN (SELECT et.entry_id FROM entry_tags et JOIN tags t ON t.id = et.tag_id WHERE t.name = $legacyTag)");
            command.Parameters.AddWithValue("$legacyTag", filter.Tag.Trim());
        }

        if (filter.Subtype is { } subtype)
        {
            if (subtype == EntrySubtype.LocalPath) conditions.Add("sub_type IN ('LocalPath', 'UncPath')");
            else
            {
                conditions.Add("sub_type = $legacySubtype");
                command.Parameters.AddWithValue("$legacySubtype", subtype.ToString());
            }
        }

        if (filter.Group is { } group)
        {
            conditions.Add("group_id = $legacyGroup");
            command.Parameters.AddWithValue("$legacyGroup", group);
        }

        return string.Join(" AND ", conditions);
    }

    private static void AssertParity(EntryStore store, HistoryFilter filter, params string[] terms)
    {
        var limit = 100;
        var expectedRows = new List<(long Id, string Text)>();
        var expectedCount = 0;
        using (var command = store.Connection.CreateCommand())
        {
            var all = new List<string>();
            if (terms.Length > 0) all.Add(LegacyQueryWhere(terms, command));
            var where = LegacyOtherConditions(filter, command, all);
            command.CommandText = $"""
                SELECT id, text FROM entries WHERE {where}
                ORDER BY pinned DESC, (pinned = 0 AND text = $exact COLLATE NOCASE) DESC, created_at DESC, id DESC LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$exact", string.Join(" ", terms));
            command.Parameters.AddWithValue("$limit", limit);
            using var reader = command.ExecuteReader();
            while (reader.Read()) expectedRows.Add((reader.GetInt64(0), reader.GetString(1)));
        }

        using (var count = store.Connection.CreateCommand())
        {
            var all = new List<string>();
            if (terms.Length > 0) all.Add(LegacyQueryWhere(terms, count));
            count.CommandText = $"SELECT COUNT(*) FROM entries WHERE {LegacyOtherConditions(filter, count, all)};";
            expectedCount = Convert.ToInt32(count.ExecuteScalar());
        }

        var actual = store.Find(filter, limit).Select(e => e.Id).ToList();
        Assert.True(expectedRows.Select(r => r.Id).SequenceEqual(actual),
            $"query=[{string.Join(" ", terms)}] expected=[{string.Join(",", expectedRows.Select(r => r.Id))}] actual=[{string.Join(",", actual)}]");
        var actualCount = store.CountMatching(filter);
        Assert.True(expectedCount == actualCount, $"count query=[{string.Join(" ", terms)}] expected={expectedCount} actual={actualCount}");
    }

    // ---- note (entries_field_fts) ------------------------------------------------

    [Fact]
    public void Note_matches_through_its_own_trigram_index_with_special_characters_and_chinese()
    {
        using var store = EntryStore.Open(_database.FilePath);
        var amp = store.Append("harbor notes", "mail", Noon);
        store.SetNote(amp.Id, "R&D 设计 复核 50% off_100 \"quoted\"");
        var other = store.Append("unrelated", "mail", Noon.AddSeconds(1));
        store.SetNote(other.Id, "设计稿");

        var two = new HistoryFilter { Query = "复核" };
        var three = new HistoryFilter { Query = "设计" };
        var four = new HistoryFilter { Query = "设计稿" };
        var five = new HistoryFilter { Query = "设计稿 " }; // trailing space parsed away
        var six = new HistoryFilter { Query = "50%" };
        var seven = new HistoryFilter { Query = "off_100" };
        var eight = new HistoryFilter { Query = "\"quoted\"" };

        Assert.Equal([amp.Id], store.Find(two, 10).Select(e => e.Id)); // 2 码点仍走 LIKE
        // 「设计」同时命中两条备注，按时间倒序：other（较新）在前、amp 在后。
        Assert.Equal([other.Id, amp.Id], store.Find(three, 10).Select(e => e.Id));
        Assert.Equal([other.Id], store.Find(four, 10).Select(e => e.Id));

        // 3+ 码点命中 note：特殊字符/通配符/引号全部字面
        Assert.Equal([amp.Id], store.Find(six, 10).Select(e => e.Id));
        Assert.Equal([amp.Id], store.Find(seven, 10).Select(e => e.Id));
        Assert.Equal([amp.Id], store.Find(new HistoryFilter { Query = "R&D" }, 10).Select(e => e.Id));
        Assert.Equal([amp.Id], store.Find(eight, 10).Select(e => e.Id));

        // 通配符不得变成 LIKE 通配：'%' 不在备注里
        Assert.Empty(store.Find(new HistoryFilter { Query = "%%%" }, 10));
        Assert.Empty(store.Find(new HistoryFilter { Query = "___" }, 10));
        Assert.Equal([amp.Id], store.Find(new HistoryFilter { Query = "_100" }, 10).Select(e => e.Id));
    }

    [Fact]
    public void Note_edit_makes_the_old_word_stop_matching_and_the_new_word_start()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var entry = store.Append("plain", "mail", Noon);
        store.SetNote(entry.Id, "旧备注设计");
        var old = new HistoryFilter { Query = "旧备注" };
        Assert.Equal([entry.Id], store.Find(old, 10).Select(e => e.Id));
        Assert.Equal(1, store.CountMatching(old));

        store.SetNote(entry.Id, "新备注复核");
        Assert.Empty(store.Find(old, 10));
        Assert.Equal(0, store.CountMatching(old));
        var fresh = new HistoryFilter { Query = "新备注" };
        Assert.Equal([entry.Id], store.Find(fresh, 10).Select(e => e.Id));
        Assert.Equal(1, store.CountMatching(fresh));

        store.SetNote(entry.Id, null);
        Assert.Empty(store.Find(fresh, 10));
        Assert.Equal(0, store.CountMatching(fresh));
    }

    // ---- source_app (entry_source_names + idx_entries_source_app) ----------------

    [Fact]
    public void Source_app_matches_case_insensitively_and_wildcards_stay_literal()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var chrome = store.Append("first", "Chrome", Noon);
        var wildcard = store.Append("second", "50%_app", Noon.AddSeconds(1));
        store.Append("third", "Notepad", Noon.AddSeconds(2));
        var wechat = store.Append("fourth", "微信", Noon.AddSeconds(3));
        var mixed = store.Append("fifth", "VS Code", Noon.AddSeconds(4));
        var silent = store.Append("xyz", "explorer", Noon.AddSeconds(5));

        Assert.Equal([chrome.Id], store.Find(new HistoryFilter { Query = "chrome" }, 10).Select(e => e.Id));
        Assert.Equal([chrome.Id], store.Find(new HistoryFilter { Query = "CHROME" }, 10).Select(e => e.Id));
        Assert.Equal([chrome.Id], store.Find(new HistoryFilter { Query = "Chr" }, 10).Select(e => e.Id));
        Assert.Equal([mixed.Id], store.Find(new HistoryFilter { Query = "vs cod" }, 10).Select(e => e.Id));
        Assert.Equal([wechat.Id], store.Find(new HistoryFilter { Query = "微信" }, 10).Select(e => e.Id));

        // 通配符字面：'%' 与 '_' 不得匹配任意字符
        Assert.Equal([wildcard.Id], store.Find(new HistoryFilter { Query = "50%" }, 10).Select(e => e.Id));
        Assert.Equal([wildcard.Id], store.Find(new HistoryFilter { Query = "0%_a" }, 10).Select(e => e.Id));
        Assert.Empty(store.Find(new HistoryFilter { Query = "%%%" }, 10));
        Assert.Empty(store.Find(new HistoryFilter { Query = "___" }, 10));
        Assert.Empty(store.Find(new HistoryFilter { Query = "webs" }, 10));

        // 单字符不参与来源匹配（保持 term.Length > 1 语义）：'e' 只查正文，不命中 explorer 来源
        Assert.DoesNotContain(store.Find(new HistoryFilter { Query = "e" }, 10), e => e.Id == silent.Id);
    }

    // ---- 写入路径同步名表 / 字段索引 -----------------------------------------

    [Fact]
    public void New_source_names_arrive_from_append_image_files_and_import()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var appended = store.Append("plain text", "AlphaApp", Noon);
        var image = store.AppendImage("picture", [1, 2, 3], "C:/nowhere/a.png", "BetaApp", Noon.AddSeconds(1));
        var files = store.AppendFiles(["C:/nowhere/a.txt"], "GammaApp", Noon.AddSeconds(2));
        store.ImportEntry(new Entry(0, "imported", "DeltaApp", Noon.AddSeconds(3)) { Note = "导入备注" }, groupName: null);

        foreach (var (id, name) in new[] { (appended.Id, "AlphaApp"), (image.Id, "BetaApp"), (files.Id, "GammaApp") })
        {
            var hit = Assert.Single(store.Find(new HistoryFilter { Query = name }, 10));
            Assert.Equal(id, hit.Id);
            Assert.Equal(1, store.CountMatching(new HistoryFilter { Query = name }));
        }

        var imported = Assert.Single(store.Find(new HistoryFilter { Query = "DeltaApp" }, 10));
        Assert.Equal("imported", imported.Text);
        Assert.Equal([imported.Id], store.Find(new HistoryFilter { Query = "导入备注" }, 10).Select(e => e.Id));
    }

    // ---- 语义等价：Find / CountMatching 与旧 LIKE 逐条一致 ------------------------

    [Fact]
    public void Find_and_CountMatching_match_the_legacy_LIKE_query_on_a_mixed_library()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var rows = new List<Entry>();
        var apps = new[] { "Chrome", "chrome", "VS Code", "微信", "Notepad", "50%_app", "Code", "explorer" };
        var texts = new[]
        {
            "Project Atlas 设计 复核", "alpha beta gamma", "100% done", "a_b rate limit", "quote \"here\"",
            "Café au lait", "ÉCOLE normale", "holiday 设计稿", "Project Atlas copy", "beta-17",
        };
        for (var i = 0; i < 30; i++)
        {
            rows.Add(store.Append(texts[i % texts.Length] + " #" + i, apps[i % apps.Length], Noon.AddSeconds(i)));
        }

        // 备注：含特殊字符、中文、引号、通配符、emoji、多词
        store.SetNote(rows[0].Id, "设计 复核 R&D 50% off_100 \"quoted\"");
        store.SetNote(rows[1].Id, "alpha β 备注");
        store.SetNote(rows[2].Id, "Project Atlas 完整匹配");
        store.SetNote(rows[3].Id, "😀图 emoji 备注");
        store.SetNote(rows[4].Id, "普通条目备注");
        store.SetNote(rows[5].Id, "设计稿 复核记录");
        store.SetPinned(rows[0].Id, true);
        // 表达式原文也参与
        store.AddTag(rows[0].Id, "work");
        store.AddTag(rows[1].Id, "work");
        store.AddTag(rows[2].Id, "home");
        store.AppendImage("image 800x600", [7], "C:/nowhere/img.png", "SnipApp", Noon.AddSeconds(40));
        store.AppendImage("截图", [8], "C:/nowhere/img2.png", "SnipApp", Noon.AddSeconds(41));

        var queries = new[]
        {
            "设计", "设计稿", "复核", "Project Atlas", "Atlas 设计", "alpha beta", "alpha",
            "chrome", "CHROME", "Chr", "VS Code", "微信", "Notepad", "50%", "0%_a", "Code", "code",
            "100%", "a_b", "rate limit", "quote", "\"here\"", "Café", "café", "ÉCOLE", "école",
            "holiday 设计稿", "beta-17", "😀图", "😀图 emoji", "普通条目", "zzz", "webs", "%%%", "___",
            "设计 chrome", "alpha work", "alpha home", "Atlas work", "设计 复核 chrome", "note",
        };

        foreach (var term in queries)
        {
            var filter = new HistoryFilter { Query = term };
            var terms = HistoryQuery.Parse(term)!.Terms.ToArray();
            AssertParity(store, filter, terms);
        }

        // 与其它筛选条件组合时也保持等价（关键词 + Kind / Favorite / Tag / From）
        var combos = new (string Query, HistoryFilter Filter, string[] Terms)[]
        {
            ("设计", new HistoryFilter { Query = "设计", Kind = EntryKind.Image }, ["设计"]),
            ("chrome", new HistoryFilter { Query = "chrome", Kind = EntryKind.Text }, ["chrome"]),
            ("alpha", new HistoryFilter { Query = "alpha", Tag = "work" }, ["alpha"]),
            ("chrome", new HistoryFilter { Query = "chrome", From = Noon.AddSeconds(10) }, ["chrome"]),
            ("设计 复核", new HistoryFilter { Query = "设计 复核", From = Noon.AddSeconds(5), To = Noon.AddSeconds(25) }, ["设计", "复核"]),
        };
        foreach (var (query, filter, terms) in combos)
        {
            AssertParity(store, filter, terms);
        }
    }

    // ---- 幂等：二次打开不 rebuild、不抬 user_version -----------------------------

    [Fact]
    public void Reopening_does_not_rebuild_or_bump_the_schema_version()
    {
        using var database = new TempDatabase();
        using (var store = EntryStore.Open(database.FilePath))
        {
            var entry = store.Append("first", "Chrome", Noon);
            store.SetNote(entry.Id, "备注设计 复核");
            store.Append("second", "微信", Noon.AddSeconds(1));
        }

        long revision;
        long userVersion;
        long docsize;
        long names;
        using (var first = EntryStore.Open(database.FilePath))
        {
            revision = Scalar(first.Connection, "PRAGMA schema_version;");
            userVersion = Scalar(first.Connection, "PRAGMA user_version;");
            docsize = Scalar(first.Connection, "SELECT COUNT(*) FROM entries_field_fts_docsize;");
            names = Scalar(first.Connection, "SELECT COUNT(*) FROM entry_source_names;");
            Assert.Equal(18, userVersion);
            Assert.Equal(1, docsize);
            Assert.Equal(2, names);
        }

        // 第二次打开：DDL 与状态检查都是 no-op，schema_version 不变、索引与名表不变。
        using (var reopened = EntryStore.Open(database.FilePath))
        {
            Assert.Equal(revision, Scalar(reopened.Connection, "PRAGMA schema_version;"));
            Assert.Equal(userVersion, Scalar(reopened.Connection, "PRAGMA user_version;"));
            Assert.Equal(docsize, Scalar(reopened.Connection, "SELECT COUNT(*) FROM entries_field_fts_docsize;"));
            Assert.Equal(names, Scalar(reopened.Connection, "SELECT COUNT(*) FROM entry_source_names;"));
            Assert.Equal([1L], reopened.Find(new HistoryFilter { Query = "备注设计" }, 10).Select(e => e.Id));
            Assert.Single(reopened.Find(new HistoryFilter { Query = "chrome" }, 10));
        }
    }

    // ---- 旧版模拟：旧库/被 0.18.6 标成 18 的库、触发器已同步、中断恢复 --------------

    [Fact]
    public void A_library_stamped_version_18_without_the_field_index_gets_it_and_backfills_once()
    {
        using var database = new TempDatabase();
        long firstId;
        using (var store = EntryStore.Open(database.FilePath))
        {
            var a = store.Append("one", "Chrome", Noon);
            store.SetNote(a.Id, "旧备注设计");
            firstId = a.Id;
            store.Append("two", "微信", Noon.AddSeconds(1));
        }

        // 模拟 0.18.6 的库：字段搜索对象全被拿掉，user_version 仍是 18（旧版会把新库标回 18）。
        using (var raw = new SqliteConnection($"Data Source={database.FilePath}"))
        {
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText = """
                DROP TRIGGER entries_field_fts_insert;
                DROP TRIGGER entries_field_fts_delete;
                DROP TRIGGER entries_field_fts_update;
                DROP TRIGGER entry_source_names_insert;
                DROP TABLE entries_field_fts;
                DROP TABLE entry_source_names;
                DROP TABLE entry_search_state;
                DROP INDEX idx_entries_source_app;
                PRAGMA user_version = 18;
                """;
            command.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();

        using (var upgraded = EntryStore.Open(database.FilePath))
        {
            Assert.Equal(18, Scalar(upgraded.Connection, "PRAGMA user_version;"));
            Assert.Equal(1, Scalar(upgraded.Connection, "SELECT COUNT(*) FROM entries_field_fts_docsize;"));
            Assert.Equal(2, Scalar(upgraded.Connection, "SELECT COUNT(*) FROM entry_source_names;"));
            Assert.Equal([firstId], upgraded.Find(new HistoryFilter { Query = "旧备注" }, 10).Select(e => e.Id));
            Assert.Single(upgraded.Find(new HistoryFilter { Query = "chrome" }, 10));

            // 旧版写入（触发器已在库里）仍会自动同步字段搜索：之后重开不重灌。
            var added = upgraded.Append("three", "OldApp", Noon.AddSeconds(2));
            upgraded.SetNote(added.Id, "旧版写入的备注");
            Assert.Equal(2, Scalar(upgraded.Connection, "SELECT COUNT(*) FROM entries_field_fts_docsize;"));
            Assert.Equal(3, Scalar(upgraded.Connection, "SELECT COUNT(*) FROM entry_source_names;"));
        }

        using var reopened = EntryStore.Open(database.FilePath);
        Assert.Equal(2, Scalar(reopened.Connection, "SELECT COUNT(*) FROM entries_field_fts_docsize;"));
        Assert.Equal(3, Scalar(reopened.Connection, "SELECT COUNT(*) FROM entry_source_names;"));
        Assert.Single(reopened.Find(new HistoryFilter { Query = "旧版写入" }, 10));
        Assert.Single(reopened.Find(new HistoryFilter { Query = "OldApp" }, 10));
    }

    [Fact]
    public void A_library_whose_backfill_was_interrupted_finishes_on_the_next_open()
    {
        using var database = new TempDatabase();
        long noteId;
        using (var store = EntryStore.Open(database.FilePath))
        {
            var a = store.Append("one", "Chrome", Noon);
            store.SetNote(a.Id, "中断前备注");
            noteId = a.Id;
            store.Append("two", "微信", Noon.AddSeconds(1));
        }

        // 模拟首次回填被杀：对象已建但状态标记/回填没落盘（用旧库路径：删标记与内容，保留表）。
        using (var raw = new SqliteConnection($"Data Source={database.FilePath}"))
        {
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText = """
                DELETE FROM entry_search_state;
                INSERT INTO entries_field_fts (entries_field_fts) VALUES ('delete-all');
                DELETE FROM entry_source_names;
                PRAGMA user_version = 18;
                """;
            command.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();

        using var reopened = EntryStore.Open(database.FilePath);
        Assert.Equal(1, Scalar(reopened.Connection, "SELECT COUNT(*) FROM entries_field_fts_docsize;"));
        Assert.Equal(2, Scalar(reopened.Connection, "SELECT COUNT(*) FROM entry_source_names;"));
        Assert.Equal([noteId], reopened.Find(new HistoryFilter { Query = "中断前" }, 10).Select(e => e.Id));
        Assert.Single(reopened.Find(new HistoryFilter { Query = "chrome" }, 10));
    }

    // ---- 语法边界：引号/反斜杠/多词 AND/空结果 ----------------------------------

    [Fact]
    public void Multi_term_queries_require_every_term_in_the_same_entry_and_empty_results_stay_empty()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var both = store.Append("Atlas 设计 复核", "Chrome", Noon);
        store.SetNote(both.Id, "设计 R&D 50% \"quoted\"");
        store.Append("Atlas only", "Chrome", Noon.AddSeconds(1));
        store.Append("设计 only", "微信", Noon.AddSeconds(2));

        // 「atlas chrome」也命中第二条（正文 Atlas、来源 Chrome）；加上「设计」后只剩 both。
        Assert.Equal([both.Id], store.Find(new HistoryFilter { Query = "atlas 设计 chrome" }, 10).Select(e => e.Id));
        Assert.Equal([both.Id], store.Find(new HistoryFilter { Query = "设计 R&D" }, 10).Select(e => e.Id));
        Assert.Equal([both.Id], store.Find(new HistoryFilter { Query = "50% 复核 chrome" }, 10).Select(e => e.Id));
        Assert.Empty(store.Find(new HistoryFilter { Query = "atlas wechat" }, 10));
        Assert.Empty(store.Find(new HistoryFilter { Query = "不存在 也不存在" }, 10));
        Assert.Equal(0, store.CountMatching(new HistoryFilter { Query = "atlas wechat" }));
        Assert.Equal(0, store.CountMatching(new HistoryFilter { Query = "不存在 也不存在" }));

        // 引号包住整句保留空格为字面
        Assert.Equal([both.Id], store.Find(new HistoryFilter { Query = "\"设计 R&D\"" }, 10).Select(e => e.Id));
    }

    // ---- 查询走索引（计划器回归） ------------------------------------------------

    [Fact]
    public void Three_character_queries_use_the_field_index_and_the_source_index_instead_of_a_scan()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var entry = store.Append("hello world", "Chrome", Noon);
        store.SetNote(entry.Id, "备注设计");

        var plan = new List<string>();
        using (var command = store.Connection.CreateCommand())
        {
            command.CommandText = "EXPLAIN QUERY PLAN SELECT id FROM entries WHERE id IN (SELECT rowid FROM entries_field_fts WHERE entries_field_fts MATCH '\"备注设计\"');";
            using var reader = command.ExecuteReader();
            while (reader.Read()) plan.Add(reader.GetString(3));
        }

        Assert.Contains(plan, step => step.Contains("entries_field_fts"));

        plan.Clear();
        using (var command = store.Connection.CreateCommand())
        {
            command.CommandText = "EXPLAIN QUERY PLAN SELECT id FROM entries WHERE source_app IN (SELECT name FROM entry_source_names WHERE name LIKE '%chrom%' ESCAPE '\\');";
            using var reader = command.ExecuteReader();
            while (reader.Read()) plan.Add(reader.GetString(3));
        }

        Assert.Contains(plan, step => step.Contains("SCAN entry_source_names"));
    }
}
