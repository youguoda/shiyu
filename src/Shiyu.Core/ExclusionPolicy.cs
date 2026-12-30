using System.Collections.Concurrent;
using System.Globalization;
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
///
/// User content rules are compiled once per pattern (shared process-wide) and
/// run on the linear-time <see cref="RegexOptions.NonBacktracking"/> engine
/// when they use only syntax that engine supports. A pathological pattern such
/// as <c>^(a+)+$</c> used to burn its full 50 ms timeout on every copy and
/// every logged translation; the DFA answers it in microseconds. Patterns the
/// DFA cannot express (lookaround, backreferences, atomic groups, conditionals,
/// balancing groups, <c>\G</c>) fall back to the backtracking engine with the
/// original 50 ms timeout, so their behaviour is exactly as before.
/// </summary>
public sealed class ExclusionPolicy
{
    /// <summary>
    /// A user-written pattern runs against every copy, so a pathological one
    /// could otherwise stall the clipboard. Matching is abandoned instead.
    /// Only the backtracking fallback needs this: the non-backtracking engine
    /// is linear in the input and never backtracks, so abandoning a match there
    /// could only lose a genuine exclusion.
    /// </summary>
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Compiled patterns are immutable and thread-safe, and policies are
    /// rebuilt cheaply all over the app (<see cref="AppSettings.BuildExclusionPolicy"/>
    /// on every settings change, batch item and trial). Sharing them keeps that
    /// rebuild cheap while still compiling each distinct pattern only once per
    /// process. Bounded so a pathological caller cannot grow it without limit.
    /// </summary>
    private static readonly ConcurrentDictionary<(string Pattern, string Culture), CompiledPattern> Compiled = new();

    private const int MaxCompiledPatterns = 256;

    private readonly List<ExclusionRule> _rules;
    private readonly object _gate = new();
    private int _version;
    private Cache? _cache;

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

    /// <summary>Content rules currently served by the backtracking fallback (tests pin the choice).</summary>
    internal int BacktrackingRuleCount
        => CacheFor(CultureInfo.CurrentCulture.Name).Rules.Count(rule => rule.Backtracking);

    public void Add(ExclusionRule rule)
    {
        lock (_gate)
        {
            if (_rules.Contains(rule)) return;
            _rules.Add(rule);
            _version++;
            Volatile.Write(ref _cache, null);
        }
    }

    public void Remove(ExclusionRule rule)
    {
        lock (_gate)
        {
            if (!_rules.Remove(rule)) return;
            _version++;
            Volatile.Write(ref _cache, null);
        }
    }

    public bool Excludes(ClipboardSnapshot snapshot) => Check(snapshot).Excluded;

    /// <summary>Stop at the same first hit for the recorder and the settings trial.</summary>
    public ExclusionCheck Check(ClipboardSnapshot snapshot, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (snapshot.ExcludedByMarker) return new(ExclusionMatch.Marker);
        var cache = CacheFor(CultureInfo.CurrentCulture.Name);
        var invalid = 0;
        var timedOut = 0;
        foreach (var rule in cache.Rules)
        {
            cancellation.ThrowIfCancellationRequested();
            if (rule.Kind == ExclusionRuleKind.SourceApp)
            {
                if (snapshot.SourceApp?.Contains(rule.Value, StringComparison.OrdinalIgnoreCase) == true)
                {
                    return new(rule.BuiltInApp ? ExclusionMatch.BuiltInApp : ExclusionMatch.SourceApp, 0, invalid, timedOut);
                }
                continue;
            }
            if (rule.Kind != ExclusionRuleKind.ContentPattern) continue;
            if (rule.Pattern is null)
            {
                // An invalid pattern cannot make every copy disappear.
                invalid++;
                continue;
            }
            try
            {
                if (rule.Pattern.IsMatch(snapshot.Text))
                    return new(ExclusionMatch.ContentPattern, rule.PatternNumber, invalid, timedOut);
            }
            catch (RegexMatchTimeoutException)
            {
                timedOut++;
            }
        }
        return new(ExclusionMatch.None, 0, invalid, timedOut);
    }

