using System.Diagnostics;
using System.Globalization;
using Shiyu.Core;

namespace Shiyu.Core.Tests;

/// <summary>
/// 10WH: the translation panel only shows two lines of the original (and a
/// 320-wide ToolTip), yet it used to typeset the whole text in both. The
/// preview cut-offs are pure functions; these tests pin the unchanged short
/// path, the cut points, surrogate/CRLF safety, the count label and the cost.
/// </summary>
public class PanelTextPreviewTests
{
    [Fact]
    public void Short_text_comes_back_as_the_very_same_string()
    {
        foreach (var text in new[]
        {
            string.Empty,
            "Hello",
            "你好，世界",
            "第一行\r\n第二行\n第三行",
            "emoji 😀 and family 👩🏽‍💻 stay whole",
        })
        {
            Assert.Same(text, PanelTextPreview.ForOriginal(text));
            Assert.Same(text, PanelTextPreview.ForToolTip(text));
        }
    }

    [Fact]
    public void Exactly_the_threshold_is_still_returned_untouched()
    {
        var text = new string('a', PanelTextPreview.ThresholdChars);

        Assert.Same(text, PanelTextPreview.ForOriginal(text));
        Assert.Same(text, PanelTextPreview.ForToolTip(text));
    }

    [Fact]
    public void One_char_past_the_threshold_truncates_the_original_preview()
    {
        var text = new string('a', PanelTextPreview.ThresholdChars + 1);

        var preview = PanelTextPreview.ForOriginal(text);

        Assert.Equal(new string('a', PanelTextPreview.OriginalChars) + "…", preview);
        Assert.Equal(PanelTextPreview.OriginalChars + 1, preview.Length);
        Assert.EndsWith("…", preview);
    }

    [Fact]
    public void Tooltip_adds_an_invariant_culture_total_and_bounds_its_length()
    {
        // 100,000 must group with ASCII commas regardless of the machine's culture.
        var text = new string('x', 100_000);
        var toolTip = PanelTextPreview.ForToolTip(text);

        Assert.Equal(new string('x', PanelTextPreview.ToolTipChars) + "…（共 100,000 字）", toolTip);
        Assert.Contains("共 100,000 字", toolTip, StringComparison.Ordinal);
        Assert.DoesNotContain("共 100000 字", toolTip, StringComparison.Ordinal);
        Assert.Equal("100,000", 100_000.ToString("N0", CultureInfo.InvariantCulture));
        Assert.True(toolTip.Length < 400);

        var justOver = new string('x', PanelTextPreview.ThresholdChars + 1);
        Assert.EndsWith("…（共 4,001 字）", PanelTextPreview.ForToolTip(justOver));
    }

    [Fact]
    public void The_original_preview_never_cuts_a_surrogate_pair_in_half()
    {
        // The pair starts at index 599 and would be split by a 600-unit cut.
        var straddling = new string('a', 599) + "😀" + new string('b', 4000);
        var preview = PanelTextPreview.ForOriginal(straddling);

        Assert.Equal(new string('a', 599) + "…", preview);
        AssertNoLoneSurrogates(preview);

        // A pair that ends exactly on the cut stays whole.
        var aligned = new string('a', 598) + "😀" + new string('b', 4000);
        var kept = PanelTextPreview.ForOriginal(aligned);

        Assert.Equal(new string('a', 598) + "😀", kept[..^1]);
        Assert.EndsWith("…", kept);
        AssertNoLoneSurrogates(kept);
    }

    [Fact]
    public void The_tooltip_never_cuts_a_surrogate_pair_in_half()
    {
        var straddling = new string('a', 299) + "📚" + new string('b', 4000);
        var toolTip = PanelTextPreview.ForToolTip(straddling);

        Assert.Equal(new string('a', 299) + "…（共 4,301 字）", toolTip);
        AssertNoLoneSurrogates(toolTip);

        var aligned = new string('a', 298) + "📚" + new string('b', 4000);
        var kept = PanelTextPreview.ForToolTip(aligned);

        Assert.StartsWith(new string('a', 298) + "📚…", kept);
        AssertNoLoneSurrogates(kept);
    }

    [Fact]
    public void CRLF_at_the_cut_is_never_split_or_left_as_a_trailing_carriage_return()
    {
        // The cut sits between the '\r' at 599 and the '\n' at 600.
        var splitPair = new string('a', 599) + "\r\n" + new string('b', 4000);
        var preview = PanelTextPreview.ForOriginal(splitPair);

        Assert.Equal(new string('a', 599) + "…", preview);
        Assert.DoesNotContain('\r', preview);

        // A lone '\r' just before the cut is dropped rather than kept at the end.
        var loneReturn = new string('a', 599) + "\r" + new string('b', 4000);
        var trimmed = PanelTextPreview.ForOriginal(loneReturn);

        Assert.Equal(new string('a', 599) + "…", trimmed);
        Assert.DoesNotContain('\r', trimmed);

        // Same rule for the ToolTip cut at 300.
        var splitTip = new string('a', 299) + "\r\n" + new string('b', 4000);
        var toolTip = PanelTextPreview.ForToolTip(splitTip);

        Assert.Equal(new string('a', 299) + "…（共 4,301 字）", toolTip);
        Assert.DoesNotContain('\r', toolTip);

        var loneTip = new string('a', 299) + "\r" + new string('b', 4000);
        Assert.Equal(new string('a', 299) + "…（共 4,300 字）", PanelTextPreview.ForToolTip(loneTip));
    }

    [Fact]
    public void MB_sized_inputs_are_bounded_and_cheap()
    {
        foreach (var length in new[] { 1_000_000, 5_000_000 })
        {
            var text = new string('x', length);

            var watch = Stopwatch.StartNew();
            var preview = PanelTextPreview.ForOriginal(text);
            var toolTip = PanelTextPreview.ForToolTip(text);
            watch.Stop();

            var count = length.ToString("N0", CultureInfo.InvariantCulture);
            Assert.Equal(new string('x', PanelTextPreview.OriginalChars) + "…", preview);
            Assert.Equal(new string('x', PanelTextPreview.ToolTipChars) + $"…（共 {count} 字）", toolTip);
            Assert.Contains($"共 {count} 字", toolTip, StringComparison.Ordinal);
            // Generous bound: the work is O(prefix) and normally takes microseconds;
            // the old panel layout this replaces took 1.15 s / 5.53 s for these sizes.
            Assert.True(watch.ElapsedMilliseconds < 250,
                $"{length} chars preview+tooltip took {watch.ElapsedMilliseconds} ms");
        }
    }

    [Fact]
    public void Null_inputs_are_rejected_loudly()
    {
        Assert.Throws<ArgumentNullException>(() => PanelTextPreview.ForOriginal(null!));
        Assert.Throws<ArgumentNullException>(() => PanelTextPreview.ForToolTip(null!));
    }

    private static void AssertNoLoneSurrogates(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                Assert.True(i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]),
                    $"high surrogate at {i} is not followed by a low surrogate");
                i++;
            }
            else
            {
                Assert.False(char.IsLowSurrogate(text[i]), $"lone low surrogate at {i}");
            }
        }
    }
}
