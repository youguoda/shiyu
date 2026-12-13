using Shiyu.Core;

namespace Shiyu.App;

/// <summary>Only the regex editor owns the pattern list. A settings import
/// or the onboarding window may replace the stored rules during an edit.</summary>
internal static class ExclusionEdits
{
    internal static string[] Patterns(AppSettings settings) =>
        [.. settings.ExclusionRules.Where(r => r.Kind == ExclusionRuleKind.ContentPattern).Select(r => r.Value)];

    internal static string[] ParsePatterns(string text) =>
        [.. text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.StartsWith("re:", StringComparison.OrdinalIgnoreCase) ? line[3..].Trim() : line)
            .Where(line => line.Length > 0)];

    internal static string[] MergePatterns(string[] original, string[] draft, string[] latest)
    {
        if (original.SequenceEqual(latest)) return draft;
        if (original.SequenceEqual(draft) || latest.SequenceEqual(draft)) return latest;

        // Keep the newly imported order. Do not bring back rules that
        // disappeared externally, or drop rules this editor never displayed.
        var removed = original.Except(draft, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var additions = draft.Except(original, StringComparer.Ordinal).Except(latest, StringComparer.Ordinal);
        return [.. latest.Where(pattern => !removed.Contains(pattern)), .. additions];
    }

    internal static AppSettings ApplyPatterns(AppSettings latest, string[] original, string[] draft)
    {
        var next = MergePatterns(original, draft, Patterns(latest));
        return latest with
        {
            ExclusionRules =
            [
                .. latest.ExclusionRules.Where(rule => rule.Kind == ExclusionRuleKind.SourceApp),
                .. next.Select(pattern => new StoredExclusionRule(ExclusionRuleKind.ContentPattern, pattern)),
            ],
        };
    }
}
