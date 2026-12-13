namespace Shiyu.Core.Tests;

public sealed class ListPreviewTests
{
    [Fact]
    public void A_list_row_must_not_split_a_supplementary_character()
    {
        var prefix = new string('字', 299);
        Assert.Equal(prefix + "…", TranslationLogText.OneLine(prefix + "📚rest"));
        var fits = prefix[1..] + "📚";
        Assert.Equal(fits, TranslationLogText.OneLine(fits + " \t\n "));
        Assert.Equal(fits + "…", TranslationLogText.OneLine(fits + "\t next"));
    }

    [Fact]
    public void Building_a_short_preview_does_not_allocate_for_the_hidden_lines()
    {
        var text = string.Concat(Enumerable.Repeat("one two\tthree\r\n", 100_000));
        _ = TranslationLogText.OneLine(text);
        var start = GC.GetAllocatedBytesForCurrentThread();
        var preview = TranslationLogText.OneLine(text);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(301, preview.Length);
        Assert.StartsWith("one two three one two", preview);
        Assert.InRange(allocated, 0, 4096);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("\r\n\t  \n \u2003 ", "")]
    [InlineData("\t  中  间 \n \t \u00a0 end \t", "中  间 end")]
    [InlineData("a\r\nb\tc\u2003d", "a b c\u2003d")]
    public void Only_trim_the_edges_of_nonempty_parts(string text, string expected)
        => Assert.Equal(expected, TranslationLogText.OneLine(text));

    [Fact]
    public void The_ellipsis_uses_the_normalized_length_not_the_raw_input_length()
    {
        var prefix = new string('x', 298);
        var padding = new string(' ', 100_000);
        Assert.Equal(prefix, TranslationLogText.OneLine(padding + prefix + padding + "\t\n"));
        Assert.Equal(prefix + " y", TranslationLogText.OneLine(prefix + padding + "\n y "));
        Assert.Equal(prefix + " y…", TranslationLogText.OneLine(prefix + "\n y\t z "));
        Assert.Equal(prefix + "  …", TranslationLogText.OneLine(prefix + padding + "y"));
    }

    [Theory]
    [InlineData(300)]
    [InlineData(500)]
    public void Both_lists_keep_their_previous_normalization_and_length_except_for_split_pairs(int limit)
    {
        string Preview(string text) => limit == 500 ? ListPreview.Bar(text) : ListPreview.History(text);
        var random = new Random(184);
        string[] pieces = ["a", "  ", "拾语", "📚", " x ", "\r", "\n", "\t", "\u2003", "\r\n", "\u00a0"];
        foreach (var size in new[] { 0, 1, 200, limit - 2, limit - 1, limit, limit + 1 })
        {
            for (var i = 0; i < 50; i++)
            {
                var text = new string('a', size) + string.Concat(
                    Enumerable.Range(0, i * 10).Select(_ => pieces[random.Next(pieces.Length)]));
                var flat = string.Join(' ', text.Split(['\r', '\n', '\t'],
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                var end = flat.Length > limit && char.IsLowSurrogate(flat[limit]) ? limit - 1 : limit;
                Assert.Equal(flat.Length > limit ? flat[..end] + "…" : flat, Preview(text));
            }
        }
    }
}
