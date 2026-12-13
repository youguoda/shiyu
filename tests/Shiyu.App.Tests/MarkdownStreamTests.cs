using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Shapes;
using Shiyu.Core;

namespace Shiyu.App.Tests;

[Collection(nameof(StaHost))]
public sealed class MarkdownStreamTests(StaHost ui)
{
    private static MarkdownBox Render(string source)
    {
        var box = new MarkdownBox { Style = (Style)Application.Current.FindResource("SelectableDocument") };
        box.Show(source, streaming: true);
        StaHost.Layout(box, 360);
        Assert.True(box.IsReadOnly);
        Assert.True(box.IsDocumentEnabled);
        return box;
    }

    private static void Select(Run run, string text, MarkdownBox box)
    {
        var index = run.Text.IndexOf(text, StringComparison.Ordinal);
        Assert.True(index >= 0);
        box.Selection.Select(run.ContentStart.GetPositionAtOffset(index),
            run.ContentStart.GetPositionAtOffset(index + text.Length));
        Assert.Equal(text, box.SelectedContent);
    }

    private static Run FirstRun(Block? block)
        => Assert.IsType<Run>(Assert.IsType<Paragraph>(block).Inlines.FirstInline);

    [Fact]
    public Task Growing_the_tail_keeps_settled_paragraphs_and_the_visible_selection() => ui.Run(() =>
    {
        var box = Render("Hello world\n\nlast");
        var first = box.Document.Blocks.FirstBlock;
        var last = box.Document.Blocks.LastBlock;
        Select(FirstRun(first), "world", box);
        box.Show("Hello world\n\nlast **part**", true);
        Assert.Same(first, box.Document.Blocks.FirstBlock);
        Assert.NotSame(last, box.Document.Blocks.LastBlock);
        Assert.Equal("world", box.EditableText);
        Assert.Equal("Hello world\n\nlast **part**", box.Shown);
    });

    [Theory]
    [InlineData("settled")]
    [InlineData("## heading")]
    [InlineData("```\nline 1\nline 2\n```")]
    [InlineData("- one\n- two")]
    [InlineData("> quoted")]
    [InlineData("---")]
    [InlineData("| a | b |\n| --- | --- |\n| 1 | 2 |")]
    public Task Appending_a_new_block_does_not_recreate_the_completed_tail(string source) => ui.Run(() =>
    {
        var box = Render(source);
        var first = box.Document.Blocks.FirstBlock!;
        var next = source + "\n\nnew paragraph";
        Assert.Equal(1, MarkdownText.CommonPrefix(MarkdownText.Parse(source), MarkdownText.Parse(next)));
        box.Show(next, true);
        Assert.Same(first, box.Document.Blocks.FirstBlock);
        Assert.Equal(2, box.Document.Blocks.Count);
        Assert.True(first.Margin.Bottom > 0);
        Assert.Equal(0, box.Document.Blocks.LastBlock!.Margin.Bottom);
        Assert.Equal("new paragraph", FirstRun(box.Document.Blocks.LastBlock).Text);
        Assert.IsType<InlineUIContainer>(Assert.IsType<Paragraph>(box.Document.Blocks.LastBlock).Inlines.LastInline);
    });

    [Theory]
    [InlineData("last")]
    [InlineData("- last")]
    [InlineData("> last")]
    [InlineData("---")]
    [InlineData("| a | b |\n| --- | --- |")]
    public Task Finishing_and_restarting_the_caret_preserves_identical_blocks(string text) => ui.Run(() =>
    {
        var box = Render(text);
        var original = box.Document.Blocks.FirstBlock;
        var count = box.Document.Blocks.Count;
        box.Show(text, true);
        Assert.Same(original, box.Document.Blocks.FirstBlock);
        box.Show(text, false);
        Assert.False(box.Streaming);
        Assert.Same(original, Assert.Single(box.Document.Blocks.Cast<Block>()));
        box.Show(text, true);
        Assert.Same(original, box.Document.Blocks.FirstBlock);
        Assert.Equal(count, box.Document.Blocks.Count);
        box.Show(text, false);
        Assert.Same(original, Assert.Single(box.Document.Blocks.Cast<Block>()));
    });

