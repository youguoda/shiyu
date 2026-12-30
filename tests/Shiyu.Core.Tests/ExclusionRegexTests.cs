using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Shiyu.Core;

namespace Shiyu.Core.Tests;

/// <summary>
/// A user-written content rule used to re-run the backtracking engine on every
/// copy and every logged translation; a catastrophic pattern cost its full
/// 50 ms timeout each time (five such rules ~300 ms per copy). These tests pin
/// the compiled cache, the linear-time engine choice, the backtracking
/// fallback and the result/error-count semantics the settings trial shows.
/// </summary>
public class ExclusionRegexTests
{
    private static readonly TimeSpan OriginalTimeout = TimeSpan.FromMilliseconds(50);

    private static readonly ClipboardSnapshot Ordinary = new("hello world", "notepad", false);

    private static bool Reference(string pattern, string text)
        => Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase, OriginalTimeout);

    [Fact]
    public void Pathological_rules_answer_in_linear_time_instead_of_burning_the_timeout()
    {
        // Five catastrophic rules, the worst realistic user file: prior code
        // timed out on each (5 x ~62 ms = ~310 ms per Check); the DFA answers
        // the whole 128 KB token in a couple of milliseconds.
        var policy = new ExclusionPolicy(
            Enumerable.Range(0, 5).Select(_ => ExclusionRule.ForContentPattern("^(a+)+$")));
        var token = new string('a', 128 * 1024 - 1) + "X";

        // Warm: first match per process also builds the DFA.
        var warm = policy.Check(new ClipboardSnapshot(token, "notepad", false));
        Assert.False(warm.Excluded);
        Assert.Equal(0, warm.TimedOutPatterns);
        Assert.Equal(0, warm.InvalidPatterns);

        var best = double.MaxValue;
        for (var i = 0; i < 3; i++)
        {
            var watch = Stopwatch.StartNew();
            var check = policy.Check(new ClipboardSnapshot(token, "notepad", false));
            watch.Stop();
            Assert.False(check.Excluded);
            Assert.Equal(0, check.TimedOutPatterns);
            best = Math.Min(best, watch.Elapsed.TotalMilliseconds);
        }

        // Old implementation: ~310 ms (5 x 50 ms timeout + overhead).
        Assert.True(best < 10, $"5 pathological rules on 128 KB took {best:F2} ms; expected < 10 ms");
    }

    [Fact]
    public void A_pathological_rule_that_does_match_still_excludes_through_the_non_backtracking_engine()
    {
        var policy = new ExclusionPolicy([ExclusionRule.ForContentPattern("^(a+)+$")]);

        var hit = policy.Check(new ClipboardSnapshot(new string('a', 64), "notepad", false));
        Assert.Equal(ExclusionMatch.ContentPattern, hit.Match);
        Assert.Equal(1, hit.PatternNumber);
        Assert.Equal(0, hit.TimedOutPatterns);
        Assert.False(policy.Check(new ClipboardSnapshot(new string('a', 64) + "X", "notepad", false)).Excluded);
    }

    [Fact]
    public void Lookaround_and_backreference_rules_fall_back_to_backtracking_and_still_match()
    {
        var lookaround = new ExclusionPolicy([ExclusionRule.ForContentPattern("(?=.*a)(?=.*b)")]);
        Assert.True(lookaround.Excludes(new ClipboardSnapshot("ab", "notepad", false)));
        Assert.True(lookaround.Excludes(new ClipboardSnapshot("xxbxxaxx", "notepad", false)));
        Assert.False(lookaround.Excludes(new ClipboardSnapshot("aaa", "notepad", false)));
        Assert.Equal(1, lookaround.BacktrackingRuleCount);

        var backreference = new ExclusionPolicy([ExclusionRule.ForContentPattern(@"(a)\1")]);
        Assert.True(backreference.Excludes(new ClipboardSnapshot("aa", "notepad", false)));
        Assert.False(backreference.Excludes(new ClipboardSnapshot("ab", "notepad", false)));
        Assert.Equal(1, backreference.BacktrackingRuleCount);

        var plain = new ExclusionPolicy([ExclusionRule.ForContentPattern(@"^\d{6}$")]);
        Assert.Equal(0, plain.BacktrackingRuleCount);
    }

    [Fact]
    public void Syntax_the_non_backtracking_engine_rejects_but_backtracking_accepts_stays_valid()
    {
        // Quantifiers over ~1000 are accepted by the backtracking engine but
        // rejected by NonBacktracking's construction; such a rule must fall
        // back, not turn into an "invalid pattern".
        var policy = new ExclusionPolicy([ExclusionRule.ForContentPattern("a{100000}")]);
        var hit = policy.Check(new ClipboardSnapshot(new string('a', 100_000), "notepad", false));
        Assert.Equal(ExclusionMatch.ContentPattern, hit.Match);
        Assert.Equal(0, hit.InvalidPatterns);
        Assert.Equal(1, policy.BacktrackingRuleCount);
        Assert.False(policy.Excludes(new ClipboardSnapshot("short", "notepad", false)));
    }

    [Fact]
    public void Invalid_rules_are_counted_and_do_not_blind_the_other_rules()
    {
        var policy = new ExclusionPolicy([
            ExclusionRule.ForContentPattern("([unclosed"),
            ExclusionRule.ForContentPattern("tok-\\d+"),
            ExclusionRule.ForContentPattern("(?<=x"),
        ]);

        var missed = policy.Check(new ClipboardSnapshot("ordinary text", null, false));
        Assert.Equal(ExclusionMatch.None, missed.Match);
        Assert.Equal(2, missed.InvalidPatterns);

        var hit = policy.Check(new ClipboardSnapshot("my tok-42 here", null, false));
        Assert.Equal(ExclusionMatch.ContentPattern, hit.Match);
        // Numbering counts every content rule, valid or not, so the trial points
        // at rule 2; the trailing malformed rule is never reached after a hit,
        // exactly as the old first-hit loop stopped counting.
        Assert.Equal(2, hit.PatternNumber);
        Assert.Equal(1, hit.InvalidPatterns);
    }

    [Fact]
    public void A_backtracking_rule_that_times_out_is_counted_and_later_rules_still_run()
    {
        // Lookahead keeps this on the backtracking engine; nested quantifiers
        // then make it catastrophic on 30 a's followed by X (~62 ms timeout).
        var policy = new ExclusionPolicy([
            ExclusionRule.ForContentPattern("^(?=a)(a+)+$"),
            ExclusionRule.ForContentPattern("^kept-"),
            ExclusionRule.ForContentPattern("X$"),
        ]);
        Assert.Equal(1, policy.BacktrackingRuleCount);

        var timedOut = policy.Check(new ClipboardSnapshot(new string('a', 30) + "Y", null, false));
        Assert.False(timedOut.Excluded);
        Assert.Equal(1, timedOut.TimedOutPatterns);
        Assert.Equal(0, timedOut.InvalidPatterns);

        var hit = policy.Check(new ClipboardSnapshot("kept-value", null, false));
        Assert.Equal(ExclusionMatch.ContentPattern, hit.Match);
        Assert.Equal(2, hit.PatternNumber);
        Assert.Equal(0, hit.TimedOutPatterns);

        // The first rule times out, then the loop keeps going and rule 3 hits.
        var afterTimeout = policy.Check(new ClipboardSnapshot(new string('a', 30) + "X", null, false));
        Assert.Equal(ExclusionMatch.ContentPattern, afterTimeout.Match);
        Assert.Equal(3, afterTimeout.PatternNumber);
        Assert.Equal(1, afterTimeout.TimedOutPatterns);
    }

    [Fact]
    public void The_non_backtracking_engine_agrees_with_the_old_engine_on_a_fixed_sample_set()
    {
        string[] patterns =
        [
            @"^\d{6}$", @"^otp:\d{6}$", @"token-[0-9]+", @"\bword\b", "secret", "密码",
            "(?i)foo", "(?i)password|secret|token", @"^[A-Z]{2}\d{4}$", @"(?:otp|code):\s*\d{6}",
            @"sk-[a-zA-Z0-9]{20,}", @"^local-", @"\d{4}-\d{4}-\d{4}-\d{4}", @"[\w.+-]+@[\w-]+\.[\w.]+",
            @"^-----BEGIN", @"^(a+)+$", @"\p{L}+", @"(?<name>x)", @"[^a-z]+", "a{2,4}", @"\Aabc\z",
        ];
        string[] samples =
        [
            "", "a", "aa", "aaaaX", "abc", "xabc", "WORD", "word", "a word b", "secret", "SECRET",
            "密码", "我的密码", "token-123", "TOKEN-123", "token-123和中文mixed文本", "TOKEN-123和中文MIXED文本",
            "123456", "12345", "otp:123456", "CODE: 654321", "sk-abcdefghijklmnopqrst", "AB1234",
            "local-value", "LOCAL-value", "1234-5678-9012-3456", "a@b.com", "-----BEGIN", "-----begin",
            "foo", "FOO", "Foo", "x", "X", "中文ABC", "line1\nline2", "  spaced  ", "a.b-c_d",
        ];

        foreach (var pattern in patterns)
        {
            var policy = new ExclusionPolicy([ExclusionRule.ForContentPattern(pattern)]);
            foreach (var sample in samples)
            {
                var expected = Reference(pattern, sample);
                var actual = policy.Check(new ClipboardSnapshot(sample, null, false));
                Assert.Equal(expected, actual.Excluded);
                Assert.Equal(0, actual.InvalidPatterns);
                Assert.Equal(0, actual.TimedOutPatterns);
            }
        }
    }

    [Fact]
    public void Non_backtracking_and_backtracking_agree_on_a_deterministic_fuzz_set()
    {
        string[] patterns =
        [
            @"^\d{6}$", @"token-[0-9]+", @"\bword\b", "^(a+)+$", @"^[a-z]{2,8}$", @"(?i)file",
            "(?i)password|secret|token", @"^[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}$",
            @"\b\d{4}-\d{2}-\d{2}\b", "密码|secret", @"(?:ab|a)+c", @"^[\p{L}\p{N}]+$",
        ];
        var random = new Random(20261230);
        const string alphabet = "aAbBkKsSiI0123456789-_ .@:/中文密码éÉßσΣς\n\t";
        for (var i = 0; i < 300; i++)
        {
            var length = random.Next(0, 28);
            var chars = new char[length];
            for (var j = 0; j < length; j++) chars[j] = alphabet[random.Next(alphabet.Length)];
            var sample = new string(chars);
            foreach (var pattern in patterns)
            {
                var policy = new ExclusionPolicy([ExclusionRule.ForContentPattern(pattern)]);
                Assert.Equal(Reference(pattern, sample),
                    policy.Check(new ClipboardSnapshot(sample, null, false)).Excluded);
            }
        }
    }

    [Fact]
    public void Ignore_case_culture_behaviour_is_unchanged_and_follows_the_current_culture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            // One policy instance: switching culture must rebuild the compiled
            // view rather than serve the previous culture's case folding.
            var policy = new ExclusionPolicy([ExclusionRule.ForContentPattern("i")]);

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            Assert.True(policy.Excludes(new ClipboardSnapshot("I", null, false)));
            Assert.True(policy.Excludes(new ClipboardSnapshot("İ", null, false)));
            Assert.Equal(Reference("i", "I"), policy.Excludes(new ClipboardSnapshot("I", null, false)));

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            // Turkish: dotless I is not matched by "i" under IgnoreCase.
            Assert.False(policy.Excludes(new ClipboardSnapshot("I", null, false)));
            Assert.True(policy.Excludes(new ClipboardSnapshot("İ", null, false)));
            Assert.Equal(Reference("i", "I"), policy.Excludes(new ClipboardSnapshot("I", null, false)));

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            Assert.True(policy.Excludes(new ClipboardSnapshot("I", null, false)));
            Assert.Equal(Reference("i", "I"), policy.Excludes(new ClipboardSnapshot("I", null, false)));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void Adding_and_removing_content_rules_invalidates_the_compiled_cache()
    {
        var alpha = ExclusionRule.ForContentPattern("^alpha");
        var beta = ExclusionRule.ForContentPattern("^beta");
        var policy = new ExclusionPolicy([alpha]);

        var first = policy.Check(new ClipboardSnapshot("alpha-1", null, false));
        Assert.Equal(ExclusionMatch.ContentPattern, first.Match);
        Assert.Equal(1, first.PatternNumber);
        Assert.False(policy.Excludes(new ClipboardSnapshot("beta-1", null, false)));

        policy.Add(beta);
        policy.Add(beta); // duplicate is a no-op, not a second rule
        Assert.Equal(2, policy.Rules.Count);
        var added = policy.Check(new ClipboardSnapshot("beta-1", null, false));
        Assert.Equal(ExclusionMatch.ContentPattern, added.Match);
        Assert.Equal(2, added.PatternNumber);
        Assert.True(policy.Excludes(new ClipboardSnapshot("alpha-1", null, false)));

        policy.Remove(alpha);
        Assert.Single(policy.Rules);
        Assert.False(policy.Excludes(new ClipboardSnapshot("alpha-1", null, false)));
        var remaining = policy.Check(new ClipboardSnapshot("beta-1", null, false));
        Assert.Equal(ExclusionMatch.ContentPattern, remaining.Match);
        Assert.Equal(1, remaining.PatternNumber);

        // A malformed rule added later is counted without hiding the cached ones.
        policy.Add(ExclusionRule.ForContentPattern("([broken"));
        var invalid = policy.Check(new ClipboardSnapshot("unrelated", null, false));
        Assert.Equal(1, invalid.InvalidPatterns);

        policy.Remove(beta);
        policy.Remove(ExclusionRule.ForContentPattern("([broken"));
        Assert.Empty(policy.Rules);
        Assert.False(policy.Excludes(new ClipboardSnapshot("beta-1", null, false)));
        Assert.Equal(0, policy.Check(new ClipboardSnapshot("beta-1", null, false)).InvalidPatterns);
    }

    [Fact]
    public void An_unknown_rule_kind_is_ignored_without_renumbering_content_rules()
    {
        var policy = new ExclusionPolicy([
            ExclusionRule.ForContentPattern("^one"),
            new ExclusionRule((ExclusionRuleKind)99, "whatever"),
            ExclusionRule.ForContentPattern("^two"),
        ]);

        var check = policy.Check(new ClipboardSnapshot("two", null, false));
        Assert.Equal(ExclusionMatch.ContentPattern, check.Match);
        Assert.Equal(2, check.PatternNumber);
        Assert.Equal(0, check.InvalidPatterns);
        Assert.False(policy.Check(new ClipboardSnapshot("whatever", null, false)).Excluded);
    }

    [Fact]
    public void A_very_large_rule_set_keeps_matching_after_the_pattern_cache_is_trimmed()
    {
        // The process-wide compile cache is bounded (256). Walk past the bound
        // and confirm matching stays correct: trimming only forces recompiles.
        for (var i = 0; i < 270; i++)
        {
            var pattern = $@"^unique-{i}-token$";
            var policy = new ExclusionPolicy([ExclusionRule.ForContentPattern(pattern)]);
            Assert.True(policy.Excludes(new ClipboardSnapshot($"unique-{i}-token", null, false)));
            Assert.False(policy.Excludes(new ClipboardSnapshot($"unique-{i}-other", null, false)));
        }
    }

    [Fact]
    public async Task Concurrent_checks_while_rules_change_stay_safe_and_settle_on_the_final_rules()
    {
        var alpha = ExclusionRule.ForContentPattern("^alpha");
        var beta = ExclusionRule.ForContentPattern("^beta");
        var evil = ExclusionRule.ForContentPattern("^(a+)+$");
        var policy = new ExclusionPolicy([alpha, evil]);
        var snapshots = new[]
        {
            new ClipboardSnapshot("alpha-1", null, false),
            new ClipboardSnapshot("beta-1", null, false),
            new ClipboardSnapshot("ordinary", "notepad", false),
            new ClipboardSnapshot(new string('a', 40) + "X", null, false),
        };

        using var stop = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 6).Select(worker => Task.Run(() =>
        {
            var i = worker;
            while (!stop.IsCancellationRequested)
            {
                var check = policy.Check(snapshots[i++ % snapshots.Length]);
                Assert.InRange(check.InvalidPatterns, 0, 1);
                Assert.InRange(check.TimedOutPatterns, 0, 1);
            }
        })).ToArray();

        await Task.Run(() =>
        {
            for (var i = 0; i < 60; i++)
            {
                if (i % 3 == 0) policy.Add(beta);
                else if (i % 3 == 1) policy.Remove(alpha);
                else policy.Add(alpha);
            }
        });
        stop.Cancel();
        await Task.WhenAll(readers);

        policy.Remove(alpha);
        policy.Remove(evil);
        policy.Add(beta);
        Assert.Equal([beta], policy.Rules);
        var settled = policy.Check(new ClipboardSnapshot("beta-1", null, false));
        Assert.Equal(ExclusionMatch.ContentPattern, settled.Match);
        Assert.Equal(1, settled.PatternNumber);
        Assert.False(policy.Excludes(new ClipboardSnapshot("alpha-1", null, false)));
        Assert.False(policy.Excludes(new ClipboardSnapshot(new string('a', 40) + "X", null, false)));
    }
}
