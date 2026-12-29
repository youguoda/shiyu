using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Shiyu.Core;

/// <summary>
/// 历史窗口多选动作的批量写入口（10WH）：收藏、置顶、标签、备注、归组、复制次数、
/// 删除与撤销恢复一次写完整批选中行。
///
/// 逐条公开方法（<see cref="SetFavorite"/> 等）保持原样：一次一条、一次一次广播。
/// 批量方法则把整批放进同一个事务（单条 SQL 优先，标签两条语句同事务），
/// 最外层 <see cref="Write{TResult}"/> 只广播一次 <see cref="Changed"/>，
/// 中途失败整批回滚、不广播。逐条循环的 N 次 fsync 与 N 次全窗重读由此消失。
/// </summary>
public sealed partial class EntryStore
{
    /// <summary>一个 JSON 数组参数代替 N 个占位符：两万条 id 也只有一条 SQL、一个参数。</summary>
    private static string JsonIds(IReadOnlyCollection<long> ids) => JsonSerializer.Serialize(ids);

    /// <summary>
    /// 在一次写帧里执行按 id 集合定位的 SQL。调用方必须已在 <see cref="Write{TResult}"/>
    /// 与 <see cref="lock"/>（<c>_gate</c>）之内；外层若有 <see cref="RunInTransaction"/>
    /// 则加入它，否则自己开事务提交。空集合不碰数据库，直接 0 行。
    /// </summary>
    private int ExecuteByIds(string sql, IReadOnlyCollection<long> ids, params (string Name, object Value)[] parameters)
    {
        if (ids.Count == 0)
        {
            return 0;
        }

        using var write = BeginWrite();
        using var command = _connection.CreateCommand();
        command.Transaction = write.Transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$ids", JsonIds(ids));
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var affected = command.ExecuteNonQuery();
        write.Commit();
        return affected;
    }

    /// <summary>批量收藏/取消收藏。返回匹配到的行数；不存在的 id 忽略，重复 id 只算一次。</summary>
    public int SetFavoriteMany(IReadOnlyCollection<long> ids, bool favorite)
        => Write(() =>
        {
            lock (_gate)
            {
                return ExecuteByIds(
                    "UPDATE entries SET favorite = $value WHERE id IN (SELECT value FROM json_each($ids));",
                    ids, ("$value", favorite ? 1 : 0));
            }
        });

    /// <summary>批量置顶/取消置顶。返回匹配到的行数；不存在的 id 忽略。</summary>
    public int SetPinnedMany(IReadOnlyCollection<long> ids, bool pinned)
        => Write(() =>
        {
            lock (_gate)
            {
                return ExecuteByIds(
                    "UPDATE entries SET pinned = $value WHERE id IN (SELECT value FROM json_each($ids));",
                    ids, ("$value", pinned ? 1 : 0));
            }
        });

    /// <summary>
    /// 批量记一次使用：每个存在的条目 <c>use_count + 1</c>（同一批里重复的 id 也只加一次），
    /// 返回匹配到的行数。
    /// </summary>
    public int BumpUseMany(IReadOnlyCollection<long> ids)
        => Write(() =>
        {
            lock (_gate)
            {
                return ExecuteByIds(
                    "UPDATE entries SET use_count = use_count + 1 WHERE id IN (SELECT value FROM json_each($ids));",
                    ids);
            }
        });

    /// <summary>批量设置/清除备注；trim 与空白即 null 的规则与 <see cref="SetNote"/> 相同。</summary>
    public int SetNoteMany(IReadOnlyCollection<long> ids, string? note)
        => Write(() =>
        {
            lock (_gate)
            {
                var trimmed = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
                return ExecuteByIds(
                    "UPDATE entries SET note = $value WHERE id IN (SELECT value FROM json_each($ids));",
                    ids, ("$value", (object?)trimmed ?? DBNull.Value));
            }
        });

    /// <summary>批量归组；<paramref name="groupId"/> 为 null 即移出分组，规则与 <see cref="SetEntryGroup"/> 相同。</summary>
    public int SetEntryGroupMany(IReadOnlyCollection<long> ids, long? groupId)
        => Write(() =>
        {
            lock (_gate)
            {
                return ExecuteByIds(
                    "UPDATE entries SET group_id = $value WHERE id IN (SELECT value FROM json_each($ids));",
                    ids, ("$value", (object?)groupId ?? DBNull.Value));
            }
        });

