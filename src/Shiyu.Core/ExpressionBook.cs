using Microsoft.Data.Sqlite;

namespace Shiyu.Core;

public enum ExpressionFilter { All, Terms }
public enum ExpressionSave { Saved, Existing, Removed, Invalid, Excluded, Stale }
public sealed record ExpressionInfo(string Original, string? SourceApp, bool IsTerm);

/// <summary>Explicit local reuse only. No automatic translation, clipboard write or translation-log fallback.</summary>
public sealed class ExpressionBook(EntryStore store, Func<ExclusionPolicy> exclusions, TimeProvider clock)
{
    public ExpressionSave Save(string original, string translation, string? sourceApp = null, bool isTerm = false)
        => SaveCore(original, translation, sourceApp, isTerm, null);

    public ExpressionSave SaveRecord(TranslationRecord record)
        => SaveCore(record.Original, record.Translated, null, false, null, record);

    public ExpressionSave Edit(Entry expected, string original, string translation, bool isTerm)
        => expected.Expression is not { } pair ? ExpressionSave.Stale
            : SaveCore(original, translation, pair.SourceApp, isTerm, expected);

    private ExpressionSave SaveCore(string original, string translation, string? sourceApp, bool isTerm, Entry? expected,
        TranslationRecord? record = null)
    {
        if (string.IsNullOrWhiteSpace(original) || string.IsNullOrWhiteSpace(translation)) return ExpressionSave.Invalid;
        return store.SaveExpression(new ExpressionInfo(original, sourceApp, isTerm), translation, expected,
            exclusions(), clock.GetUtcNow(), record);
    }

    /// <summary>Remove only the source snapshot and reuse marker. Ordinary history and its favorite flag stay intact.</summary>
    public ExpressionSave Forget(Entry expected) => store.ForgetExpression(expected);

    public bool CanUse(Entry expected)
        => expected.Expression is { } pair && CanUse(expected.Id, expected.Text, pair);

    public bool CanUse(long id, string translation, ExpressionInfo expected)
        => store.Get(id) is { Expression: { } pair } row && row.Text == translation && pair == expected
           && Allowed(pair, row.Text, exclusions());

    internal static bool Allowed(ExpressionInfo pair, string translation, ExclusionPolicy policy)
        => !policy.Excludes(new ClipboardSnapshot(pair.Original, pair.SourceApp, false))
           && !policy.Excludes(new ClipboardSnapshot(translation, "Shiyu", false));

    public IReadOnlyList<Entry> Lookup(string? query, int limit = 20, CancellationToken cancellation = default)
    {
        var parsed = HistoryQuery.Parse(query);
        return Read(new HistoryFilter { Query = query, Expressions = ExpressionFilter.All }, limit,
            row => parsed is null || parsed.Terms.All(word => row.Text.Contains(word, StringComparison.OrdinalIgnoreCase)
                || row.Expression!.Original.Contains(word, StringComparison.OrdinalIgnoreCase)), cancellation);
    }

    /// <summary>Find approved terms in a sentence. Never substitute inside the user's text.</summary>
    public IReadOnlyList<Entry> TermsIn(string text, int limit = 5, CancellationToken cancellation = default)
        => string.IsNullOrWhiteSpace(text) ? [] : Read(new HistoryFilter { Expressions = ExpressionFilter.Terms },
            limit, row => ContainsTerm(text, row.Expression!.Original) || ContainsTerm(text, row.Text), cancellation);

    private IReadOnlyList<Entry> Read(HistoryFilter filter, int limit, Func<Entry, bool>? match, CancellationToken cancellation)
    {
        var policy = exclusions();
        var results = new List<Entry>();
        PageCursor? cursor = null;
        while (results.Count < limit)
        {
            cancellation.ThrowIfCancellationRequested();
            var page = store.Find(filter, 64, cursor);
            foreach (var row in page)
            {
                cancellation.ThrowIfCancellationRequested();
                if (row.Expression is not { } pair || match?.Invoke(row) == false || !Allowed(pair, row.Text, policy)) continue;
                results.Add(row);
                if (results.Count == limit) return results;
            }
            if (page.Count < 64) break;
            cursor = PageCursor.Of(page[^1]);
        }
        return results;
    }

