using System.Text;
using Shiyu.Core;

namespace Shiyu.Core.Tests;

/// <summary>
/// The CF_HTML header is byte offsets into a mostly-ASCII prologue followed
/// by UTF-8 content — easy to get subtly wrong, and wrong offsets mean
/// pasting half a sentence or another page's fragments into a document.
/// </summary>
public class ClipboardHtmlTests
{
    [Fact]
    public void Wrapping_then_extracting_returns_the_original_fragment()
    {
        const string fragment = "<p>带格式的 <b>中文</b> 内容</p>";

        var wrapped = ClipboardHtml.WrapFragment(fragment);

        Assert.Equal(fragment, ClipboardHtml.ExtractFragment(Encoding.UTF8.GetBytes(wrapped)));
    }

    [Fact]
    public void Extracting_from_a_real_browser_header_takes_the_fragment()
    {
        // Shape as Chrome writes it; offsets are byte counts.
        var sample = Encoding.UTF8.GetBytes(
            "Version:0.9\r\nStartHTML:0000000105\r\nEndHTML:0000000187\r\n"
            + "StartFragment:0000000137\r\nEndFragment:0000000155\r\n"
            + "<html><body><!--StartFragment-->hello <i>world</i><!--EndFragment--></body></html>");
        Assert.Equal(187, sample.Length);
        Assert.Equal("hello <i>world</i>", ClipboardHtml.ExtractFragment(sample));
    }

    [Fact]
    public void A_headerless_payload_comes_back_whole()
    {
        const string bare = "<p>no header at all</p>";

        Assert.Equal(bare, ClipboardHtml.ExtractFragment(Encoding.UTF8.GetBytes(bare)));
    }

    [Fact]
    public void A_multibyte_fragment_survives_the_round_trip()
    {
        const string fragment = "<strong>日本語と English 混合</strong> emoji 🎉";

        var wrapped = ClipboardHtml.WrapFragment(fragment);

        Assert.Equal(fragment, ClipboardHtml.ExtractFragment(Encoding.UTF8.GetBytes(wrapped)));
    }

    [Fact]
    public void Independent_byte_offsets_describe_the_entire_html_and_the_fragment()
    {
        var random = new Random(121303);
        string[] samples = ["英", "é", "表格", "𠀀", "👩🏽‍💻", "<b>bold</b>", "\r\n", " ", "e\u0301", "🇨🇳"];
        for (int length = 1; length <= 200; length++)
        {
            var raw = string.Concat(Enumerable.Range(0, length).Select(_ => samples[random.Next(samples.Length)]));
            var wrapped = ClipboardHtml.WrapFragment(raw);
            var bytes = Encoding.UTF8.GetBytes(wrapped);
            var header = wrapped[..wrapped.IndexOf("<html>", StringComparison.Ordinal)].Split('\n');
            int Position(string name) => int.Parse(header.Single(line =>
                line.StartsWith(name + ":", StringComparison.Ordinal)).Split(':')[1]);
            Assert.Equal(bytes.Length, Position("EndHTML"));
            Assert.Equal((byte)'<', bytes[Position("StartHTML")]);
            Assert.Equal(raw, Encoding.UTF8.GetString(bytes[Position("StartFragment")..Position("EndFragment")]));
            Assert.Equal(raw, ClipboardHtml.ExtractFragment([.. bytes, 0]));
        }
    }

    [Fact]
    public void An_empty_fragment_is_not_an_instruction_to_paste_the_header()
        => Assert.Equal("", ClipboardHtml.ExtractFragment(Encoding.UTF8.GetBytes(ClipboardHtml.WrapFragment(""))));

    [Fact]
    public void Only_complete_header_lines_can_name_a_range()
    {
        const string markup = "<p>StartFragment:0000000001\nEndFragment:0000000004</p>";
        Assert.Equal(markup, ClipboardHtml.ExtractFragment(Encoding.UTF8.GetBytes(markup)));
        var wrapped = ClipboardHtml.WrapFragment("中文🪁");
        var bytes = Encoding.UTF8.GetBytes(wrapped);
        var start = Array.IndexOf(bytes, (byte)0xe4);
        Assert.True(start > 0);
        foreach (var offset in new[] { $"{start + 1:D10}", "0000000001", "9999999999", $"{start:D10}9" })
        {
            var broken = wrapped.Replace($"StartFragment:{start:D10}", $"StartFragment:{offset}");
            Assert.NotEqual(wrapped, broken);
            Assert.Equal(broken, ClipboardHtml.ExtractFragment(Encoding.UTF8.GetBytes(broken + "\0")));
        }
    }

    [Fact]
    public void Fragment_offsets_use_utf8_bytes_even_with_a_non_ascii_source_line()
    {
        const string format = "Version:1.0\r\nStartHTML:-1\r\nEndHTML:-1\r\nStartFragment: {0:D10}\r\nEndFragment: {1:D10}\r\nSourceURL:文档\r\n";
        const string fragment = "picked text";
        var start = Encoding.UTF8.GetByteCount(string.Format(format, 0, 0) + "<div>字");
        var encoded = string.Format(format, start, start + fragment.Length) + "<div>字" + fragment + "</div>";
        Assert.Equal(fragment, ClipboardHtml.ExtractFragment(Encoding.UTF8.GetBytes(encoded)));
    }

    [Fact]
    public void Damaged_headers_and_arbitrary_bytes_have_a_deterministic_fallback()
    {
        var random = new Random(121304);
        for (var i = 0; i < 256; i++)
        {
            var noise = new byte[random.Next(0, 512)];
            random.NextBytes(noise);
            var header = Encoding.ASCII.GetBytes($"Version:1.0\nStartFragment:{random.NextInt64()}\nEndFragment:-1\r\n");
            byte[] bytes = [.. header, .. noise, 0];
            Assert.Equal(Encoding.UTF8.GetString(bytes).TrimEnd('\0'), ClipboardHtml.ExtractFragment(bytes));
            Assert.Equal(ClipboardHtml.ExtractFragment(noise), ClipboardHtml.ExtractFragment(noise.ToArray()));
        }
    }
}
