namespace Shiyu.Core;

/// <summary>
/// What the user is narrowing the history down to. Every part is optional and
/// they combine: the point of filters here is finding "that image from last
/// week", which needs two of them at once.
/// </summary>
public sealed record HistoryFilter
{
    public static HistoryFilter None { get; } = new();

    /// <summary>正文、备注、来源和 OCR 间按词取交集。双引号包住整句时保留其中的空格。</summary>
    public string? Query { get; init; }

    /// <summary>Inclusive lower bound on when the entry was created.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Inclusive upper bound.</summary>
    public DateTimeOffset? To { get; init; }

    public EntryKind? Kind { get; init; }

    /// <summary>Only entries of this shape — links, colours, paths. Null means no subtype filter.</summary>
    public EntrySubtype? Subtype { get; init; }

    public ExpressionFilter? Expressions { get; init; }

    /// <summary>True narrows to favourites; false and null both mean no favourite filter.</summary>
    public bool? Favorite { get; init; }

    /// <summary>Only entries filed into this group. Null means no group filter.</summary>
    public long? Group { get; init; }

    /// <summary>Only entries carrying this tag. Blank means no tag filter.</summary>
    public string? Tag { get; init; }

    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Query) && From is null && To is null && Kind is null
        && Subtype is null && Expressions is null && Favorite != true && Group is null && string.IsNullOrWhiteSpace(Tag);
}

/// <summary>两窗共用同一解释。粘贴整段时不把每个单词都变成独立的数据库条件。</summary>
public sealed record HistoryQuery(string Phrase, IReadOnlyList<string> Terms)
{
    private const int MaxTerms = 8;

    public static HistoryQuery? Parse(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var phrase = query.Trim();
        if (phrase.Length > 2 && phrase[0] == '"' && phrase[^1] == '"')
        {
            var literal = phrase[1..^1];
            return new HistoryQuery(literal, [literal]);
        }

        var terms = phrase.Split([' ', '\t', '\u3000'], MaxTerms + 1, StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length > MaxTerms || phrase.Contains('\n') || phrase.Contains('\r'))
            return new HistoryQuery(phrase, [phrase]);

        return new HistoryQuery(phrase, terms.Distinct(StringComparer.Ordinal).ToArray());
    }

    /// <summary>每个词只取一个命中。多个词时压缩上下文，把空间留给其他字段。</summary>
    public IReadOnlyList<SearchHighlight> Highlights(Entry entry)
    {
        var hits = new List<SearchHighlight>(Terms.Count);
        foreach (var term in Terms)
        {
            var hit = Match(entry.Text, "正文", term) ?? Match(entry.Expression?.Original, "表达原文", term)
                ?? Match(entry.Note, "备注", term)
                ?? Match(entry.OcrText, "图中文字", term)
                ?? (term.Length > 1 ? Match(entry.SourceApp, "来源", term) : null);
            if (hit is not null) hits.Add(hit);
        }
        return hits;
    }

    private SearchHighlight? Match(string? text, string field, string term)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var index = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return null;

        var matchEnd = index + term.Length;
        var start = Math.Max(0, index - (Terms.Count == 1 ? 6 : 0));
        var end = Math.Min(text.Length, matchEnd + (Terms.Count == 1 ? 18 : 0));
        if (start > 0 && char.IsLowSurrogate(text[start])) start--;
        if (end < text.Length && char.IsLowSurrogate(text[end])) end++;
        var visibleEnd = Math.Min(matchEnd, index + 48);
        if (visibleEnd < matchEnd && char.IsLowSurrogate(text[visibleEnd])) visibleEnd++;
        static string OneLine(string part) => part.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        return new SearchHighlight(field,
            (start > 0 && Terms.Count == 1 ? "…" : "") + OneLine(text[start..index]),
            OneLine(text[index..visibleEnd]) + (visibleEnd < matchEnd ? "…" : ""),
            OneLine(text[matchEnd..end]) + (end < text.Length && Terms.Count == 1 ? "…" : ""));
    }
}

public sealed record SearchHighlight(string Field, string Before, string Value, string After);