    private static bool ContainsTerm(string sentence, string term)
    {
        static bool Identifier(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
        // A dot or comma is punctuation unless it joins digits (2.5, 2,000, 1.2.1).
        bool JoinsDigits(int i) => i > 0 && i + 1 < sentence.Length && sentence[i] is '.' or ','
            && char.IsAsciiDigit(sentence[i - 1]) && char.IsAsciiDigit(sentence[i + 1]);
        if (term.Length == 0) return false;
        var at = 0;
        while ((at = sentence.IndexOf(term, at, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var end = at + term.Length;
            if ((!Identifier(term[0]) || at == 0 || !Identifier(sentence[at - 1]))
                && (!Identifier(term[^1]) || end == sentence.Length || !Identifier(sentence[end]))
                && !JoinsDigits(at - 1) && !JoinsDigits(end)) return true;
            at++;
        }
        return false;
    }
}

public sealed partial class EntryStore
{
    // Scan just the partial index of explicit pairs for the extra side of a query.
    private static string ExpressionContains(string parameter)
        => $"id IN (SELECT id FROM entries WHERE expression_original IS NOT NULL AND expression_original LIKE {parameter} ESCAPE '\\')";

    internal ExpressionSave SaveExpression(ExpressionInfo pair, string translation, Entry? expected,
        ExclusionPolicy policy, DateTimeOffset at, TranslationRecord? record)
        => Write(() =>
        {
            using var write = BeginWrite();
            var tx = write.Transaction;
            if (record is not null)
            {
                using var verify = _connection.CreateCommand();
                verify.Transaction = tx;
                verify.CommandText = """
                    SELECT 1 FROM translation_log WHERE id = $id AND original = $original
                        AND translated = $translation AND created_at = $at;
                    """;
                verify.Parameters.AddWithValue("$id", record.Id);
                verify.Parameters.AddWithValue("$original", pair.Original);
                verify.Parameters.AddWithValue("$translation", translation);
                verify.Parameters.AddWithValue("$at", record.CreatedAt.ToUnixTimeMilliseconds());
                if (verify.ExecuteScalar() is null) return ExpressionSave.Stale;
            }
            long? source = null;
            if (expected is null)
            {
                using var read = _connection.CreateCommand();
                read.Transaction = tx;
                read.CommandText = """
                    SELECT id, source_app FROM entries
                    WHERE +kind = 0 AND translated_from IS NULL AND expression_original IS NULL
                        AND text = $original AND ($app IS NULL OR source_app = $app)
                    ORDER BY created_at DESC, id DESC LIMIT 1;
                    """;
                read.Parameters.AddWithValue("$original", pair.Original);
                read.Parameters.AddWithValue("$app", (object?)pair.SourceApp ?? DBNull.Value);
                using var reader = read.ExecuteReader();
                if (reader.Read())
                {
                    source = reader.GetInt64(0);
                    if (!reader.IsDBNull(1)) pair = pair with { SourceApp = reader.GetString(1) };
                }
            }
            if (expected?.Expression is { } previous && !ExpressionBook.Allowed(previous, expected.Text, policy))
                return ExpressionSave.Excluded;
            if (!ExpressionBook.Allowed(pair, translation, policy)) return ExpressionSave.Excluded;

            using var command = _connection.CreateCommand();
            command.Transaction = tx;
            command.Parameters.AddWithValue("$original", pair.Original);
            command.Parameters.AddWithValue("$text", translation);
            command.Parameters.AddWithValue("$except", expected?.Id ?? -1);
            command.CommandText = """
                SELECT 1 FROM entries WHERE expression_original = $original AND text = $text AND id <> $except LIMIT 1;
                """;
            if (command.ExecuteScalar() is not null) return ExpressionSave.Existing;

            command.Parameters.AddWithValue("$app", (object?)pair.SourceApp ?? DBNull.Value);
            command.Parameters.AddWithValue("$term", pair.IsTerm);
            command.Parameters.AddWithValue("$subtype", SubtypeClassifier.Detect(translation).ToString());
            if (expected is not null)
            {
                BindExpected(command, expected);
                command.CommandText = $"""
                    UPDATE entries SET text = $text, sub_type = $subtype, expression_original = $original,
                        expression_term = $term, translated_from = CASE WHEN expression_original = $original THEN translated_from END
                    WHERE {ExpectedExpression};
                    """;
                if (command.ExecuteNonQuery() != 1) return ExpressionSave.Stale;
            }
            else
            {
                // Only promote an exact, already linked translation. A matching
                // output alone does not prove which source produced it.
                command.Parameters.AddWithValue("$from", (object?)source ?? DBNull.Value);
                command.Parameters.AddWithValue("$at", at.ToUnixTimeMilliseconds());
                command.CommandText = """
                    UPDATE entries SET expression_original = $original, expression_app = $app,
                        expression_term = $term, favorite = 1
                    WHERE id = (SELECT id FROM entries WHERE +kind = 0 AND source_app = 'Shiyu'
                        AND translated_from = $from AND text = $text AND expression_original IS NULL
                        ORDER BY created_at DESC, id DESC LIMIT 1);
                    """;
                if (source is null || command.ExecuteNonQuery() == 0)
                {
                    command.CommandText = """
                        INSERT INTO entries(text, source_app, created_at, kind, sub_type, favorite, translated_from,
                            expression_original, expression_app, expression_term)
                        VALUES ($text, 'Shiyu', $at, 0, $subtype, 1, $from, $original, $app, $term);
                        """;
                    command.ExecuteNonQuery();
                    CountChanged();
                }
            }
            write.Commit();
            return ExpressionSave.Saved;
        });

    private const string ExpectedExpression = """
        kind = 0 AND id = $id AND text = $oldText AND expression_original = $oldOriginal
            AND expression_app IS $oldApp AND expression_term = $oldTerm
        """;

    private static void BindExpected(SqliteCommand command, Entry expected)
    {
        var pair = expected.Expression!;
        command.Parameters.AddWithValue("$id", expected.Id);
        command.Parameters.AddWithValue("$oldText", expected.Text);
        command.Parameters.AddWithValue("$oldOriginal", pair.Original);
        command.Parameters.AddWithValue("$oldApp", (object?)pair.SourceApp ?? DBNull.Value);
        command.Parameters.AddWithValue("$oldTerm", pair.IsTerm);
    }

    internal ExpressionSave ForgetExpression(Entry expected)
        => Write(() =>
        {
            if (expected.Expression is null) return ExpressionSave.Stale;
            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                UPDATE entries SET expression_original = NULL, expression_app = NULL, expression_term = 0
                WHERE {ExpectedExpression};
                """;
            BindExpected(command, expected);
            return command.ExecuteNonQuery() == 1 ? ExpressionSave.Removed : ExpressionSave.Stale;
        });
}
