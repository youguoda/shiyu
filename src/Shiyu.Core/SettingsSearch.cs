namespace Shiyu.Core;

/// <summary>One search hit: the item and where it lives, so results can say it.</summary>
public sealed record SettingsHit(
    SettingsItem Item,
    string PageTitle,
    string SectionTitle,
    string PageId);

/// <summary>
/// Search over the settings tree. Matching runs against labels, hints, the
/// handwritten keywords, and the page and section titles — the keywords are
/// the point: settings speak product ("图片保留") while users search their own
/// words ("多久删"), and only a hand-written bridge covers that distance.
///
/// Every whitespace-separated token must match somewhere (an AND over words),
/// so "删除 保护" narrows rather than floods. Results are capped: a search
/// that fills the screen stops being a search.
/// </summary>
public static class SettingsSearch
{
    public const int ResultCap = 12;

    public static IReadOnlyList<SettingsHit> Find(string query)
    {
        var tokens = query
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (tokens.Count == 0)
        {
            return [];
        }

        var hits = new List<(int Score, SettingsHit Hit)>();

        foreach (var page in SettingsSchema.Tree)
        {
            foreach (var section in page.Sections)
            {
                foreach (var item in section.Items)
                {
                    var score = 0;
                    foreach (var token in tokens)
                    {
                        var match = Relevance(token, item, page, section);
                        if (match == 0)
                        {
                            score = 0;
                            break;
                        }
                        score += match;
                    }
                    if (score > 0) hits.Add((score, new SettingsHit(item, page.Title, section.Title, page.Id)));
                }
            }
        }

        // Rank before truncation; a late exact label must beat earlier mentions
        // in explanatory text. Stable ordering preserves page order for ties.
        return hits.OrderByDescending(hit => hit.Score).Take(ResultCap).Select(hit => hit.Hit).ToList();
    }

    private static int Relevance(string token, SettingsItem item, SettingsPage page, SettingsSection section)
    {
        const StringComparison match = StringComparison.OrdinalIgnoreCase;
        if (item.Label.Equals(token, match)) return 5;
        if (item.Label.Contains(token, match)) return 4;
        if (item.KeywordList.Contains(token, StringComparer.OrdinalIgnoreCase)) return 3;
        if (item.KeywordList.Any(word => word.Contains(token, match))) return 2;
        return item.Hint?.Contains(token, match) == true || page.Title.Contains(token, match)
            || section.Title.Contains(token, match) ? 1 : 0;
    }
}
