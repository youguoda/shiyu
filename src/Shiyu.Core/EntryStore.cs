using Microsoft.Data.Sqlite;

namespace Shiyu.Core;

/// <summary>
/// Where a paged read left off: the sort key of the last row a page returned.
/// The next page asks for everything strictly after it, which reads the same
/// no matter how many rows have been added above it in the meantime — the
/// failure mode OFFSET paging has at depth, where every appended row shifts
/// the window and either repeats or skips history.
/// </summary>
public readonly record struct PageCursor(int Pinned, long CreatedAtMs, long Id)
{
    // 不能查库补这一位：翻页前上一页的末条可能已经被删。
    internal bool IsExactSearchHit { get; init; }

    public static PageCursor Of(Entry entry)
        => new(entry.IsPinned ? 1 : 0, entry.CreatedAt.ToUnixTimeMilliseconds(), entry.Id)
        {
            IsExactSearchHit = entry.IsExactSearchHit,
        };
}

/// <summary>
/// The clipboard history, stored in SQLite. Deliberately concrete rather than
/// behind a port: search, filtering and retention are exactly the logic a fake
/// store would stop testing.
/// </summary>
public sealed partial class EntryStore : IDisposable
{
    private readonly SqliteConnection _connection;

    /// <summary>
    /// Every public member runs under this gate. One connection serves the
    /// UI thread and the pool (image recording, retention, backup), and a
    /// connection is not safe to share: a command made on one thread adopts
    /// whatever transaction another thread has open, and last_insert_rowid()
    /// belongs to the connection, not the caller. Monitor is re-entrant, so
    /// members calling members is fine. Nothing public returns a lazy
    /// sequence — a reader that outlived the lock would be unguarded.
    /// </summary>
    private readonly object _gate = new();

    /// <summary>The transaction <see cref="RunInTransaction"/> holds open, if any. Touched only under the gate.</summary>
    private SqliteTransaction? _batch;

    /// <summary>
    /// The last known row count, or null when a write has invalidated it. Read
    /// by <see cref="Count"/> on every narrow-bar paint; a history of a hundred
    /// thousand entries should not be COUNTed that often. Touched only under
    /// the gate, so the invalidation a write performs cannot race the read
    /// another thread is making.
    /// </summary>
    private int? _countCache;

    /// <summary>
    /// Raised once after the outermost write of a call — or of a whole
    /// <see cref="RunInTransaction"/> batch — has committed. The narrow bar
    /// subscribes instead of polling a count every two seconds: a count probe
    /// cannot see a re-copied entry Touch its way back to the top, or a note
    /// edited in another window (O-37).
    ///
    /// The event fires <em>outside</em> the gate, deliberately. A handler that
    /// hops to a UI thread with Dispatcher.Invoke would deadlock against the
    /// gate if it were held (the UI thread may be the one waiting on it), and
    /// handlers are free to call back into the store — every public member
    /// takes the gate cleanly.
    /// </summary>
    public event Action? Changed;

    /// <summary>How many write frames are nested on this thread. Touched only under the gate.</summary>
    private int _writeDepth;

    /// <summary>
    /// Runs one public write. Every write funnels through here so the event
    /// discipline cannot drift: the outermost frame reports, inner frames do
    /// not — an import inside a batch is the batch's to report, and a
    /// mid-transaction broadcast would describe a state a rollback then
    /// un-happens. A write that throws reports nothing, because it landed
    /// nothing.
    /// </summary>
    private TResult Write<TResult>(Func<TResult> work)
    {
        TResult result;
        bool report;

        lock (_gate)
        {
            _writeDepth++;
            try
            {
                result = work();
            }
            finally
            {
                _writeDepth--;
            }

            report = _writeDepth == 0;
        }

        if (report)
        {
            Changed?.Invoke();
        }

        return result;
    }

    private void Write(Action work) => Write<object?>(() =>
    {
        work();
        return null;
    });

    /// <summary>Internal for tests: writing rows the way an older build would have.</summary>
    internal SqliteConnection Connection => _connection;

    private EntryStore(SqliteConnection connection) => _connection = connection;

    public static EntryStore Open(string databasePath)
    {
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        return Connect(databasePath, SqliteOpenMode.ReadWriteCreate);
    }

    // Startup has already selected the directory. Opening an existing library
    // must never create the directory or silently open a replacement database.
    internal static EntryStore OpenExisting(string databasePath)
        => Connect(databasePath, SqliteOpenMode.ReadWrite, validate: true);

    internal static EntryStore CreateLibrary(string databasePath, Action<SqliteConnection>? configure = null)
    {
        // Build beside the target. A full disk during schema creation cannot
        // leave a half-initialised history.db that would be mistaken for history.
        var stage = databasePath + ".new-" + Guid.NewGuid().ToString("N");
        using (new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            // No pooling: the last SQLite close checkpoints the WAL before rename.
            using (Connect(stage, SqliteOpenMode.ReadWrite, configure: configure)) { }
            if (File.Exists(stage + "-wal") && new FileInfo(stage + "-wal").Length != 0)
                throw new IOException("未能完成新库写入。");
            File.Move(stage, databasePath, overwrite: false);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                File.Delete(stage + suffix);
        }
        return OpenExisting(databasePath);
    }