    /// <summary>
    /// 给整批条目加上同一个标签：标签名 trim 后为空则什么都不做；标签已存在时不重复建，
    /// 已经挂着的链接不重复计数。返回新增的关联数（与 <see cref="TryApplySuggestedTag"/> 同口径）。
    /// 不存在的 id 忽略（与 <c>JOIN entries</c> 保证不会撞外键）。
    /// </summary>
    public int AddTagMany(IReadOnlyCollection<long> ids, string tag)
        => Write(() =>
        {
            lock (_gate)
            {
                var name = tag.Trim();
                if (name.Length == 0 || ids.Count == 0)
                {
                    return 0;
                }

                using var write = BeginWrite();
                using (var insertTag = _connection.CreateCommand())
                {
                    insertTag.Transaction = write.Transaction;
                    // Only mint the tag word when at least one id names a live
                    // entry — a selection of vanished ids leaves no orphan tag.
                    insertTag.CommandText = """
                        INSERT OR IGNORE INTO tags (name)
                        SELECT $name
                        WHERE EXISTS (SELECT 1 FROM entries WHERE id IN (SELECT value FROM json_each($ids)));
                        """;
                    insertTag.Parameters.AddWithValue("$name", name);
                    insertTag.Parameters.AddWithValue("$ids", JsonIds(ids));
                    insertTag.ExecuteNonQuery();
                }

                int added;
                using (var link = _connection.CreateCommand())
                {
                    link.Transaction = write.Transaction;
                    link.CommandText = """
                        INSERT OR IGNORE INTO entry_tags (entry_id, tag_id)
                        SELECT json_each.value, tags.id
                        FROM json_each($ids)
                        JOIN entries ON entries.id = json_each.value
                        JOIN tags ON tags.name = $name;
                        """;
                    link.Parameters.AddWithValue("$ids", JsonIds(ids));
                    link.Parameters.AddWithValue("$name", name);
                    added = link.ExecuteNonQuery();
                }

                write.Commit();
                return added;
            }
        });

    /// <summary>
    /// 从整批条目上摘掉同一个标签：标签行本身保留（可能还挂在别的条目上），
    /// 返回摘掉的关联数。空白标签名与 <see cref="RemoveTag"/> 一样匹配不到任何标签。
    /// </summary>
    public int RemoveTagMany(IReadOnlyCollection<long> ids, string tag)
        => Write(() =>
        {
            lock (_gate)
            {
                if (ids.Count == 0)
                {
                    return 0;
                }

                return ExecuteByIds(
                    """
                    DELETE FROM entry_tags
                    WHERE tag_id IN (SELECT id FROM tags WHERE name = $name)
                      AND entry_id IN (SELECT value FROM json_each($ids));
                    """,
                    ids, ("$name", tag.Trim()));
            }
        });

    /// <summary>
    /// 批量删除，返回真正删掉的行数。保护开关与 <see cref="DeleteCreatedBetween"/> 同口径：
    /// 开着的收藏/置顶保护会把对应条目留下。FTS、entry_tags、entry_blobs 与
    /// translated_from 的触发器/级联照常随 DELETE 生效。
    /// </summary>
    public int DeleteMany(IReadOnlyCollection<long> ids, bool keepFavorites = false, bool keepPinned = false)
        => Write(() =>
        {
            lock (_gate)
            {
                var removed = ExecuteByIds(
                    $"""
                    DELETE FROM entries
                    WHERE id IN (SELECT value FROM json_each($ids))
                      AND NOT ({ProtectedConditionFor(keepFavorites, keepPinned)});
                    """,
                    ids);
                if (removed > 0)
                {
                    CountChanged();
                }

                return removed;
            }
        });

    /// <summary>
    /// 撤销删除的恢复入口：整批 <see cref="ImportEntry"/> 包在一个事务里，只广播一次
    /// <see cref="Changed"/>，中途失败整批回滚。返回成功导入的条数。
    /// </summary>
    public int ImportMany(IEnumerable<(Entry Entry, string? Group)> entries)
    {
        var imported = 0;
        RunInTransaction(() =>
        {
            foreach (var (entry, group) in entries)
            {
                ImportEntry(entry, group);
                imported++;
            }
        });
        return imported;
    }
}
