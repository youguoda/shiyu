using Shiyu.Core;

namespace Shiyu.Core.Tests;

public class TextChunksTests
{
    private const string Sample =
        "第一行 abc\r\n第二行 😀😀😀 foo bar baz " + "很长很长的行" + "\n\n结尾没有换行";

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(17)]
    [InlineData(30)]
    [InlineData(64)]
    [InlineData(1400)]
    public void Split_reassembles_the_original_exactly(int maxChars)
    {
        var chunks = TextChunks.Split(Sample, maxChars);

        Assert.NotEmpty(chunks);
        Assert.Equal(Sample, string.Concat(chunks));
        // 只有代理对/CRLF 落在极小的硬切点上时，块会比 maxChars 多带一个字符。
        Assert.All(chunks, chunk => Assert.InRange(chunk.Length, 1, maxChars + 1));
    }

    [Fact]
    public void Split_never_splits_a_surrogate_pair()
    {
        var text = string.Concat(Enumerable.Repeat("😀", 50));

        for (var maxChars = 1; maxChars <= 9; maxChars++)
        {
            var chunks = TextChunks.Split(text, maxChars);
            Assert.Equal(text, string.Concat(chunks));
            Assert.All(chunks, chunk =>
            {
                // A chunk never starts with a low surrogate nor ends with a high one.
                Assert.False(char.IsLowSurrogate(chunk[0]), $"chunk starts with low surrogate at maxChars={maxChars}");
                Assert.False(char.IsHighSurrogate(chunk[^1]), $"chunk ends with high surrogate at maxChars={maxChars}");
            });
        }
    }

    [Fact]
    public void Split_never_cuts_between_cr_and_lf()
    {
        var text = string.Concat(Enumerable.Repeat("line one\r\nline two\r\n", 20));

        for (var maxChars = 2; maxChars <= 12; maxChars++)
        {
            var chunks = TextChunks.Split(text, maxChars);
            Assert.Equal(text, string.Concat(chunks));
            Assert.All(chunks, chunk =>
            {
                Assert.False(chunk[^1] == '\r' && chunk.Length > 0 && chunk != "\r", "CR must stay with its LF");
            });
        }
    }

    [Fact]
    public void Split_prefers_a_newline_boundary_over_a_hard_cut()
    {
        var text = string.Join('\n', Enumerable.Range(0, 10).Select(i => $"line-{i:D2}-padding"));

        var chunks = TextChunks.Split(text, 40);

        Assert.Equal(text, string.Concat(chunks));
        Assert.All(chunks.SkipLast(1), chunk => Assert.EndsWith("\n", chunk));
        Assert.All(chunks, chunk => Assert.True(chunk.Length <= 40));
    }

    [Fact]
    public void Split_falls_back_to_whitespace_when_no_newline_is_near()
    {
        var text = string.Concat(Enumerable.Repeat("wordy words ", 30));

        var chunks = TextChunks.Split(text, 50);

        Assert.Equal(text, string.Concat(chunks));
        Assert.All(chunks, chunk => Assert.EndsWith(" ", chunk));
    }

    [Fact]
    public void Split_hard_cuts_a_long_unbroken_run()
    {
        var text = new string('x', 1000);

        var chunks = TextChunks.Split(text, 120);

        Assert.Equal(text, string.Concat(chunks));
        Assert.All(chunks.SkipLast(1), chunk => Assert.Equal(120, chunk.Length));
        Assert.Equal(40, chunks[^1].Length);
    }

    [Fact]
    public void Split_keeps_an_empty_text_empty_and_short_text_whole()
    {
        Assert.Empty(TextChunks.Split(string.Empty));
        Assert.Equal(["only one"], TextChunks.Split("only one"));
    }

    [Fact]
    public void Display_trims_one_boundary_newline_so_block_heights_match_the_whole()
    {
        var text = new string('a', 60) + "\n" + new string('b', 60) + "\n" + new string('c', 60);

        var chunks = TextChunks.Split(text, 80);
        var display = TextChunks.Display(text, 80);

        Assert.Equal(chunks.Count, display.Count);
        // Non-last chunks lose their trailing newline; the last one keeps its text.
        for (var i = 0; i < display.Count - 1; i++)
        {
            Assert.NotEqual('\n', display[i][^1]);
        }

        Assert.Equal(new string('c', 60), display[^1]);
    }

    [Fact]
    public void Display_drops_a_trailing_crlf_as_one_unit()
    {
        var text = string.Concat(Enumerable.Repeat("line\r\n", 60));

        var display = TextChunks.Display(text, 80);

        Assert.All(display.SkipLast(1), chunk => Assert.False(chunk.EndsWith('\r')));
        Assert.Equal(string.Concat(Enumerable.Repeat("line\r\n", 60)), string.Concat(TextChunks.Split(text, 80)));
    }

    [Fact]
    public void Display_never_empties_a_whitespace_only_chunk()
    {
        var text = new string(' ', 200);

        var display = TextChunks.Display(text, 80);

        Assert.Equal(TextChunks.Split(text, 80), display);
        Assert.All(display, chunk => Assert.NotEmpty(chunk));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("short text", false)]
    [InlineData("1234567890", false)]
    public void Short_text_stays_on_the_whole_block_path(string? text, bool expected)
    {
        Assert.Equal(expected, TextChunks.NeedsChunking(text));
    }

    [Fact]
    public void Text_past_the_threshold_is_chunked()
    {
        Assert.False(TextChunks.NeedsChunking(new string('x', TextChunks.ThresholdChars)));
        Assert.True(TextChunks.NeedsChunking(new string('x', TextChunks.ThresholdChars + 1)));
    }

    [Fact]
    public void Chunking_a_large_document_stays_linear_and_bounded()
    {
        var text = string.Concat(Enumerable.Repeat("The quick brown fox. 这是一段中文文本。\n", 60_000));

        var chunks = TextChunks.Split(text);

        Assert.Equal(text, string.Concat(chunks));
        Assert.True(chunks.Count > 500, $"expected many chunks, got {chunks.Count}");
        Assert.All(chunks, chunk => Assert.InRange(chunk.Length, 1, TextChunks.ChunkChars));
        Assert.True(chunks.Count(c => c.Length > TextChunks.ChunkChars) == 0);
    }
}