    private static EntryStore Connect(string databasePath, SqliteOpenMode mode, bool validate = false,
        Action<SqliteConnection>? configure = null)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = mode,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            if (validate && DataLocation.CheckDatabase(connection) is { } error) throw new InvalidDataException(error);
            configure?.Invoke(connection);
            var store = new EntryStore(connection);
            store.CreateSchema();
            return store;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The columns every list path reads: everything except the payloads that
    /// live in <c>entry_blobs</c>. Reading a column that physically sits after
    /// a thumbnail or an HTML blob walks that blob's overflow pages first —
    /// the cost the side table exists to remove — so a list query must not
    /// name those columns at all, not even as ones it ignores.
    /// </summary>
    private const string NarrowColumns = """
        id, text, source_app, created_at, kind, original_path, pinned, sub_type,
        files, favorite, note, use_count, group_id, translated_from, image_width, image_height, ocr_text,
        expression_original, expression_app, expression_term
        """;

    /// <summary>
    /// The entry's tags joined into the eleventh column position — one query
    /// per page rather than one per row.
    /// </summary>
    private const string TagsColumn = """
        (SELECT group_concat(t.name, char(31)) FROM tags t
           JOIN entry_tags et ON et.tag_id = t.id WHERE et.entry_id = entries.id)
        """;

    /// <summary>
    /// Joins tag names into one column. A unit separator, because it cannot
    /// occur in a tag the user typed — a comma very much can.
    /// </summary>
    private const char TagSeparator = '';

    public Entry Append(
        string text,
        string? sourceApp,
        DateTimeOffset createdAt,
        string? html = null,
        string? rtf = null)
        => Write(() =>
        {
            lock (_gate)
        {
            var subtype = SubtypeClassifier.Detect(text);

            // One transaction: the row and its payloads (when there are any)
            // land together or not at all.
            using var write = BeginWrite();

            long id;
            using (var command = _connection.CreateCommand())
            {
                command.Transaction = write.Transaction;
                command.CommandText = """
                    INSERT INTO entries (text, source_app, created_at, sub_type)
                    VALUES ($text, $sourceApp, $createdAt, $subtype)
                    RETURNING id;
                    """;
                command.Parameters.AddWithValue("$text", text);
                command.Parameters.AddWithValue("$sourceApp", (object?)sourceApp ?? DBNull.Value);
                command.Parameters.AddWithValue("$createdAt", createdAt.ToUnixTimeMilliseconds());
                command.Parameters.AddWithValue("$subtype", subtype.ToString());

                id = (long)command.ExecuteScalar()!;
            }

            InsertBlobsIn(write.Transaction, id, thumbnail: null, html, rtf);

            write.Commit();
            CountChanged();
            return new Entry(id, text, sourceApp, createdAt)
            {
                Subtype = subtype,
                Html = html,
                Rtf = rtf,
            };
        }
        });

