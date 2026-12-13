using System.Globalization;
using System.Text;

namespace Shiyu.Core.Tests;

// Deterministic and local. Each case is reproducible from its index rather
// than the outcome of a previous case or the machine's random state.
public sealed class TextBoundaryProperties
{
    private static readonly string[] Atoms =
    [
        "字", "𠀀", "あ", "Ａ", "A", "ß", "한", "अ", "Ж", "ب", "e\u0301", "👩🏽‍💻", "🇨🇳", "📚", "\uFE0F",
        " ", "   ", "\t", "\r", "\n", "\r\n", "\u00a0", "\u2003", "。", "？！", "…", ".", "!", "”", "）",
        "3.14", "http://example.invalid/", "a_b", "**", "```", "|", "---", "[x]", ">", "&amp;", "<br>", "\0",
    ];

    private static string Sample(int index, int maxAtoms = 440)
    {
        var random = new Random(121200 + index);
        var builder = new StringBuilder();
        for (int i = random.Next(maxAtoms); i > 0; i--) builder.Append(Atoms[random.Next(Atoms.Length)]);
        return builder.ToString();
    }

    [Fact]
    public void Generated_stream_slices_round_trip_exactly_and_obey_the_utf16_limit()
    {
        for (int i = 0; i < 256; i++)
        {
            var text = new string('a', i % 160) + Sample(i);
            var pieces = StreamingSlicer.Split(text);
            Assert.Equal(text, string.Concat(pieces));
            Assert.All(pieces, piece => Assert.InRange(piece.Length, 1, StreamingSlicer.MaxPieceChars));
            var boundaries = StringInfo.ParseCombiningCharacters(text).ToHashSet();
            var offset = 0;
            foreach (var piece in pieces)
            {
                Assert.Contains(offset, boundaries);
                offset += piece.Length;
            }
        }
    }

    [Theory]
    [InlineData("📚", 1)]
    [InlineData("👩🏽‍💻", 4)]
    [InlineData("e\u0301", 1)]
    [InlineData("🇨🇳", 2)]
    [InlineData("\r\n", 1)]
    public void Normal_limits_never_cut_a_text_element_in_half(string element, int overlap)
    {
        var stream = new string('a', StreamingSlicer.MaxPieceChars - overlap) + element + "tail";
        var pieces = StreamingSlicer.Split(stream);
        Assert.All(pieces, piece => Assert.InRange(piece.Length, 1, StreamingSlicer.MaxPieceChars));
        Assert.Contains(pieces, piece => piece.Contains(element));
        Assert.Equal(stream, string.Concat(pieces));

        var input = new string('b', FreeEngineChunker.FirstChunkChars - overlap) + element + "tail";
        var plan = FreeEngineChunker.Split(input);
        Assert.Contains(plan.Chunks, chunk => (chunk.Text + chunk.Separator).Contains(element));
        Assert.Equal(input, plan.Rebuild());
    }

    [Fact]
    public void A_hard_limit_still_makes_progress_on_one_oversized_text_element()
    {
        var input = "x" + new string('\u0301', 1200) + "end";
        var pieces = StreamingSlicer.Split(input);
        Assert.All(pieces, p => Assert.InRange(p.Length, 1, 160));
        Assert.Equal(input, string.Concat(pieces));
        var plan = FreeEngineChunker.Split(input);
        Assert.Equal(input, plan.Rebuild());
        Assert.InRange(plan.Chunks[0].Text.Length, 1, 150);
        Assert.All(plan.Chunks.Skip(1), chunk => Assert.InRange(chunk.Text.Length, 1, 400));
    }

    [Fact]
    public void A_lone_utf16_unit_is_not_silently_replaced_by_the_display_slicer()
    {
        var text = "A\uD800B\uDC00C";
        Assert.Equal(text, string.Concat(StreamingSlicer.Split(text)));
        Assert.Equal(text, FreeEngineChunker.Split(text).Rebuild());
        Assert.Equal(text, Assert.Single(SentenceAlign.Pair(text, "译文")).Original);
    }

    [Fact]
    public void Decimal_points_domains_and_trailing_quotes_do_not_delay_each_punctuation_mark()
    {
        const string text = "Download example.com v3.14. Really?! 他说“好了。”\r\n尾行";
        Assert.Equal(["Download example.com v3.14.", " Really?!", " 他说“好了。”", "\r\n", "尾行"],
            StreamingSlicer.Split(text));
        Assert.Single(StreamingSlicer.Split(new string('.', 150)));
    }

