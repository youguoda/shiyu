namespace Shiyu.Core;

public enum LogExportScope { Selected, Filtered, All }

public sealed class LogExportChangedException()
    : InvalidOperationException("记录已变化，未导出。请核对范围后重试。");

/// <summary>Only IDs cross the file picker. Re-read the chosen scope, never a larger fallback.</summary>
public sealed class LogExportPlan
{
    private readonly EntryStore _store;
    private readonly List<long> _selected;
    private readonly List<long>? _filtered;
    private readonly List<long> _all;

    internal LogExportPlan(EntryStore store, bool vocabularyOnly, List<long> selected, List<long>? filtered, List<long> all)
        => (_store, VocabularyOnly, _selected, _filtered, _all) = (store, vocabularyOnly, selected, filtered, all);

    public bool VocabularyOnly { get; }
    public int SelectedCount => _selected.Count;
    public int? FilteredCount => _filtered?.Count;
    public int AllCount => _all.Count;

    public IReadOnlyList<TranslationRecord> Read(LogExportScope scope)
    {
        var ids = scope switch
        {
            LogExportScope.Selected => _selected,
            LogExportScope.Filtered => _filtered,
            LogExportScope.All => _all,
            _ => throw new ArgumentOutOfRangeException(nameof(scope)),
        };
        if (ids is not { Count: > 0 }) throw new InvalidOperationException("没有可导出的记录。");
        var rows = _store.ReadTranslationLog(null, ids.Count, VocabularyOnly, ids);
        if (rows.Count != ids.Count || (VocabularyOnly && rows.Any(row => row.Word is null)))
            throw new LogExportChangedException();
        return rows;
    }

    public int Write(LogExportScope scope, TextWriter writer, ExportFormat format)
    {
        var rows = Read(scope);
        return VocabularyOnly
            ? VocabularyExport.Write(writer, rows, format)
            : TranslationLogExport.Write(writer, rows, format);
    }
}

public sealed partial class EntryStore
{
    private const string LogMatches = "(original LIKE $pattern ESCAPE '\\' OR translated LIKE $pattern ESCAPE '\\')";

    /// <summary>One SQLite snapshot, including matches outside the window's 1000-row display limit.</summary>
    public LogExportPlan PlanLogExport(string? query, bool vocabularyOnly, IEnumerable<long> selectedIds)
    {
        var selection = selectedIds.ToHashSet();
        var selected = new List<long>();
        var all = new List<long>();
        List<long>? filtered = string.IsNullOrWhiteSpace(query) ? null : [];
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                SELECT id, {(filtered is null ? "1" : LogMatches)}
                FROM translation_log
                {(vocabularyOnly ? "WHERE vocabulary IS NOT NULL" : "")};
                """;
            if (filtered is not null)
                command.Parameters.AddWithValue("$pattern", $"%{EscapeForLike(query!.Trim())}%");
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                all.Add(id);
                if (!reader.GetBoolean(1)) continue;
                filtered?.Add(id);
                if (selection.Contains(id)) selected.Add(id);
            }
        }
        return new LogExportPlan(this, vocabularyOnly, selected, filtered, all);
    }
}
