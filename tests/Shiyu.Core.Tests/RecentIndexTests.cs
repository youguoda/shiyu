using System.Collections.Concurrent;
using Shiyu.Core;

namespace Shiyu.Core.Tests;

/// <summary>
/// 10WH: both the clipboard duplicate check (<see cref="EntryStore.MostRecent"/>)
/// and the translation-log duplicate check ask for the newest row by
/// <c>created_at DESC, id DESC</c> with LIMIT 1. Without a composite index in
/// that order SQLite walks the whole table and sorts it; the clipboard path
/// runs synchronously on every copy, so a 100k history paid ~50 ms per copy
/// (259 ms at 500k) to return one row. These tests pin the indexes, the query
/// plans that must use them, and the tie-breaking semantics they must preserve.
/// </summary>
public class RecentIndexTests
{
    private static readonly DateTimeOffset Noon = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    // The exact query EntryStore.MostRecent() runs: NarrowColumns plus the
    // correlated tag list, ordered by time alone (pinned is not part of the
    // duplicate check — a pinned entry from last week is never "the previous copy").
    private const string MostRecentSql = """
        SELECT id, text, source_app, created_at, kind, original_path, pinned, sub_type,
               files, favorite, note, use_count, group_id, translated_from, image_width, image_height, ocr_text,
               expression_original, expression_app, expression_term,
               (SELECT group_concat(t.name, char(31)) FROM tags t
                  JOIN entry_tags et ON et.tag_id = t.id WHERE et.entry_id = entries.id)
        FROM entries
        ORDER BY created_at DESC, id DESC
        LIMIT 1;
        """;

    // The exact dedupe query in EntryStore.LogTranslation().
    private const string LogDedupeSql = """
        SELECT original, translated FROM translation_log
        ORDER BY created_at DESC, id DESC LIMIT 1;
        """;

    [Fact]
    public void Most_recent_and_the_translation_log_dedupe_read_through_their_indexes()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        store.Append("older", "test", Noon);
        store.Append("newer", "test", Noon.AddSeconds(1));
        store.LogTranslation("你好", "Hello", TranslationOrigin.Panel, "标准", Noon);
        store.LogTranslation("rollout", "发布", TranslationOrigin.Panel, "标准", Noon.AddMinutes(1));