    [Fact]
    public void Budgets_must_be_large_enough_for_a_surrogate_pair()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FreeEngineChunker.Split("abc", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => FreeEngineChunker.Split("abc", 3, 1));
        Assert.Equal(["📚", "📚"], FreeEngineChunker.Split("📚📚", 2, 2).Chunks.Select(c => c.Text));
    }

    [Fact]
    public void Generated_engine_chunks_account_for_every_separator_and_never_send_blank_text()
    {
        var strict = new UTF8Encoding(false, true);
        for (int i = 0; i < 256; i++)
        {
            var text = Sample(i);
            var first = 8 + i % 143;
            var rest = 8 + i % 67;
            var plan = FreeEngineChunker.Split(text, first, rest);
            Assert.Equal(text, plan.Rebuild());
            Assert.True(string.IsNullOrWhiteSpace(plan.Prefix));
            foreach (var (index, chunk) in plan.Chunks.Index())
            {
                Assert.InRange(chunk.Text.Length, 1, index == 0 ? first : rest);
                Assert.Equal(chunk.Text.Trim(), chunk.Text);
                Assert.True(string.IsNullOrWhiteSpace(chunk.Separator));
                if (chunk.HardCut) Assert.Empty(chunk.Separator);
                Assert.True(strict.GetByteCount(chunk.Text) > 0);
            }
        }
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\r\n  ")]
    [InlineData("\u2028")]
    [InlineData("\u2029\t")]
    public void Paragraph_boundaries_survive_unspaced_translations(string separator)
        => Assert.Equal(separator, FreeEngineChunker.Between(separator, "第一段。", "第二段"));

    [Fact]
    public void A_han_extension_character_counts_as_one_ideograph_in_all_consumers()
    {
        const string text = "𠀀";
        Assert.Equal(TextScript.Han, LanguageGuess.FromText(text).Script);
        Assert.Equal(ContentKind.NativeLanguage, ContentClassifier.Classify(text));
        Assert.True(DictionaryWord.IsChineseWord(text));
        Assert.Equal(ReversePair.ChineseToEnglish, ReverseDirection.Detect("𠀀 fix"));
        Assert.Equal("", FreeEngineChunker.Between("", text, "next"));
        Assert.Equal("", FreeEngineChunker.Between("", "previous", text));
        Assert.Equal("𠀀𠀀", Assert.Single(SentenceAlign.Pair("𠀀\n𠀀", "example")).Original);
    }

    [Theory]
    [InlineData("× ÷")]
    [InlineData("・。…！")]
    [InlineData(" 1234 \u3000")]
    [InlineData("—\t🎉  ")]
    public void Punctuation_and_numbers_do_not_invent_a_language(string text)
    {
        Assert.Equal(TextScript.Unknown, LanguageGuess.FromText(text).Script);
        Assert.Equal(ContentKind.Mechanical, ContentClassifier.Classify(text));
    }

    [Fact]
    public void Script_and_content_are_stable_under_outer_whitespace_and_repeated_reads()
    {
        foreach (var text in Enumerable.Range(0, 256).Select(i => Sample(i)).Concat(
            [new string('中', 100_000), new string(' ', 100_000), string.Concat(Enumerable.Repeat("hello\n", 20_000))]))
        {
            var padded = "\r\n \t" + text + "\u2003";
            var kind = ContentClassifier.Classify(text);
            Assert.Equal(kind, ContentClassifier.Classify(padded));
            Assert.Equal(kind == ContentKind.NaturalLanguage, ContentClassifier.DeservesBadge(text));
            Assert.Equal(LanguageGuess.FromText(text), LanguageGuess.FromText(padded));
        }
    }

    [Fact]
    public void Unequal_pairs_keep_every_non_spacing_character_in_its_original_order()
    {
        static string Compact(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
        for (int i = 0; i < 160; i++)
        {
            var original = "start " + Sample(i);
            var translated = "开头 " + Sample(i + 1);
            var rows = SentenceAlign.Pair(original, translated);
            Assert.Equal(Compact(original), Compact(string.Concat(rows.Select(row => row.Original))));
            Assert.Equal(Compact(translated), Compact(string.Concat(rows.Select(row => row.Translated))));
            Assert.Equal(SentenceAlign.Pair(translated, original).Select(row => new SentencePair(row.Translated, row.Original)), rows);
        }
        for (int left = 1; left <= 17; left++)
        for (int right = 1; right <= 17; right++)
        {
            var rows = SentenceAlign.Pair(string.Concat(Enumerable.Repeat("原。", left)),
                string.Concat(Enumerable.Repeat("Text. ", right)));
            Assert.Equal(Math.Min(left, right), rows.Count);
        }
    }

    [Fact]
    public void Markdown_common_prefix_is_the_reusable_part_not_the_entire_incomplete_document()
    {
        for (int i = 0; i < 128; i++)
        {
            var text = Sample(i, 90);
            var final = MarkdownText.Parse(text);
            var again = MarkdownText.Parse(text);
            Assert.Equal(final.Count, MarkdownText.CommonPrefix(final, again));
            Assert.Equal(final.Count, again.Count);
            var boundaries = StringInfo.ParseCombiningCharacters(text);
            foreach (var split in boundaries.Where((_, index) => index % 17 == 0))
            {
                var prefix = text[..split];
                var partial = MarkdownText.Parse(prefix);
                var common = MarkdownText.CommonPrefix(partial, final);
                Assert.Equal(common, MarkdownText.CommonPrefix(final, partial));
                Assert.InRange(common, 0, Math.Min(partial.Count, final.Count));
                for (int j = 0; j < common; j++) Assert.True(MarkdownText.SameBlock(partial[j], final[j]));
                if (common < Math.Min(partial.Count, final.Count))
                    Assert.False(MarkdownText.SameBlock(partial[common], final[common]));
                _ = MarkdownText.Plain(prefix);
                _ = MarkdownText.PasteText(prefix);
            }
        }
    }
}