    [Fact]
    public Task The_caret_tracks_font_size_without_replacing_the_document() => ui.Run(() =>
    {
        var box = Render("some text");
        var tail = Assert.IsType<Paragraph>(box.Document.Blocks.LastBlock);
        var cursor = Assert.IsType<Rectangle>(Assert.IsType<InlineUIContainer>(tail.Inlines.LastInline).Child);
        box.FontSize = 22;
        StaHost.Layout(box, 320);
        Assert.Equal(22, cursor.Height);
        Assert.Equal(2, cursor.Width);
        box.Show(box.Shown, false);
        Assert.IsType<Run>(tail.Inlines.LastInline);
    });

    [Fact]
    public Task A_tail_selection_never_includes_appended_text_or_expands_to_all_after_replacement() => ui.Run(() =>
    {
        var box = Render("before choice");
        Select(FirstRun(box.Document.Blocks.LastBlock), "choice", box);
        box.Show("before choice and more", true);
        Assert.Equal("choice", box.EditableText);
        box.Show("changed response", false);
        Assert.True(box.Selection.IsEmpty);
        Assert.Equal("", box.SelectedContent);
        Assert.Equal("", box.EditableText);
        box.ResetSelection();
        Assert.Null(box.SelectedContent);
        Assert.Equal(box.Shown, box.EditableText);
    });

    [Fact]
    public Task Removing_the_first_stream_never_sends_the_next_document_as_a_lost_range() => ui.Run(() =>
    {
        var box = Render("alpha");
        Select(FirstRun(box.Document.Blocks.FirstBlock), "alpha", box);
        box.Show("", true);
        box.Show("unrelated next output", false);
        Assert.Equal("", box.EditableText);
        box.Clear();
        box.Show("new **document**", false);
        Assert.Equal("new **document**", box.EditableText);
    });

    [Fact]
    public Task A_selected_space_is_not_a_request_for_the_whole_document() => ui.Run(() =>
    {
        var box = Render("a b");
        Select(FirstRun(box.Document.Blocks.FirstBlock), " ", box);
        box.Show("a b continued", false);
        Assert.Equal(" ", box.EditableText);
    });

    [Fact]
    public Task A_table_reinterpretation_replaces_only_the_changed_block() => ui.Run(() =>
    {
        var box = Render("Intro.\n\n| a | b |");
        var first = box.Document.Blocks.FirstBlock;
        var old = box.Document.Blocks.LastBlock;
        box.Show(box.Shown + "\n| --- | --- |", true);
        Assert.Same(first, box.Document.Blocks.FirstBlock);
        Assert.NotSame(old, first!.NextBlock);
        Assert.IsType<Table>(first.NextBlock);
        Assert.IsType<Paragraph>(box.Document.Blocks.LastBlock);
        box.Show(box.Shown, false);
        Assert.Equal(2, box.Document.Blocks.Count);
        Assert.IsType<Table>(box.Document.Blocks.LastBlock);
    });

    [Fact]
    public Task A_cleared_read_only_result_keeps_no_previous_edit_history() => ui.Run(() =>
    {
        var box = Render("first");
        for (var i = 0; i < 32; i++) box.Show($"first\n\nchunk {i}", true);
        box.Show(box.Shown, false);
        box.Clear();
        Assert.False(box.CanUndo);
        Assert.False(box.CanRedo);
        Assert.Empty(box.Document.Blocks.Cast<Block>());
        Assert.Equal("", box.EditableText);
    });

    [Fact]
    public Task A_blank_suffix_changes_only_the_copyable_source_and_preserves_selection() => ui.Run(() =>
    {
        var box = Render("pick these words");
        var first = box.Document.Blocks.FirstBlock!;
        Select(FirstRun(first), "these", box);
        box.Show("pick these words\n\n", true);
        Assert.Same(first, box.Document.Blocks.FirstBlock);
        Assert.Equal("these", box.EditableText);
        box.Show(box.Shown, false);
        Assert.Same(first, box.Document.Blocks.FirstBlock);
        Assert.Equal("these", box.EditableText);
        box.ResetSelection();
        Assert.Equal("pick these words\n\n", box.EditableText);
    });