    private Cache CacheFor(string culture)
    {
        var current = Volatile.Read(ref _cache);
        if (current is not null && string.Equals(current.Culture, culture, StringComparison.Ordinal)) return current;
        return RebuildCache(culture);
    }

    private Cache RebuildCache(string culture)
    {
        while (true)
        {
            ExclusionRule[] rules;
            int version;
            lock (_gate)
            {
                rules = [.. _rules];
                version = _version;
            }

            var cached = new CachedRule[rules.Length];
            var patternNumber = 0;
            for (var i = 0; i < rules.Length; i++)
            {
                var rule = rules[i];
                switch (rule.Kind)
                {
                    case ExclusionRuleKind.SourceApp:
                        cached[i] = new(rule.Kind, rule.Value, null, 0, Backtracking: false, Presets.Contains(rule));
                        break;
                    case ExclusionRuleKind.ContentPattern:
                        patternNumber++;
                        var compiled = Compile(rule.Value, culture);
                        cached[i] = new(rule.Kind, rule.Value, compiled.Regex, patternNumber,
                            compiled.Backtracking, BuiltInApp: false);
                        break;
                    default:
                        // An unknown kind is ignored, exactly as the loop always did.
                        cached[i] = new(rule.Kind, rule.Value, null, 0, Backtracking: false, BuiltInApp: false);
                        break;
                }
            }

            lock (_gate)
            {
                // Rules changed while the patterns were being compiled: rebuild
                // instead of publishing a cache that has already been invalidated.
                if (version != _version) continue;
                var cache = new Cache(culture, cached);
                Volatile.Write(ref _cache, cache);
                return cache;
            }
        }
    }

    /// <summary>
    /// One pattern, one engine. NonBacktracking is tried first because it is
    /// linear in the input; if it rejects the syntax we keep the old
    /// backtracking regex with its timeout. Invalid syntax is decided by the
    /// backtracking engine so the "invalid pattern" count stays exactly what a
    /// user saw before.
    /// </summary>
    private static CompiledPattern Compile(string pattern, string culture)
    {
        var key = (pattern, culture);
        if (Compiled.TryGetValue(key, out var cached)) return cached;

        CompiledPattern compiled;
        try
        {
            var regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
            // NonBacktracking builds its DFA lazily on the first match. Force
            // that here so a syntax it defers rejecting falls back now rather
            // than throwing a NotSupportedException on the clipboard hot path.
            _ = regex.IsMatch(string.Empty);
            compiled = new CompiledPattern(regex, Backtracking: false);
        }
        catch (NotSupportedException)
        {
            // Lookaround, backreferences, atomic groups, conditionals, balancing
            // groups, \G and very large quantifiers are not supported. Let the
            // backtracking engine handle them exactly as before.
            compiled = CompileBacktracking(pattern);
        }
        catch (ArgumentException)
        {
            // NonBacktracking rejected the syntax as malformed. The backtracking
            // engine decides whether the pattern is actually invalid; if it
            // accepts it, it keeps working as it always did.
            compiled = CompileBacktracking(pattern);
        }

        if (Compiled.Count >= MaxCompiledPatterns) Compiled.Clear();
        Compiled.TryAdd(key, compiled);
        return compiled;
    }

    private static CompiledPattern CompileBacktracking(string pattern)
    {
        try
        {
            return new CompiledPattern(new Regex(pattern, RegexOptions.IgnoreCase, MatchTimeout), Backtracking: true);
        }
        catch (ArgumentException)
        {
            // An invalid pattern cannot make every copy disappear: counted as
            // invalid on each check without blinding the other rules.
            return default;
        }
    }

    private readonly record struct CompiledPattern(Regex? Regex, bool Backtracking);

    private readonly record struct CachedRule(
        ExclusionRuleKind Kind,
        string Value,
        Regex? Pattern,
        int PatternNumber,
        bool Backtracking,
        bool BuiltInApp);

    /// <summary>Immutable compiled view of one rules snapshot; matching never takes the lock.</summary>
    private sealed class Cache(string culture, CachedRule[] rules)
    {
        public string Culture { get; } = culture;
        public CachedRule[] Rules { get; } = rules;
    }
}
