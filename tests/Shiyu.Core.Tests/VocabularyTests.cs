using Microsoft.Data.Sqlite;
using Shiyu.Core;

namespace Shiyu.Core.Tests;

/// <summary>
/// 生词本（评审 2026-10-16 F-09）：词典卡上点星收词，记在翻译记录的一列上；「生词」筛选只看它们；
/// 到期清理与清空全部都不动它们；导出给 Anki 直接导入。
/// </summary>
public class VocabularyTests
{
    private static readonly DateTimeOffset Noon = new(2026, 10, 16, 12, 0, 0, TimeSpan.Zero);

    private static DictionaryCard Card(string word, string? example = null) => new(
        word,
        "/ˈwɜːd/",
        [
            new DictionarySense("n.", ["例子, 样本"], example is null ? [] : [example], []),
            new DictionarySense("vt.", ["举例"], [], []),
        ])
    {
        Tags = ["高考", "雅思"],
        Offline = true,
    };

    private static TranslationLogger Logger(EntryStore store, AppSettings? settings = null, ExclusionPolicy? policy = null)
        => new(store, () => settings ?? new AppSettings(), () => policy ?? new ExclusionPolicy(), new TestClock(Noon));

    [Fact]
    public void Starring_a_word_marks_its_latest_lookup_and_the_filter_finds_it()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        store.LogTranslation("example", "例子", TranslationOrigin.Panel, "标准", Noon);
        store.LogTranslation("a whole sentence", "一整句", TranslationOrigin.Panel, "标准", Noon.AddMinutes(1));

        Assert.True(Logger(store).StarWord("example", "例子", "标准", Card("example", "For example, this.")));