    [Theory]
    [InlineData("> ---")]
    [InlineData("> | a | b |\n> | --- | --- |\n> | 1 | 2 |")]
    [InlineData("- item\n\n  ---")]
    public Task A_nested_caret_paragraph_does_not_survive_settlement(string source) => ui.Run(() =>
    {
        var box = Render(source);
        var original = box.Document.Blocks.FirstBlock;
        for (var i = 0; i < 4; i++)
        {
            box.Show(source, true);
            box.Show(source, false);
        }
        Assert.Same(original, box.Document.Blocks.FirstBlock);
        var fresh = new MarkdownBox();
        fresh.Show(source, false);
        Assert.Equal(DocumentText(fresh), DocumentText(box));
    });

    [Fact]
    public Task Incremental_rich_content_matches_a_fresh_render_when_growing_and_shrinking() => ui.Run(() =>
    {
        const string source = """
            ## 角色

            你是一位**资深**的前端工程师。

            1. 用 *TypeScript* 写
            2. 对照 `code` 和 [文档](https://example.invalid/doc)

            ```ts
            const answer = 42;
            ```

            | a | b |
            | --- | --- |
            | 1 | 2 |

            > 引用

            ---
            """;
        var box = Render("");
        foreach (var count in Enumerable.Range(1, source.Length))
            box.Show(source[..count], true);
        box.Show(source, false);
        var fresh = new MarkdownBox();
        fresh.Show(source, false);
        Assert.Equal(DocumentText(fresh), DocumentText(box));
        Assert.Equal(fresh.Document.Blocks.Cast<Block>().Select(b => (b.GetType(), b.Margin)),
            box.Document.Blocks.Cast<Block>().Select(b => (b.GetType(), b.Margin)));
        var paste = MarkdownText.PasteText(box.EditableText);
        Assert.Contains("const answer = 42;", paste);
        Assert.DoesNotContain("```", paste);
        Assert.DoesNotContain("**", paste);
        var first = box.Document.Blocks.FirstBlock;
        box.Show("## 角色", false);
        Assert.Same(first, Assert.Single(box.Document.Blocks.Cast<Block>()));
        Assert.Equal(0, first!.Margin.Bottom);
        box.Show(source, false);
        Assert.Equal(DocumentText(fresh), DocumentText(box));
        Assert.Equal(fresh.Document.Blocks.FirstBlock!.Margin, first.Margin);
    });

    [Fact]
    public Task Generated_streams_settle_to_the_same_text_and_blocks_as_one_shot_rendering() => ui.Run(() =>
    {
        string[] fragments =
        [
            "## 结果", "段落 **café** 👩🏽‍💻", "```cs\nint x = 1;\n```", "```未闭合", "主标题\n===",
            "a | b\n--- | ---\n一 | 𠀀", "- [x] done\n- [ ] TODO", "> 引用\n> `code`",
            "文字 *e\u0301* 与 [链接](https://example.invalid)", "---", "1. 第一\n2. 第二", "**半段",
        ];
        var box = Render("");
        for (int seed = 0; seed < 32; seed++)
        {
            var random = new Random(121300 + seed);
            var source = string.Join(seed % 2 == 0 ? "\n\n" : "\r\n\r\n",
                Enumerable.Range(0, 5).Select(_ => fragments[random.Next(fragments.Length)]));
            var cuts = StringInfo.ParseCombiningCharacters(source);
            box.Clear();
            for (int i = 1; i < cuts.Length; i += random.Next(1, 12))
                box.Show(source[..cuts[i]], true);
            box.Show(source, true);
            box.Show(source, false);
            var fresh = new MarkdownBox { Style = box.Style };
            fresh.Show(source, false);
            Assert.Equal(DocumentText(fresh), DocumentText(box));
            Assert.Equal(fresh.Document.Blocks.Cast<Block>().Select(b => (b.GetType(), b.Margin)),
                box.Document.Blocks.Cast<Block>().Select(b => (b.GetType(), b.Margin)));
            Assert.Equal(source, box.EditableText);
        }
    });

    private static string DocumentText(MarkdownBox box) =>
        new TextRange(box.Document.ContentStart, box.Document.ContentEnd).Text;
}
