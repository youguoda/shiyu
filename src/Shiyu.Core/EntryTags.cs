using Microsoft.Data.Sqlite;

namespace Shiyu.Core;

/// <summary>Tagging and pinning, kept apart from the store's core reads and writes.</summary>
public sealed partial class EntryStore
{
    /// <summary>Refresh in-place edits without fetching a thumbnail or changing the row's search rank.</summary>
    internal Entry? WithCurrentMarkers(Entry row)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT favorite, note, group_id, use_count FROM entries WHERE id = $id;";
            command.Parameters.AddWithValue("$id", row.Id);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return null;
            return row with
            {
                Favorite = reader.GetBoolean(0),
                Note = reader.IsDBNull(1) ? null : reader.GetString(1),
                GroupId = reader.IsDBNull(2) ? null : reader.GetInt64(2),
                UseCount = reader.GetInt32(3),
            };
        }
    }

    /// <summary>
    /// Pins or unpins an entry. Pinned entries sort ahead of everything else,
    /// because the ones worth pinning are the ones reached for constantly and
    /// chronology stops helping with those.
    /// </summary>
    public void SetPinned(long id, bool pinned)
        => Write(() =>
        {
            lock (_gate)
            {
                using var command = _connection.CreateCommand();
                command.CommandText = "UPDATE entries SET pinned = $pinned WHERE id = $id;";
                command.Parameters.AddWithValue("$pinned", pinned ? 1 : 0);
                command.Parameters.AddWithValue("$id", id);
                command.ExecuteNonQuery();
            }
        });

    /// <summary>
    /// Favourites or unfavourites an entry. A favourite never moves the entry:
    /// belonging to a collection is the pin's job, a favourite only joins one.
    /// </summary>
    public void SetFavorite(long id, bool favorite)
        => Write(() =>
        {
            lock (_gate)
            {
                using var command = _connection.CreateCommand();
                command.CommandText = "UPDATE entries SET favorite = $favorite WHERE id = $id;";
                command.Parameters.AddWithValue("$favorite", favorite ? 1 : 0);
                command.Parameters.AddWithValue("$id", id);
                command.ExecuteNonQuery();
            }
        });

    /// <summary>Sets, rewrites, or (with null) removes an entry's note.</summary>
    public void SetNote(long id, string? note)
        => Write(() =>
        {
            lock (_gate)
            {
                var trimmed = string.IsNullOrWhiteSpace(note) ? null : note.Trim();

                using var command = _connection.CreateCommand();
                command.CommandText = "UPDATE entries SET note = $note WHERE id = $id;";
                command.Parameters.AddWithValue("$note", (object?)trimmed ?? DBNull.Value);
                command.Parameters.AddWithValue("$id", id);
                command.ExecuteNonQuery();
            }
        });

    /// <summary>
    /// Counts one more use — the entry was copied or pasted back into the
    /// world again.
    /// </summary>
    public void BumpUse(long id)
        => Write(() =>
        {
            lock (_gate)
            {
                using var command = _connection.CreateCommand();
                command.CommandText = "UPDATE entries SET use_count = use_count + 1 WHERE id = $id;";
                command.Parameters.AddWithValue("$id", id);
                command.ExecuteNonQuery();
            }
        });

    /// <summary>
    /// Attaches a tag, creating it if this is its first use. Comparison ignores
    /// case, so "Work" and "work" are one tag rather than two that look alike.
    /// </summary>
    public void AddTag(long entryId, string tag)
        => Write(() =>
        {
            var name = tag.Trim();
            if (name.Length == 0) return;
            using var write = BeginWrite();
            LinkTag([entryId], name, write.Transaction);
            write.Commit();
        });

    /// <summary>
    /// 建议针对模型实际收到的那一批。检查和写入在同一事务中，任一来源已失效则整批不动并返回 null；
    /// 成功时返回新建关联数，已存在的不重复计数。
    /// </summary>
    public int? TryApplySuggestedTag(IReadOnlyList<Entry> sources, string tag)
        => Write<int?>(() =>
        {
            var name = tag.Trim();
            if (sources.Count == 0 || name.Length == 0) return 0;
            using var write = BeginWrite();
            if (!MatchSources(sources, write.Transaction, default)) return null;
            var added = LinkTag(sources.Select(source => source.Id), name, write.Transaction);
            write.Commit();
            return added;
        });

    /// <summary>核对实际要发送或写回的来源，不读取图片、富文本或任何相邻记录。</summary>
    public bool HasCurrentSources(IReadOnlyList<Entry> sources, CancellationToken cancellation = default)
        => MatchSources(sources, null, cancellation);

    private bool MatchSources(IReadOnlyList<Entry> sources, SqliteTransaction? transaction, CancellationToken cancellation)
    {
        lock (_gate)
        {
            using var match = _connection.CreateCommand();
            match.Transaction = transaction;
            match.CommandText = """
                SELECT 1 FROM entries
                WHERE id = $id AND text = $text AND source_app IS $source AND created_at = $created
                    AND kind = $kind AND translated_from IS $from
                    AND expression_original IS $original AND expression_app IS $origin;
                """;
            var id = match.Parameters.Add("$id", SqliteType.Integer);
            var text = match.Parameters.Add("$text", SqliteType.Text);
            var app = match.Parameters.Add("$source", SqliteType.Text);
            var created = match.Parameters.Add("$created", SqliteType.Integer);
            var kind = match.Parameters.Add("$kind", SqliteType.Integer);
            var from = match.Parameters.Add("$from", SqliteType.Integer);
            var original = match.Parameters.Add("$original", SqliteType.Text);
            var origin = match.Parameters.Add("$origin", SqliteType.Text);
            foreach (var source in sources)
            {
                cancellation.ThrowIfCancellationRequested();
                id.Value = source.Id;
                text.Value = source.Text;
                app.Value = (object?)source.SourceApp ?? DBNull.Value;
                created.Value = source.CreatedAt.ToUnixTimeMilliseconds();
                kind.Value = (int)source.Kind;
                from.Value = (object?)source.TranslatedFrom ?? DBNull.Value;
                original.Value = (object?)source.Expression?.Original ?? DBNull.Value;
                origin.Value = (object?)source.Expression?.SourceApp ?? DBNull.Value;
                if (match.ExecuteScalar() is null) return false;
            }
            return true;
        }
    }

    private int LinkTag(IEnumerable<long> entryIds, string name, SqliteTransaction transaction)
    {
        using var insertTag = _connection.CreateCommand();
        insertTag.Transaction = transaction;
        insertTag.CommandText = "INSERT OR IGNORE INTO tags (name) VALUES ($name);";
        insertTag.Parameters.AddWithValue("$name", name);
        insertTag.ExecuteNonQuery();

        using var link = _connection.CreateCommand();
        link.Transaction = transaction;
        link.CommandText = """
            INSERT OR IGNORE INTO entry_tags (entry_id, tag_id)
            SELECT $entryId, id FROM tags WHERE name = $name;
            """;
        var id = link.Parameters.Add("$entryId", SqliteType.Integer);
        link.Parameters.AddWithValue("$name", name);
        var added = 0;
        foreach (var entryId in entryIds)
        {
            id.Value = entryId;
            added += link.ExecuteNonQuery();
        }

        return added;
    }

    /// <summary>
    /// Detaches a tag from one entry. The tag itself survives — it is almost
    /// certainly on other entries, and removing it here should not disturb them.
    /// </summary>
    public void RemoveTag(long entryId, string tag)
        => Write(() =>
        {
            lock (_gate)
            {
                using var command = _connection.CreateCommand();
                command.CommandText = """
                    DELETE FROM entry_tags
                    WHERE entry_id = $entryId
                      AND tag_id IN (SELECT id FROM tags WHERE name = $name);
                    """;
                command.Parameters.AddWithValue("$entryId", entryId);
                command.Parameters.AddWithValue("$name", tag.Trim());
                command.ExecuteNonQuery();
            }
        });

    public IReadOnlyList<string> TagsOf(long entryId)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT t.name
                FROM tags t
                JOIN entry_tags et ON et.tag_id = t.id
                WHERE et.entry_id = $entryId
                ORDER BY t.name;
                """;
            command.Parameters.AddWithValue("$entryId", entryId);

            return ReadNames(command);
        }
    }

    /// <summary>Every tag in use, for offering as choices.</summary>
    public IReadOnlyList<string> AllTags()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT DISTINCT t.name
                FROM tags t
                JOIN entry_tags et ON et.tag_id = t.id
                ORDER BY t.name;
                """;

            return ReadNames(command);
        }
    }

    /// <summary>
    /// Deletes a tag everywhere it is used. The entries themselves are
    /// untouched — losing content because a label was tidied away would be an
    /// unpleasant surprise.
    /// </summary>
    public void DeleteTag(string tag)
        => Write(() =>
        {
            lock (_gate)
            {
                using var command = _connection.CreateCommand();
                command.CommandText = "DELETE FROM tags WHERE name = $name;";
                command.Parameters.AddWithValue("$name", tag.Trim());
                command.ExecuteNonQuery();
            }
        });

    private static IReadOnlyList<string> ReadNames(SqliteCommand command)
    {
        var names = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }
}