        var words = store.TranslationLog(vocabularyOnly: true);
        var record = Assert.Single(words);
        Assert.Equal("example", record.Original);
        Assert.Equal("example", record.Word!.Headword);
        Assert.Equal("/ˈwɜːd/", record.Word.Phonetic);
        Assert.Equal("n. 例子, 样本；vt. 举例", record.Word.Definition);
        Assert.Equal("For example, this.", record.Word.Example);
        Assert.Equal(["高考", "雅思"], record.Word!.Tags);
        Assert.Equal(1, store.CountTranslationLog(vocabularyOnly: true));
        Assert.Equal(2, store.CountTranslationLog());
        Assert.True(Logger(store).IsStarred("example"));
    }

    [Fact]
    public void Three_starred_words_show_up_as_three_in_the_vocabulary()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var logger = Logger(store);
        foreach (var (word, minute) in new[] { ("alpha", 0), ("beta", 1), ("gamma", 2) })
        {
            store.LogTranslation(word, word + "?", TranslationOrigin.Panel, "标准", Noon.AddMinutes(minute));
            logger.StarWord(word, word + "?", "标准", Card(word));
        }

        Assert.Equal(["gamma", "beta", "alpha"], store.TranslationLog(vocabularyOnly: true).Select(record => record.Word!.Headword));
    }

    [Fact]
    public void A_word_can_be_starred_even_with_the_translation_log_switched_off()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var off = new AppSettings { TranslationLogEnabled = false };

        Assert.True(Logger(store, off).StarWord("ubiquitous", "无处不在的", "标准", Card("ubiquitous")));

        var record = Assert.Single(store.TranslationLog());
        Assert.Equal("ubiquitous", record.Word?.Headword);
        Assert.Equal("无处不在的", record.Translated);
    }

    [Fact]
    public void An_exclusion_rule_still_keeps_a_word_out()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var policy = new ExclusionPolicy([new ExclusionRule(ExclusionRuleKind.ContentPattern, "sekrit")]);

        Assert.False(Logger(store, policy: policy).StarWord("sekrit", "秘密", "标准", Card("sekrit")));
        Assert.Equal(0, store.CountTranslationLog());
    }

    [Fact]
    public void Unstarring_takes_the_word_out_but_keeps_the_record()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        store.LogTranslation("example", "例子", TranslationOrigin.Panel, "标准", Noon);
        var logger = Logger(store);
        logger.StarWord("example", "例子", "标准", Card("example"));

        Assert.Equal(1, logger.UnstarWord("example"));

        Assert.False(logger.IsStarred("example"));
        Assert.Null(Assert.Single(store.TranslationLog()).Word);
    }

    [Fact]
    public void Retention_and_clear_all_leave_the_vocabulary_alone()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        store.LogTranslation("old word", "旧词", TranslationOrigin.Panel, "标准", Noon.AddDays(-90));
        store.LogTranslation("old sentence", "旧句", TranslationOrigin.Panel, "标准", Noon.AddDays(-89));
        store.LogTranslation("new sentence", "新句", TranslationOrigin.Panel, "标准", Noon);
        Logger(store).StarWord("old word", "旧词", "标准", Card("old word"));

        Assert.Equal(1, store.PurgeTranslationLog(Noon.AddDays(-30)));
        Assert.Equal(2, store.CountTranslationLog());

        Assert.Equal(1, store.ClearTranslationLog());
        Assert.Equal("old word", Assert.Single(store.TranslationLog()).Original);
    }

    [Fact]
    public void Confirmation_only_clears_the_approved_rows_that_are_still_ordinary()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var word = VocabularyWord.From(Card("star"));
        var protectedId = store.AddVocabulary("star", "词", "标准", word, Noon);
        store.LogTranslation("to remove", "清理", TranslationOrigin.Panel, "标准", Noon);
        store.LogTranslation("keep", "保留", TranslationOrigin.Panel, "标准", Noon);
        var removed = store.ClearTranslationLog((ordinary, kept) =>
        {
            Assert.Equal((2, 1), (ordinary, kept));
            store.SetVocabulary(protectedId, null);
            store.SetVocabulary(store.LatestTranslationId("keep")!.Value, word);
            store.LogTranslation("new", "新增", TranslationOrigin.Panel, "标准", Noon);
            return true;
        });
        Assert.Equal(1, removed);
        Assert.Equal(["new", "keep", "star"], store.TranslationLog().Select(r => r.Original));
        Assert.Equal(0, store.ClearTranslationLog((_, _) => false));
        Assert.Equal(3, store.CountTranslationLog());
        Assert.Equal(2, store.ClearTranslationLog());
        Assert.Equal(0, store.ClearTranslationLog((_, _) => throw new InvalidOperationException("nothing to clear")));
    }

    [Fact]
    public void Undoing_a_delete_brings_the_star_back_too()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        store.LogTranslation("example", "例子", TranslationOrigin.Panel, "标准", Noon);
        Logger(store).StarWord("example", "例子", "标准", Card("example"));
        var record = Assert.Single(store.TranslationLog());

        store.DeleteTranslationRecord(record.Id);
        store.RestoreTranslationRecords([record]);

        Assert.Equal("example", Assert.Single(store.TranslationLog(vocabularyOnly: true)).Word?.Headword);
    }

    // ── 表结构：加一列，旧版改回过版本号也起得来 ──

    [Fact]
    public void A_database_from_before_the_vocabulary_gets_the_column()
    {
        using var database = new TempDatabase();
        EntryStore.Open(database.FilePath).Dispose();
        using (var raw = new SqliteConnection($"Data Source={database.FilePath}"))
        {
            raw.Open();
            using var command = raw.CreateCommand();
            // A pre-v16 library has neither the column nor the 10WH vocabulary index;
            // drop the index first (SQLite refuses to drop a column an index refers to).
            command.CommandText = "DROP INDEX IF EXISTS idx_translation_log_vocab; ALTER TABLE translation_log DROP COLUMN vocabulary; PRAGMA user_version = 15;";
            command.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();

        using var store = EntryStore.Open(database.FilePath);
        store.LogTranslation("example", "例子", TranslationOrigin.Panel, "标准", Noon);
        Assert.True(Logger(store).StarWord("example", "例子", "标准", Card("example")));
    }

    [Fact]
    public void An_older_shiyu_resetting_the_version_number_does_not_break_the_next_start()
    {
        using var database = new TempDatabase();
        EntryStore.Open(database.FilePath).Dispose();

        // 旧版拾语打开过新库：列还在，user_version 被它改回了 15。
        using (var raw = new SqliteConnection($"Data Source={database.FilePath}"))
        {
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText = "PRAGMA user_version = 15;";
            command.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();

        using var store = EntryStore.Open(database.FilePath);
        Assert.Equal(0, store.CountTranslationLog(vocabularyOnly: true));
    }

    // ── 导出给 Anki ──

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Log_export_separates_selection_search_and_all_even_past_the_display_limit(bool vocabulary)
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var rows = Enumerable.Range(1, 1003).Select(i =>
            new TranslationRecord(i, i == 1003 ? "outside" : $"item_%{i}", "translation", TranslationOrigin.Panel, "标准", Noon)
            { Word = i == 1002 ? null : VocabularyWord.From(Card($"word{i}")) }).ToArray();
        store.RestoreTranslationRecords(rows);
        Assert.Equal(1000, store.TranslationLog("_%", vocabularyOnly: vocabulary).Count);
        var plan = store.PlanLogExport(" _% ", vocabulary, [1, 1000, 1, 1003]);
        Assert.Equal(2, plan.SelectedCount);
        Assert.Equal(vocabulary ? 1001 : 1002, plan.FilteredCount);
        Assert.Equal(vocabulary ? 1002 : 1003, plan.AllCount);
        store.AddVocabulary("new_%", "later", "标准", VocabularyWord.From(Card("new")), Noon.AddMinutes(1));
        Assert.Equal([1000L, 1L], plan.Read(LogExportScope.Selected).Select(r => r.Id));
        Assert.Equal(rows.Reverse().Where(r => r.Id != 1003 && (!vocabulary || r.Word != null)).Select(r => r.Id),
            plan.Read(LogExportScope.Filtered).Select(r => r.Id));
        Assert.Equal(rows.Reverse().Where(r => !vocabulary || r.Word != null).Select(r => r.Id),
            plan.Read(LogExportScope.All).Select(r => r.Id));
    }

    [Fact]
    public void Clearing_or_unstarring_while_choosing_a_file_cannot_export_stale_rows_or_fall_back_to_all()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var id = store.AddVocabulary("word", "词", "标准", VocabularyWord.From(Card("word")), Noon);
        store.LogTranslation("phrase", "句", TranslationOrigin.Panel, "标准", Noon);
        var words = store.PlanLogExport("词", true, [id]);
        var log = store.PlanLogExport("句", false, []);
        store.ClearTranslationLog();
        Assert.Throws<LogExportChangedException>(() => log.Read(LogExportScope.Filtered));
        Assert.Single(words.Read(LogExportScope.Selected));
        store.SetVocabulary(id, null);
        Assert.Throws<LogExportChangedException>(() => words.Read(LogExportScope.Selected));
        Assert.Throws<LogExportChangedException>(() => words.Read(LogExportScope.All));
    }

    [Fact]
    public void Empty_or_absent_search_and_selection_never_mean_export_everything()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        store.LogTranslation("phrase", "句", TranslationOrigin.Panel, "标准", Noon);
        var plan = store.PlanLogExport("   ", false, []);
        Assert.Null(plan.FilteredCount);
        Assert.Throws<InvalidOperationException>(() => plan.Read(LogExportScope.Filtered));
        Assert.Throws<InvalidOperationException>(() => plan.Read(LogExportScope.Selected));
        var noMatch = store.PlanLogExport("missing", false, []);
        Assert.Equal(0, noMatch.FilteredCount);
        Assert.Throws<InvalidOperationException>(() => noMatch.Read(LogExportScope.Filtered));
        Assert.Single(noMatch.Read(LogExportScope.All));
    }

    [Theory]
    [InlineData(ExportFormat.Csv)]
    [InlineData(ExportFormat.Markdown)]
    public void Vocabulary_deduplicates_only_inside_the_chosen_scope_using_the_newest_matching_definition(ExportFormat format)
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var word = VocabularyWord.From(Card("go"));
        var first = store.AddVocabulary("went", "过去", "标准", word with { Definition = "old-in-scope" }, Noon);
        store.AddVocabulary("went", "过去", "标准", word with { Definition = "new-in-scope" }, Noon);
        store.AddVocabulary("go", "去", "标准", word with { Definition = "outside" }, Noon.AddMinutes(1));
        var plan = store.PlanLogExport("went", true, [first]);
        foreach (var (scope, text) in new[] { (LogExportScope.Selected, "old-in-scope"),
            (LogExportScope.Filtered, "new-in-scope"), (LogExportScope.All, "outside") })
        {
            using var writer = new StringWriter();
            Assert.Equal(1, plan.Write(scope, writer, format));
            Assert.Contains(text, writer.ToString());
        }
    }

    [Fact]
    public void The_vocabulary_exports_as_an_anki_ready_csv_one_line_per_word()
    {
        var word = new VocabularyWord("example", "/igˈzæmpl/", "n. 例子, 样本", "For example, this.", ["高考", "雅思"]);
        var records = new[]
        {
            new TranslationRecord(3, "example", "例子", TranslationOrigin.Panel, "标准", Noon) { Word = word },
            new TranslationRecord(2, "a sentence", "一句话", TranslationOrigin.Panel, "标准", Noon),
            new TranslationRecord(1, "Example", "例子", TranslationOrigin.Panel, "标准", Noon.AddDays(-1)) { Word = word },
        };

        var writer = new StringWriter();
        Assert.Equal(1, VocabularyExport.Write(writer, records, ExportFormat.Csv));

        Assert.Equal(
            "#separator:Comma\r\n#html:false\r\n#columns:词头,音标,释义,例句,标签\r\n"
            + "example,/igˈzæmpl/,\"n. 例子, 样本\",\"For example, this.\",高考 雅思\r\n",
            writer.ToString());
    }

    [Fact]
    public void The_vocabulary_exports_as_markdown_too()
    {
        var records = new[]
        {
            new TranslationRecord(1, "example", "例子", TranslationOrigin.Panel, "标准", Noon)
            {
                Word = new VocabularyWord("example", "/igˈzæmpl/", "n. 例子", null, []),
            },
        };

        var writer = new StringWriter();
        VocabularyExport.Write(writer, records, ExportFormat.Markdown);

        Assert.Equal("## example  /igˈzæmpl/\n\nn. 例子\n\n", writer.ToString());
    }
}