        var newest = Plan(store, MostRecentSql);
        Assert.Contains(newest, step => step.Contains("idx_entries_recent", StringComparison.Ordinal));
        Assert.DoesNotContain(newest, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));
        Assert.DoesNotContain(newest, step => step.Trim() == "SCAN entries");

        var dedupe = Plan(store, LogDedupeSql);
        Assert.Contains(dedupe, step => step.Contains("idx_translation_log_recent", StringComparison.Ordinal));
        Assert.DoesNotContain(dedupe, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));
        Assert.DoesNotContain(dedupe, step => step.Trim() == "SCAN translation_log");

        // The unfiltered list page reads in the same order and shares the
        // index, so it no longer sorts the whole table either. (A filtered
        // LatestTranslationId lookup still scans: it filters on original, for
        // which there is no index — out of scope here.)
        var list = Plan(store, """
            SELECT id, original, translated, origin, template, created_at, vocabulary
            FROM translation_log
            ORDER BY created_at DESC, id DESC
            LIMIT 1000;
            """);
        Assert.Contains(list, step => step.Contains("idx_translation_log_recent", StringComparison.Ordinal));
        Assert.DoesNotContain(list, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));
    }

    [Fact]
    public void A_database_already_stamped_current_still_gains_the_indexes_idempotently()
    {
        using var database = new TempDatabase();
        using (var first = EntryStore.Open(database.FilePath))
        {
            first.Append("only row", "test", Noon);
            first.LogTranslation("你好", "Hello", TranslationOrigin.Panel, "标准", Noon);

            // A 0.18.6 library: schema version 18 already stamped, but the two
            // indexes were never part of that schema. Dropping them is the
            // exact state that build leaves behind.
            using var command = first.Connection.CreateCommand();
            command.CommandText = """
                DROP INDEX IF EXISTS idx_entries_recent;
                DROP INDEX IF EXISTS idx_translation_log_recent;
                """;
            command.ExecuteNonQuery();
        }

        long schemaBefore;
        using (var upgraded = EntryStore.Open(database.FilePath))
        {
            using var command = upgraded.Connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name IN ('idx_entries_recent','idx_translation_log_recent');";
            Assert.Equal(2L, command.ExecuteScalar());
            command.CommandText = "PRAGMA user_version;";
            Assert.Equal((long)EntryStore.SchemaVersion, command.ExecuteScalar());
            command.CommandText = "PRAGMA schema_version;";
            schemaBefore = (long)command.ExecuteScalar()!;
        }

        // A second open has nothing left to do: no schema change, same answers.
        using (var reopened = EntryStore.Open(database.FilePath))
        {
            using var command = reopened.Connection.CreateCommand();
            command.CommandText = "PRAGMA schema_version;";
            Assert.Equal(schemaBefore, (long)command.ExecuteScalar()!);
            Assert.Equal("only row", reopened.MostRecent()!.Text);
            Assert.False(reopened.LogTranslation("你好", "Hello", TranslationOrigin.Panel, "标准", Noon.AddSeconds(1)));
        }
    }

    [Fact]
    public void An_older_library_gets_the_indexes_and_correct_results_when_it_upgrades()
    {
        using var database = new TempDatabase();
        using (var first = EntryStore.Open(database.FilePath))
        {
            first.Append("older", "test", Noon);
            first.Append("newer", "test", Noon.AddSeconds(1));
            first.LogTranslation("你好", "Hello", TranslationOrigin.Panel, "标准", Noon);
            first.LogTranslation("rollout", "发布", TranslationOrigin.Panel, "标准", Noon.AddMinutes(1));

            // The version-11-ish state for the migration ladder: current rows,
            // the new indexes absent, version stamped back before them.
            using var command = first.Connection.CreateCommand();
            command.CommandText = """
                DROP INDEX IF EXISTS idx_entries_recent;
                DROP INDEX IF EXISTS idx_translation_log_recent;
                PRAGMA user_version = 11;
                """;
            command.ExecuteNonQuery();
        }

        using var upgraded = EntryStore.Open(database.FilePath);
        using (var command = upgraded.Connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name IN ('idx_entries_recent','idx_translation_log_recent');";
            Assert.Equal(2L, command.ExecuteScalar());
            command.CommandText = "PRAGMA user_version;";
            Assert.Equal((long)EntryStore.SchemaVersion, command.ExecuteScalar());
        }

        // The upgraded rows read exactly as before — including the millisecond
        // tie the old temporary sort resolved — and the dedupe still sees the
        // newest record.
        Assert.Equal("newer", upgraded.MostRecent()!.Text);
        Assert.False(upgraded.LogTranslation("rollout", "发布", TranslationOrigin.Panel, "标准", Noon.AddMinutes(5)));
        Assert.True(upgraded.LogTranslation("rollout", "上线", TranslationOrigin.Panel, "标准", Noon.AddMinutes(6)));
        Assert.Equal(["上线", "发布", "Hello"], upgraded.TranslationLog().Select(record => record.Translated));
    }

    [Fact]
    public void Most_recent_breaks_same_millisecond_ties_by_row_id_and_ignores_pinning()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);

        var first = store.Append("first", "test", Noon);
        var second = store.Append("second", "test", Noon);
        var older = store.Append("older", "test", Noon.AddSeconds(-1));

        // Same timestamp: the later row id was copied second, so it wins.
        Assert.Equal(second.Id, store.MostRecent()!.Id);

        store.SetPinned(older.Id, pinned: true);
        Assert.Equal(second.Id, store.MostRecent()!.Id);

        // Touching an entry moves it to the front by time alone; the old row's
        // id never outranks a newer timestamp.
        store.Touch(first.Id, Noon.AddSeconds(1));
        Assert.Equal(first.Id, store.MostRecent()!.Id);

        // And removing the newest returns the next one in the same order.
        store.Delete(first.Id);
        Assert.Equal(second.Id, store.MostRecent()!.Id);
        store.Delete(second.Id);
        Assert.Equal(older.Id, store.MostRecent()!.Id);
        store.Delete(older.Id);
        Assert.Null(store.MostRecent());
    }

    [Fact]
    public void Translation_log_dedupe_never_drops_a_distinct_result_and_ties_follow_row_id()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);

        // Only an adjacent, identical pair is collapsed.
        Assert.True(store.LogTranslation("你好", "Hello", TranslationOrigin.Panel, "标准", Noon));
        Assert.False(store.LogTranslation("你好", "Hello", TranslationOrigin.ReverseInput, "口语", Noon.AddSeconds(5)));
        Assert.True(store.LogTranslation("你好", "Hi there", TranslationOrigin.Panel, "口语", Noon.AddSeconds(9)));
        Assert.True(store.LogTranslation("你好", "Hello", TranslationOrigin.Panel, "标准", Noon.AddSeconds(12)));

        // Same millisecond: the newest row is the larger id, exactly what the
        // old ORDER BY created_at DESC, id DESC sort answered.
        Assert.True(store.LogTranslation("tie", "one", TranslationOrigin.Panel, "标准", Noon.AddMinutes(1)));
        Assert.True(store.LogTranslation("tie", "two", TranslationOrigin.Panel, "标准", Noon.AddMinutes(1)));
        Assert.False(store.LogTranslation("tie", "two", TranslationOrigin.Panel, "标准", Noon.AddMinutes(2)));
        Assert.True(store.LogTranslation("tie", "one", TranslationOrigin.Panel, "标准", Noon.AddMinutes(3)));

        Assert.Equal(["one", "two", "one", "Hello", "Hi there", "Hello"], store.TranslationLog().Select(record => record.Translated));
        Assert.Equal(6, store.CountTranslationLog());
    }

    [Fact]
    public void Concurrent_copies_and_translation_logging_stay_consistent_with_the_indexes()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        const int Threads = 4;
        const int StepsEach = 100;

        var failures = new ConcurrentQueue<Exception>();
        using var start = new Barrier(Threads);
        var workers = Enumerable.Range(0, Threads).Select(worker => new Thread(() =>
        {
            start.SignalAndWait();
            try
            {
                for (var step = 0; step < StepsEach; step++)
                {
                    var at = Noon.AddSeconds(step);
                    var newest = store.MostRecent();
                    store.Append($"worker {worker} copy {step}", "stress", at);
                    if (newest is null || newest.CreatedAt <= at)
                    {
                        Assert.NotNull(store.MostRecent());
                    }

                    store.LogTranslation($"原文 {worker}-{step}", $"译文 {worker}-{step}", TranslationOrigin.Panel, "标准", at);
                }
            }
            catch (Exception failure)
            {
                failures.Enqueue(failure);
            }
        })).ToList();

        workers.ForEach(thread => thread.Start());
        workers.ForEach(thread => thread.Join());

        Assert.Empty(failures);
        Assert.Equal(Threads * StepsEach, store.Count());
        Assert.Equal(Threads * StepsEach, store.CountTranslationLog());
        // Both newest-row lookups agree with the table's actual maximum.
        Assert.Equal(store.Recent(1)[0].Id, store.MostRecent()!.Id);
    }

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
}
