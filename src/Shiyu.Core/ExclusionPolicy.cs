using System.Text.RegularExpressions;

namespace Shiyu.Core;

public enum ExclusionMatch { None, Marker, BuiltInApp, SourceApp, ContentPattern }

/// <summary>No source name, sample, matched substring or pattern survives in the result.</summary>
public readonly record struct ExclusionCheck(
    ExclusionMatch Match, int PatternNumber = 0, int InvalidPatterns = 0, int TimedOutPatterns = 0)
{
    public bool Excluded => Match != ExclusionMatch.None;
}

/// <summary>
/// Decides what never reaches the history.
///
/// The history is not encrypted, so this is the only thing standing between a
/// copied password and a plaintext row on disk that outlives the machine. It
/// therefore errs towards excluding: a rule that cannot be evaluated excludes
/// nothing (a broken rule must not blind the whole history), but anything an
/// application explicitly asked to be left alone is left alone.
/// </summary>
public sealed class ExclusionPolicy
{
    /// <summary>
    /// A user-written pattern runs against every copy, so a pathological one
    /// could otherwise stall the clipboard. Matching is abandoned instead.
    /// </summary>
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(50);

    private readonly List<ExclusionRule> _rules;

    public ExclusionPolicy() => _rules = [];

    public ExclusionPolicy(IEnumerable<ExclusionRule> rules) => _rules = [.. rules];

    /// <summary>
    /// What Shiyu ships with, so a fresh install is safe before the user has
    /// configured anything.
    ///
    /// Only password managers are listed, and only by application name. Guessing
    /// at "this looks like a secret" from the text itself was considered and
    /// rejected: it is unreliable in both directions, and every false positive
    /// punches a silent hole in the history the user cannot see or explain.
    /// Payment and banking applications are covered by the marker instead —
    /// they set it, and their window titles are far too varied to enumerate.
    /// </summary>
    public static IReadOnlyList<ExclusionRule> Presets { get; } =
    [
        ExclusionRule.ForSourceApp("KeePass"),
        ExclusionRule.ForSourceApp("KeePassXC"),
        ExclusionRule.ForSourceApp("KeeWeb"),
        ExclusionRule.ForSourceApp("1Password"),
        ExclusionRule.ForSourceApp("Bitwarden"),
        ExclusionRule.ForSourceApp("LastPass"),
        ExclusionRule.ForSourceApp("Dashlane"),
        ExclusionRule.ForSourceApp("Enpass"),
        ExclusionRule.ForSourceApp("RoboForm"),
        ExclusionRule.ForSourceApp("NordPass"),
        ExclusionRule.ForSourceApp("ProtonPass"),
    ];

    public static ExclusionPolicy WithPresets() => new(Presets);

    public IReadOnlyList<ExclusionRule> Rules => _rules;

    public void Add(ExclusionRule rule)
    {
        if (!_rules.Contains(rule))
        {
            _rules.Add(rule);
        }
    }

    public void Remove(ExclusionRule rule) => _rules.Remove(rule);

    public bool Excludes(ClipboardSnapshot snapshot) => Check(snapshot).Excluded;

    /// <summary>Stop at the same first hit for the recorder and the settings trial.</summary>
    public ExclusionCheck Check(ClipboardSnapshot snapshot, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (snapshot.ExcludedByMarker) return new(ExclusionMatch.Marker);
        var pattern = 0;
        var invalid = 0;
        var timedOut = 0;
        foreach (var rule in _rules)
        {
            cancellation.ThrowIfCancellationRequested();
            if (rule.Kind == ExclusionRuleKind.SourceApp &&
                snapshot.SourceApp?.Contains(rule.Value, StringComparison.OrdinalIgnoreCase) == true)
            {
                var match = Presets.Contains(rule) ? ExclusionMatch.BuiltInApp : ExclusionMatch.SourceApp;
                return new(match, 0, invalid, timedOut);
            }
            if (rule.Kind != ExclusionRuleKind.ContentPattern) continue;
            pattern++;
            try
            {
                if (Regex.IsMatch(snapshot.Text, rule.Value, RegexOptions.IgnoreCase, MatchTimeout))
                    return new(ExclusionMatch.ContentPattern, pattern, invalid, timedOut);
            }
            catch (ArgumentException)
            {
                // An invalid pattern cannot make every copy disappear.
                invalid++;
            }
            catch (RegexMatchTimeoutException)
            {
                timedOut++;
            }
        }
        return new(ExclusionMatch.None, 0, invalid, timedOut);
    }
}