    /// <summary>
    /// Records a file copy: the label is what the list shows, the paths are
    /// what a paste back needs, already capped by the caller.
    /// </summary>
    public Entry AppendFiles(
        IReadOnlyList<string> paths,
        string? sourceApp,
        DateTimeOffset createdAt)
        => Write(() =>
        {
            lock (_gate)
        {
            var capped = paths.Count > FileEntries.Cap;
            var kept = FileEntries.WithinCap(paths, out _);
            var label = FileEntries.Label(paths, capped);

            using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO entries (text, source_app, created_at, kind, files)
                VALUES ($label, $sourceApp, $createdAt, 2, $files)
                RETURNING id;
                """;
            command.Parameters.AddWithValue("$label", label);
            command.Parameters.AddWithValue("$sourceApp", (object?)sourceApp ?? DBNull.Value);
            command.Parameters.AddWithValue("$createdAt", createdAt.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$files", string.Join("\n", kept));

            var id = (long)command.ExecuteScalar()!;
            CountChanged();
            return new Entry(id, label, sourceApp, createdAt)
            {
                Kind = EntryKind.Files,
                Files = kept,
            };
        }
        });

    /// <summary>
    /// Whether the application has a row in the icon store — including a
    /// tombstone row for an icon that could not be found.
    /// </summary>
    public bool HasApplicationIcon(string name)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM applications WHERE name = $name;";
            command.Parameters.AddWithValue("$name", name);
            return Convert.ToInt64(command.ExecuteScalar()) > 0;
        }
    }

    /// <summary>The cached icon's PNG bytes, or null when none was found.</summary>
    public byte[]? ApplicationIcon(string name)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT icon FROM applications WHERE name = $name;";
            command.Parameters.AddWithValue("$name", name);
            var result = command.ExecuteScalar();
            return result is byte[] png ? png : null;
        }
    }

    /// <summary>
    /// Stores the icon row, ignoring the call when one already exists — see
    /// <see cref="SourceIconCache"/> for why a race must not overwrite.
    /// </summary>
    public void SaveApplicationIcon(string name, byte[]? png)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT OR IGNORE INTO applications (name, icon)
                VALUES ($name, $icon);
                """;
            command.Parameters.AddWithValue("$name", name);
            command.Parameters.AddWithValue("$icon", (object?)png ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Records a copied image: the thumbnail goes in the database and stays
    /// there, the full-size original goes on disk and is subject to retention.
    /// </summary>
    public Entry AppendImage(
        string label,
        byte[] thumbnailPng,
        string originalPath,
        string? sourceApp,
        DateTimeOffset createdAt,
        int width = 0,
        int height = 0)
        => Write(() =>
        {
            lock (_gate)
        {
            using var write = BeginWrite();

            long id;
            using (var command = _connection.CreateCommand())
            {
                command.Transaction = write.Transaction;
                command.CommandText = """
                    INSERT INTO entries (text, source_app, created_at, kind, original_path, image_width, image_height)
                    VALUES ($text, $sourceApp, $createdAt, $kind, $originalPath, $w, $h)
                    RETURNING id;
                    """;
                command.Parameters.AddWithValue("$text", label);
                command.Parameters.AddWithValue("$sourceApp", (object?)sourceApp ?? DBNull.Value);
                command.Parameters.AddWithValue("$createdAt", createdAt.ToUnixTimeMilliseconds());
                command.Parameters.AddWithValue("$kind", (int)EntryKind.Image);
                command.Parameters.AddWithValue("$originalPath", originalPath);
                command.Parameters.AddWithValue("$w", width);
                command.Parameters.AddWithValue("$h", height);

                id = (long)command.ExecuteScalar()!;
            }

            InsertBlobsIn(write.Transaction, id, thumbnailPng, html: null, rtf: null);

            write.Commit();
            CountChanged();
            return new Entry(id, label, sourceApp, createdAt)
            {
                Kind = EntryKind.Image,
                ThumbnailPng = thumbnailPng,
                OriginalPath = originalPath,
                ImageWidth = width,
                ImageHeight = height,
            };
        }
        });

    /// <summary>
    /// Writes an entry's payload row, when there is one. Callers pass the
    /// transaction they already hold so the row and its payloads commit
    /// together; a NULL-only row is skipped — the side table has no row for
    /// the entries that never had anything to store.
    /// </summary>
    private void InsertBlobsIn(SqliteTransaction transaction, long id, byte[]? thumbnail, string? html, string? rtf)
    {
        if (thumbnail is null && html is null && rtf is null)
        {
            return;
        }

        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO entry_blobs (entry_id, thumbnail, html, rtf)
            VALUES ($id, $thumbnail, $html, $rtf);
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$thumbnail", (object?)thumbnail ?? DBNull.Value);
        command.Parameters.AddWithValue("$html", (object?)html ?? DBNull.Value);
        command.Parameters.AddWithValue("$rtf", (object?)rtf ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Forgets where an original used to be, once retention has deleted it.
    /// The entry and its thumbnail are untouched.
    /// </summary>
    public void ClearOriginal(long id)
        => Write(() =>
        {
            lock (_gate)
            {
                using var command = _connection.CreateCommand();
                command.CommandText = "UPDATE entries SET original_path = NULL WHERE id = $id;";
                command.Parameters.AddWithValue("$id", id);
                command.ExecuteNonQuery();
            }
        });

    /// <summary>
    /// Forgets where many originals used to be, in one statement and one
    /// transaction — same effect as calling <see cref="ClearOriginal"/> for
    /// each id, but one commit and one <see cref="Changed"/> for the whole
    /// set instead of one per row. Ids that do not exist are simply not
    /// touched. An empty collection is a no-op and reports nothing.
    /// </summary>
    public void ClearOriginals(IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0)
        {
            return;
        }

        Write(() =>
        {
            lock (_gate)
            {
                using var command = _connection.CreateCommand();
                command.CommandText = """
                    UPDATE entries
                    SET original_path = NULL
                    WHERE id IN (SELECT value FROM json_each($ids));
                    """;
                command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(ids));
                command.ExecuteNonQuery();
            }
        });
    }

    /// <summary>
    /// 记下图里认出来的字（评审 2026-10-16 F-07；空串 = 认过、没有字）。**不发 Changed**：后台一张张认图时，
    /// 每认完一张就让窄条和历史窗口整个重读一遍不值当；全文索引由触发器当场更新，下次打开列表自然看得到。
    /// </summary>
    public void SetOcrText(long id, string text)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "UPDATE entries SET ocr_text = $text WHERE id = $id AND kind = $kind;";
            command.Parameters.AddWithValue("$text", text);
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$kind", (int)EntryKind.Image);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>还没认过字、原图还在的图片条目，新的在前，最多 <paramref name="limit"/> 条（给后台补认用）。</summary>
    public IReadOnlyList<(long Id, string OriginalPath)> ImagesAwaitingText(int limit)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT id, original_path FROM entries
                WHERE kind = $kind AND ocr_text IS NULL AND original_path IS NOT NULL
                ORDER BY created_at DESC, id DESC
                LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$kind", (int)EntryKind.Image);
            command.Parameters.AddWithValue("$limit", limit);

            var found = new List<(long, string)>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                found.Add((reader.GetInt64(0), reader.GetString(1)));
            }

            return found;
        }
    }

    /// <summary>Every image entry that still has an original on disk.</summary>
    public IReadOnlyList<Entry> ImagesWithOriginals(bool keepFavorites = false, bool keepPinned = false)
    {
        lock (_gate)
        {
            return ImagesWhere($"original_path IS NOT NULL AND NOT ({ProtectedConditionFor(keepFavorites, keepPinned)})");
        }
    }

    /// <summary>Image entries with originals, created within the range.</summary>
    public IReadOnlyList<Entry> ImagesCreatedBetween(
        DateTimeOffset from, DateTimeOffset to, bool keepFavorites = false, bool keepPinned = false)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                SELECT {NarrowColumns},
                       {TagsColumn}
                FROM entries
                WHERE kind = $kind AND original_path IS NOT NULL
                  AND created_at BETWEEN $from AND $to
                  AND NOT ({ProtectedConditionFor(keepFavorites, keepPinned)});
                """;
            command.Parameters.AddWithValue("$kind", (int)EntryKind.Image);
            command.Parameters.AddWithValue("$from", from.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$to", to.ToUnixTimeMilliseconds());

            return ReadEntries(command);
        }
    }

    private IReadOnlyList<Entry> ImagesWhere(string condition)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"""
            SELECT {NarrowColumns},
                   {TagsColumn}
            FROM entries
            WHERE kind = $kind AND {condition};
            """;
        command.Parameters.AddWithValue("$kind", (int)EntryKind.Image);

        return ReadEntries(command);
    }

    /// <summary>Oldest originals first. A sweep advances even past locked files that remain eligible.</summary>
    public IReadOnlyList<Entry> ImagesWithOriginalsBefore(
        DateTimeOffset cutoff, int limit, bool keepFavorites = false, bool keepPinned = false, PageCursor? after = null)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                SELECT {NarrowColumns},
                       {TagsColumn}
                FROM entries
                WHERE kind = $kind AND original_path IS NOT NULL AND created_at < $cutoff
                  AND NOT ({ProtectedConditionFor(keepFavorites, keepPinned)})
                  AND (created_at, id) > ($afterTime, $afterId)
                ORDER BY created_at ASC, id ASC
                LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$kind", (int)EntryKind.Image);
            command.Parameters.AddWithValue("$cutoff", cutoff.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$afterTime", after?.CreatedAtMs ?? long.MinValue);
            command.Parameters.AddWithValue("$afterId", after?.Id ?? 0);
            command.Parameters.AddWithValue("$limit", limit);

            return ReadEntries(command);
        }
    }

    /// <summary>
    /// Writes many entries in one transaction. Appending them one by one costs
    /// a commit each, which turns a bulk write into a wait measured in minutes.
    /// </summary>
    public void AppendMany(IEnumerable<NewEntry> entries)
        => Write(() =>
        {
            lock (_gate)
        {
            using var write = BeginWrite();
            using var command = _connection.CreateCommand();
            command.Transaction = write.Transaction;
            command.CommandText = """
                INSERT INTO entries (text, source_app, created_at, sub_type)
                VALUES ($text, $sourceApp, $createdAt, $subtype);
                """;

            var text = command.Parameters.Add("$text", SqliteType.Text);
            var sourceApp = command.Parameters.Add("$sourceApp", SqliteType.Text);
            var createdAt = command.Parameters.Add("$createdAt", SqliteType.Integer);
            var subtype = command.Parameters.Add("$subtype", SqliteType.Text);

            foreach (var entry in entries)
            {
                text.Value = entry.Text;
                sourceApp.Value = (object?)entry.SourceApp ?? DBNull.Value;
                createdAt.Value = entry.CreatedAt.ToUnixTimeMilliseconds();

                // Classified at write time like every other path — the startup
                // backfill that used to sweep NULLs afterwards is gone (O-22).
                subtype.Value = SubtypeClassifier.Detect(entry.Text).ToString();
                command.ExecuteNonQuery();
            }

            write.Commit();
            CountChanged();
        }
        });

    /// <summary>
    /// The last thing copied, or null when the history is empty. Ordered by
    /// time alone: the pipeline's duplicate check asks "was this the previous
    /// copy", and a pinned entry from last week never is.
    /// </summary>
    public Entry? MostRecent()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                SELECT {NarrowColumns},
                       {TagsColumn}
                FROM entries
                ORDER BY created_at DESC, id DESC
                LIMIT 1;
                """;

            return ReadEntries(command).FirstOrDefault();
        }
    }

    /// <summary>
    /// Finds entries whose text contains <paramref name="query"/>, newest first.
    ///
    /// The trigram index answers three characters and up — Chinese included,
    /// which the default tokeniser cannot segment — with exact substring
    /// semantics. Shorter queries fall back to a LIKE scan of the narrow
    /// table: no trigram exists below three characters, so the index has
    /// nothing to say, and one or two characters over a narrow row is a cheap
    /// question.
    /// </summary>
    public IReadOnlyList<Entry> Search(string query, int limit, int offset = 0)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return [];
            }

            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                SELECT {NarrowColumns},
                       {TagsColumn}
                FROM entries
                WHERE {TextContains(query, command)} OR {ExpressionContains("$original")}
                ORDER BY pinned DESC, created_at DESC, id DESC
                LIMIT $limit OFFSET $offset;
                """;
            command.Parameters.AddWithValue("$limit", limit);
            command.Parameters.AddWithValue("$offset", offset);
            command.Parameters.AddWithValue("$original", $"%{EscapeForLike(query)}%");

            return ReadEntries(command);
        }
    }

    /// <summary>
    /// 置顶在前；搜索时完整正文匹配排在其余命中前，各组内仍按时间倒序。
    ///
    /// One query rather than filtering a search in memory: combining a keyword
    /// with a date range has to narrow the whole history, not just whatever
    /// the keyword happened to return first. Paged by cursor, like
    /// <see cref="Page(int, PageCursor?)"/>.
    /// </summary>
    public IReadOnlyList<Entry> Find(HistoryFilter filter, int limit, PageCursor? after = null)
    {
        lock (_gate)
        {
            var conditions = new List<string>();

            using var command = _connection.CreateCommand();

            var query = BuildFilterConditions(filter, command, conditions);
            var ranked = query is not null;
            if (query is not null) command.Parameters.AddWithValue("$exact", query.Phrase);
            AddCursorCondition(command, conditions, after, ranked);

            var where = conditions.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", conditions);

            command.CommandText = $"""
                SELECT {NarrowColumns}, {(ranked ? ExactHit + " AS exact_hit," : "")}
                       {TagsColumn}
                FROM entries
                {where}
                ORDER BY pinned DESC, {(ranked ? "exact_hit DESC," : "")} created_at DESC, id DESC
                LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$limit", limit);

            return ReadEntries(command, ranked);
        }
    }

    /// <summary>
    /// How many entries the filter matches in total — the number a filtered
    /// list's footer owes the user ("3 / 161 条"), which a paged list cannot
    /// know from memory: it only holds the loaded page.
    /// </summary>
    public int CountMatching(HistoryFilter filter)
    {
        lock (_gate)
        {
            var conditions = new List<string>();

            using var command = _connection.CreateCommand();

            BuildFilterConditions(filter, command, conditions);

            var where = conditions.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", conditions);

            command.CommandText = $"SELECT COUNT(*) FROM entries {where};";
            return Convert.ToInt32(command.ExecuteScalar());
        }
    }

    /// <summary>
    /// The WHERE clauses a filter compiles to, with their parameters bound onto
    /// <paramref name="command"/>. Shared by the paged reader and the counter
    /// so the two can never disagree about what a filter means.
    /// </summary>
    private static HistoryQuery? BuildFilterConditions(HistoryFilter filter, SqliteCommand command, List<string> conditions)
    {
        var query = HistoryQuery.Parse(filter.Query);
        if (query is not null)
        {
            // 每个词必须命中同一条记录中的任一字段。参数只按序号命名，用户文字不拼进 SQL。
            for (var i = 0; i < query.Terms.Count; i++)
            {
                var term = query.Terms[i];
                var match = TextContains(term, command, i);
                var field = $"$field{i}";
                command.Parameters.AddWithValue(field, $"%{EscapeForLike(term)}%");
                // 3+ 码点走索引分支（10WH 字段搜索）：note 走 entries_field_fts，source_app 走
                // 名表 + idx_entries_source_app。其余分支仍用 LIKE，语义与旧版逐条一致；2 码点及以下
                // 保留原来的 LIKE 路径（单字符 source_app 不参与，避免 e 匹配 explorer）。
                if (term.EnumerateRunes().Take(3).Count() == 3)
                {
                    var fts = $"$fts{i}";
                    command.Parameters.AddWithValue(fts, "\"" + term.Replace("\"", "\"\"") + "\"");
                    var source = term.Length > 1
                        ? $" OR source_app IN (SELECT name FROM entry_source_names WHERE name LIKE {field} ESCAPE '\\')"
                        : "";
                    conditions.Add($"({match} OR id IN (SELECT rowid FROM entries_field_fts WHERE entries_field_fts MATCH {fts}) OR {ExpressionContains(field)}{source})");
                }
                else
                {
                    // 只输入一个字母时，不让常见应用名淹没正文（例如 e 匹配 explorer）。
                    var source = term.Length > 1 ? $" OR source_app LIKE {field} ESCAPE '\\'" : "";
                    conditions.Add($"({match} OR {ExpressionContains(field)} OR note LIKE {field} ESCAPE '\\'{source})");
                }
            }
        }

        if (filter.Expressions is { } expression)
        {
            conditions.Add("expression_original IS NOT NULL");
            if (expression == ExpressionFilter.Terms) conditions.Add("expression_term = 1");
        }

        if (filter.Favorite is { } favoriteOnly && favoriteOnly)
        {
            conditions.Add("favorite = 1");
        }

        if (filter.From is { } from)
        {
            conditions.Add("created_at >= $from");
            command.Parameters.AddWithValue("$from", from.ToUnixTimeMilliseconds());
        }

        if (filter.To is { } to)
        {
            conditions.Add("created_at <= $to");
            command.Parameters.AddWithValue("$to", to.ToUnixTimeMilliseconds());
        }

        if (filter.Kind is { } kind)
        {
            conditions.Add("kind = $kind");
            command.Parameters.AddWithValue("$kind", (int)kind);
        }

        if (!string.IsNullOrWhiteSpace(filter.Tag))
        {
            conditions.Add("""
                id IN (SELECT et.entry_id FROM entry_tags et
                         JOIN tags t ON t.id = et.tag_id
                        WHERE t.name = $tag)
                """);
            command.Parameters.AddWithValue("$tag", filter.Tag.Trim());
        }

        if (filter.Subtype is { } subtype)
        {
            // One filter choice, two stored values: a "path" filter means
            // both local and UNC, because to the user they are one idea.
            if (subtype == EntrySubtype.LocalPath)
            {
                conditions.Add("sub_type IN ('LocalPath', 'UncPath')");
            }
            else
            {
                conditions.Add("sub_type = $subtype");
                command.Parameters.AddWithValue("$subtype", subtype.ToString());
            }
        }

        if (filter.Group is { } group)
        {
            conditions.Add("group_id = $group");
            command.Parameters.AddWithValue("$group", group);
        }

        return query;
    }

    /// <summary>
    /// A window onto the history, newest first. Every read path takes a limit:
    /// the history is never loaded into memory in one piece, however large it
    /// grows.
    /// </summary>
    /// <summary>
    /// A window onto the history, newest first. Every read path takes a limit:
    /// the history is never loaded into memory in one piece, however large it
    /// grows. The window is positioned by cursor — the sort key of the last
    /// row read — so a history that grows while the user scrolls neither
    /// repeats nor skips rows the way deep OFFSETs do.
    /// </summary>
    public IReadOnlyList<Entry> Page(int limit, PageCursor? after = null)
    {
        lock (_gate)
        {
            var conditions = new List<string>();

            using var command = _connection.CreateCommand();
            AddCursorCondition(command, conditions, after);

            var where = conditions.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", conditions);

            command.CommandText = $"""
                SELECT {NarrowColumns},
                       {TagsColumn}
                FROM entries
                {where}
                ORDER BY pinned DESC, created_at DESC, id DESC
                LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$limit", limit);

            return ReadEntries(command);
        }
    }

    /// <summary>
    /// The condition that continues a paged read after <paramref name="after"/>:
    /// row values compared against the index's own ordering, so the page is an
    /// index walk down from the cursor rather than a walk over everything
    /// above it — which is what OFFSET does, every page, again. Nothing is
    /// added for the first page.
    /// </summary>
    private const string ExactHit = "(pinned = 0 AND text = $exact COLLATE NOCASE)";

    private static void AddCursorCondition(SqliteCommand command, List<string> conditions, PageCursor? after, bool ranked = false)
    {
        if (after is not { } cursor)
        {
            return;
        }

        command.Parameters.AddWithValue("$cursorPinned", cursor.Pinned);
        command.Parameters.AddWithValue("$cursorCreatedAt", cursor.CreatedAtMs);
        command.Parameters.AddWithValue("$cursorId", cursor.Id);
        if (ranked)
        {
            command.Parameters.AddWithValue("$cursorExact", cursor.IsExactSearchHit ? 1 : 0);
            conditions.Add($"(pinned, {ExactHit}, created_at, id) < ($cursorPinned, $cursorExact, $cursorCreatedAt, $cursorId)");
        }
        else
        {
            conditions.Add("(pinned, created_at, id) < ($cursorPinned, $cursorCreatedAt, $cursorId)");
        }
    }

    public int Count()
    {
        lock (_gate)
        {
            // The narrow bar and library footer ask on every refresh; the
            // answer changes only when a write lands, and every write drops
            // the cache inside this same gate.
            if (_countCache is { } cached)
            {
                return cached;
            }

            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM entries;";
            _countCache = Convert.ToInt32(command.ExecuteScalar());
            return _countCache.Value;
        }
    }

    /// <summary>
    /// Called inside the gate by every write that can add or remove rows, so
    /// <see cref="Count"/>'s cache can never answer with a number the table
    /// has moved on from.
    /// </summary>
    private void CountChanged() => _countCache = null;

    /// <summary>
    /// The payloads for a page of entries, keyed by id. Lists deliberately
    /// read the narrow table; the window showing a page of thumbnails asks
    /// this once per page — a handful of primary-key lookups — instead of
    /// carrying every thumbnail through every list query.
    /// </summary>
    public IReadOnlyDictionary<long, EntryBlobs> BlobsOf(IReadOnlyCollection<long> ids)
    {
        lock (_gate)
        {
            if (ids.Count == 0)
            {
                return new Dictionary<long, EntryBlobs>();
            }

            var names = string.Join(", ", Enumerable.Range(0, ids.Count).Select(index => $"$id{index}"));
            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                SELECT entry_id, thumbnail, html, rtf
                FROM entry_blobs
                WHERE entry_id IN ({names});
                """;

            var index = 0;
            foreach (var id in ids)
            {
                command.Parameters.AddWithValue($"$id{index++}", id);
            }

            var blobs = new Dictionary<long, EntryBlobs>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                blobs[reader.GetInt64(0)] = new EntryBlobs(
                    reader.GetInt64(0),
                    reader.IsDBNull(1) ? null : (byte[])reader[1],
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3));
            }

            return blobs;
        }
    }

    /// <summary>
    /// Which of these ids have a non-empty stored thumbnail, without reading the
    /// blob bytes themselves. The bar asks once per page (a primary-key lookup per
    /// image id) so cards can be built knowing whether a placeholder can be decoded
    /// later, on demand, instead of reading every thumbnail at bind time (O-36).
    /// <c>length()</c> comes from the record header, so the overflow pages holding
    /// the PNG are not touched; an empty blob counts as no thumbnail, matching
    /// <see cref="AppIconCache"/>'s decoder, which treats an empty array as none.
    /// </summary>
    public IReadOnlySet<long> ThumbnailIds(IReadOnlyCollection<long> ids)
    {
        lock (_gate)
        {
            var thumbnailIds = new HashSet<long>();
            if (ids.Count == 0)
            {
                return thumbnailIds;
            }

            var names = string.Join(", ", Enumerable.Range(0, ids.Count).Select(index => $"$id{index}"));
            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                SELECT entry_id
                FROM entry_blobs
                WHERE entry_id IN ({names})
                  AND thumbnail IS NOT NULL
                  AND length(thumbnail) > 0;
                """;

            var index = 0;
            foreach (var id in ids)
            {
                command.Parameters.AddWithValue($"$id{index++}", id);
            }

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                thumbnailIds.Add(reader.GetInt64(0));
            }

            return thumbnailIds;
        }
    }

    /// <summary>
    /// Entries with their payloads attached, oldest id first, walking by id
    /// cursor — the export and merge-scan read. OFFSET paging would re-walk
    /// the whole table once per page at exactly the sizes that need exporting;
    /// a cursor reads each row once.
    /// </summary>
    public IReadOnlyList<Entry> EntriesWithBlobsAfter(long afterId, int limit)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                SELECT {NarrowColumns},
                       b.thumbnail, b.html, b.rtf,
                       {TagsColumn}
                FROM entries
                LEFT JOIN entry_blobs b ON b.entry_id = entries.id
                WHERE entries.id > $after
                ORDER BY entries.id
                LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$after", afterId);
            command.Parameters.AddWithValue("$limit", limit);

            return ReadEntriesWithBlobs(command);
        }
    }

    /// <summary>
    /// How many entries the current protection settings would spare — the
    /// number a confirmation owes the user before a bulk delete.
    /// </summary>
    public int CountProtected(bool keepFavorites, bool keepPinned)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM entries WHERE {ProtectedConditionFor(keepFavorites, keepPinned)};";
            return Convert.ToInt32(command.ExecuteScalar());
        }
    }

    /// <summary>The protected entries inside a time range — for a range delete's confirmation copy.</summary>
    public int CountProtectedBetween(
        DateTimeOffset from, DateTimeOffset to, bool keepFavorites, bool keepPinned)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                SELECT COUNT(*) FROM entries
                WHERE created_at BETWEEN $from AND $to
                  AND {ProtectedConditionFor(keepFavorites, keepPinned)};
                """;
            command.Parameters.AddWithValue("$from", from.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$to", to.ToUnixTimeMilliseconds());
            return Convert.ToInt32(command.ExecuteScalar());
        }
    }

    /// <summary>Returns whether there was anything to delete.</summary>
    public bool Delete(long id) => Delete(id, keepFavorites: false, keepPinned: false);

    /// <summary>Guard a bar action against marker changes since its card was drawn.</summary>
    public bool Delete(long id, bool keepFavorites, bool keepPinned)
        => Write(() =>
        {
            lock (_gate)
            {
                using var command = _connection.CreateCommand();
                command.CommandText = $"DELETE FROM entries WHERE id = $id AND NOT ({ProtectedConditionFor(keepFavorites, keepPinned)});";
                command.Parameters.AddWithValue("$id", id);
                var removed = command.ExecuteNonQuery() > 0;
                if (removed)
                {
                    CountChanged();
                }

                return removed;
            }
        });

    /// <summary>
    /// Deletes entries created within the range, both ends included.
    ///
    /// Protected entries — favourites and pins, when their switches are on —
    /// are spared: bulk deletes are the delete a user does not look at each
    /// row of, which is exactly where a marker worth keeping should count.
    /// </summary>
    public int DeleteCreatedBetween(
        DateTimeOffset from, DateTimeOffset to, bool keepFavorites = false, bool keepPinned = false)
        => Write(() =>
        {
            lock (_gate)
            {
                using var command = _connection.CreateCommand();
                command.CommandText = $"""
                    DELETE FROM entries
                    WHERE created_at BETWEEN $from AND $to
                      AND NOT ({ProtectedConditionFor(keepFavorites, keepPinned)});
                    """;
                command.Parameters.AddWithValue("$from", from.ToUnixTimeMilliseconds());
                command.Parameters.AddWithValue("$to", to.ToUnixTimeMilliseconds());
                var removed = command.ExecuteNonQuery();
                if (removed > 0)
                {
                    CountChanged();
                }

                return removed;
            }
        });

    /// <summary>
    /// The SQL that says an entry is protected — literally, so any caller can
    /// embed it without binding parameters by hand. The whole OR chain is
    /// wrapped: unwrapped, SQL precedence would read
    /// "range AND favourite" OR "pinned anywhere", which is not the promise.
    /// </summary>
    private static string ProtectedConditionFor(bool keepFavorites, bool keepPinned)
    {
        var clauses = new List<string>();
        if (keepFavorites)
        {
            clauses.Add("(favorite = 1)");
        }

        if (keepPinned)
        {
            clauses.Add("(pinned = 1)");
        }

        return clauses.Count == 0 ? "0" : $"({string.Join(" OR ", clauses)})";
    }

    /// <summary>
    /// Clears the history. Protected entries stay when their switches are on —
    /// "clear everything" is exactly the moment a user would rather keep the
    /// pile they so carefully starred — and the confirmation copy says so.
    /// </summary>
    public int DeleteAll(bool keepFavorites = false, bool keepPinned = false)
        => Write(() =>
        {
            lock (_gate)
            {
                using var command = _connection.CreateCommand();
                command.CommandText = $"DELETE FROM entries WHERE NOT ({ProtectedConditionFor(keepFavorites, keepPinned)});";
                var removed = command.ExecuteNonQuery();
                if (removed > 0)
                {
                    CountChanged();
                }

                return removed;
            }
        });

    /// <summary>
    /// Neutralises the wildcards LIKE would otherwise read in a user's query —
    /// an unescaped "%" would silently match the entire history.
    /// </summary>
    private static string EscapeForLike(string query)
        => query.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>
    /// The SQL that says "the text contains this query", with the query's
    /// parameter bound onto <paramref name="command"/>. Three characters and
    /// up is a trigram MATCH — the phrase is double-quoted and inner quotes
    /// doubled, so every character of a user's query (operators included) is
    /// taken literally rather than parsed as FTS syntax. Below three
    /// characters there is no trigram to match, and the narrow table is
    /// scanned the old way.
    /// </summary>
    private static string TextContains(string query, SqliteCommand command, int index = 0)
    {
        // FTS5 trigram 数 Unicode 码点，不是 UTF-16 长度（例如「😀图」只有两个）。
        if (query.EnumerateRunes().Take(3).Count() == 3)
        {
            command.Parameters.AddWithValue($"$ftsQuery{index}", "\"" + query.Replace("\"", "\"\"") + "\"");
            return $"id IN (SELECT rowid FROM entries_fts WHERE entries_fts MATCH $ftsQuery{index})";
        }

        // 图里认出来的字（评审 2026-10-16 F-07）短到全文索引够不着时，同样逐行比。
        command.Parameters.AddWithValue($"$textPattern{index}", $"%{EscapeForLike(query)}%");
        return $"(text LIKE $textPattern{index} ESCAPE '\\' OR ocr_text LIKE $textPattern{index} ESCAPE '\\')";
    }

    /// <summary>
    /// Moves an existing entry to the top of the history without creating a
    /// second copy of it.
    /// </summary>
    public void Touch(long id, DateTimeOffset at)
        => Write(() =>
        {
            lock (_gate)
            {
                using var command = _connection.CreateCommand();
                command.CommandText = "UPDATE entries SET created_at = $createdAt WHERE id = $id;";
                command.Parameters.AddWithValue("$createdAt", at.ToUnixTimeMilliseconds());
                command.Parameters.AddWithValue("$id", id);
                command.ExecuteNonQuery();
            }
        });

    public IReadOnlyList<Entry> Recent(int limit)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                SELECT {NarrowColumns},
                       {TagsColumn}
                FROM entries
                ORDER BY pinned DESC, created_at DESC, id DESC
                LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$limit", limit);

            return ReadEntries(command);
        }
    }

    /// <summary>A column written before an unknown value appeared — never worth a broken list over.</summary>
    private static EntrySubtype ParseSubtype(string? stored)
        => stored is not null && Enum.TryParse<EntrySubtype>(stored, out var parsed)
            ? parsed
            : EntrySubtype.None;

    /// <summary>
    /// Maps a narrow row — the columns <see cref="NarrowColumns"/> names, tags
    /// last. Payload columns are absent by design: an entry returned from a
    /// list query carries no thumbnail and no formatted forms, and the caller
    /// that needs them asks <see cref="BlobsOf"/> or <see cref="Get"/>.
    /// </summary>
    private static IReadOnlyList<Entry> ReadEntries(SqliteCommand command, bool ranked = false)
    {
        var entries = new List<Entry>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var entry = ReadNarrowRow(reader, reader.FieldCount - 1);
            entries.Add(ranked && reader.GetBoolean(reader.FieldCount - 2)
                ? entry with { IsExactSearchHit = true } : entry);
        }

        return entries;
    }

    /// <summary>
    /// Maps a row that joins <c>entry_blobs</c>: the narrow columns, then
    /// thumbnail/html/rtf, then the tags — the column order
    /// <see cref="EntriesWithBlobsAfter"/> and <see cref="Get"/> select.
    /// </summary>
    private static IReadOnlyList<Entry> ReadEntriesWithBlobs(SqliteCommand command)
    {
        var entries = new List<Entry>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            entries.Add(ReadNarrowRow(reader, reader.FieldCount - 1) with
            {
                ThumbnailPng = reader.IsDBNull(reader.FieldCount - 4) ? null : (byte[])reader[reader.FieldCount - 4],
                Html = reader.IsDBNull(reader.FieldCount - 3) ? null : reader.GetString(reader.FieldCount - 3),
                Rtf = reader.IsDBNull(reader.FieldCount - 2) ? null : reader.GetString(reader.FieldCount - 2),
            });
        }

        return entries;
    }

    /// <summary>
    /// Reads one row positioned by its tags column: everything before it is
    /// the narrow set, in <see cref="NarrowColumns"/> order. Field offsets are
    /// taken from the tags column backwards, so adding a narrow column never
    /// silently shuffles a reader.
    /// </summary>
    private static Entry ReadNarrowRow(SqliteDataReader reader, int tagsIndex)
    {
        return new Entry(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)))
        {
            Kind = (EntryKind)reader.GetInt32(4),
            OriginalPath = reader.IsDBNull(5) ? null : reader.GetString(5),
            IsPinned = reader.GetInt32(6) != 0,
            Subtype = ParseSubtype(reader.IsDBNull(7) ? null : reader.GetString(7)),
            Files = reader.IsDBNull(8) || reader.GetString(8).Length == 0
                ? []
                : reader.GetString(8).Split('\n'),
            Favorite = reader.GetInt32(9) != 0,
            Note = reader.IsDBNull(10) ? null : reader.GetString(10),
            UseCount = reader.GetInt32(11),
            GroupId = reader.IsDBNull(12) ? null : reader.GetInt64(12),
            TranslatedFrom = reader.IsDBNull(13) ? null : reader.GetInt64(13),
            ImageWidth = reader.GetInt32(14),
            ImageHeight = reader.GetInt32(15),
            OcrText = reader.IsDBNull(16) ? null : reader.GetString(16),
            Expression = reader.IsDBNull(17) ? null : new ExpressionInfo(reader.GetString(17),
                reader.IsDBNull(18) ? null : reader.GetString(18), reader.GetBoolean(19)),

            // Joined in rather than fetched per row: a list of a hundred
            // entries would otherwise be a hundred extra queries.
            Tags = reader.IsDBNull(tagsIndex)
                ? []
                : reader.GetString(tagsIndex).Split(TagSeparator, StringSplitOptions.RemoveEmptyEntries),
        };
    }

    /// <summary>
    /// Runs <paramref name="work"/> as one transaction: every write inside it
    /// lands together, or — when it throws — none does. Members that would
    /// open a transaction of their own join this one instead, since SQLite
    /// cannot nest them. The gate is held throughout and every other caller
    /// waits, so the work should be writes already prepared — never reading
    /// files or waiting on anything.
    ///
    /// The batch reports one <see cref="Changed"/> after it commits, however
    /// many writes are inside it; one that throws reports nothing.
    /// </summary>
    internal void RunInTransaction(Action work)
        => Write(() =>
        {
            lock (_gate)
            {
                if (_batch is not null)
                {
                    work();
                    return;
                }

                using var transaction = _connection.BeginTransaction();
                _batch = transaction;
                try
                {
                    work();
                    transaction.Commit();
                }
                finally
                {
                    _batch = null;
                }
            }
        });

    /// <summary>A write that spans statements: inside the open batch when there is one, else in its own transaction.</summary>
    private WriteScope BeginWrite()
        => _batch is { } open
            ? new WriteScope(open, owned: false)
            : new WriteScope(_connection.BeginTransaction(), owned: true);

    private readonly struct WriteScope(SqliteTransaction transaction, bool owned) : IDisposable
    {
        public SqliteTransaction Transaction => transaction;

        /// <summary>A joined write commits when its batch does, never on its own.</summary>
        public void Commit()
        {
            if (owned)
            {
                transaction.Commit();
            }
        }

        public void Dispose()
        {
            if (owned)
            {
                transaction.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _connection.Dispose();
        }
    }
}
