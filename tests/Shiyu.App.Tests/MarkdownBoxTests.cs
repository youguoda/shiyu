using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Shiyu.Core;
using FlowList = System.Windows.Documents.List;

namespace Shiyu.App.Tests;

// Match the MarkdownTextTests cases at the presentation boundary. Check
// actual FlowDocument elements, not a second invocation of the parser alone.
[Collection(nameof(StaHost))]
public sealed class MarkdownBoxTests(StaHost ui)
{
    private static MarkdownBox Render(string markdown, bool streaming = false)
    {
        var box = new MarkdownBox
        {
            Style = (Style)Application.Current.FindResource("SelectableDocument"),
            FontSize = 18,
        };
        TextBlock.SetLineHeight(box, 31);
        box.Show(markdown, streaming);
        StaHost.Layout(box, 340);
        // An unattached tree gets the RichTextBox template padding but no
        // automatic Loaded. Exercise the host's real padding correction.
        box.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        StaHost.Layout(box, 340);
        Assert.Equal(markdown, box.Shown);
        Assert.Equal(markdown, box.EditableText);
        Assert.Equal(new Thickness(0), box.Document.PagePadding);
        return box;
    }

    private static T Only<T>(string source) where T : Block =>
        Assert.IsType<T>(Assert.Single(Render(source).Document.Blocks.Cast<Block>()));

    private static string Visible(TextElement element) =>
        new TextRange(element.ContentStart, element.ContentEnd).Text.ReplaceLineEndings("\n");

    [Theory]
    [InlineData("")]
    [InlineData("  \n\n ")]
    public Task Empty_text_has_no_blocks(string source) => ui.Run(() =>
        Assert.Empty(Render(source).Document.Blocks.Cast<Block>()));

    [Theory]
    [InlineData("Hello, world. 你好。", "Hello, world. 你好。")]
    [InlineData("#hashtag 不是标题", "#hashtag 不是标题")]
    [InlineData("2 * 3 * 4 = 24", "2 * 3 * 4 = 24")]
    [InlineData("call snake_case_name now", "call snake_case_name now")]
    [InlineData("第一<br>第二 <b>粗</b>", "第一<br>第二 <b>粗</b>")]
    [InlineData("A &amp; B &lt; C", "A & B < C")]
    [InlineData(@"2\*3\*4 与 \#号", "2*3*4 与 #号")]
    [InlineData("这是 **还没写完", "这是 **还没写完")]
    [InlineData("![一张图](https://example.invalid/a.png)", "一张图")]
    public Task Literal_paragraphs_are_readable_without_interpreting_html_or_fetching_images(
        string source, string expected) => ui.Run(() =>
    {
        var paragraph = Only<Paragraph>(source);
        Assert.Equal(expected, Visible(paragraph));
        Assert.All(paragraph.Inlines.Cast<Inline>(), inline => Assert.IsType<Run>(inline));
        Assert.Equal(18, paragraph.FontSize);
    });

    [Fact]
    public Task Hard_breaks_blank_lines_and_indented_verse_keep_their_shape() => ui.Run(() =>
    {
        var box = Render("第一行\n第二行\n\n    缩进的一行\n    又一行");
        var paragraphs = box.Document.Blocks.Cast<Paragraph>().ToArray();
        Assert.Equal(2, paragraphs.Length);
        Assert.Equal("第一行\n第二行", Visible(paragraphs[0]));
        Assert.Single(paragraphs[0].Inlines.OfType<LineBreak>());
        Assert.Contains("缩进的一行", Visible(paragraphs[1]));
        Assert.Equal(new Thickness(0), paragraphs[1].Padding);
        Assert.Equal(0, paragraphs[1].Margin.Bottom);
    });

    [Theory]
    [InlineData(1, 1.33)]
    [InlineData(2, 1.2)]
    [InlineData(3, 1.1)]
    [InlineData(4, 1)]
    [InlineData(5, 1)]
    [InlineData(6, 1)]
    public Task Headings_follow_host_size_and_line_height(int level, double scale) => ui.Run(() =>
    {
        var box = Render(new string('#', level) + " heading");
        var heading = Assert.IsType<Paragraph>(box.Document.Blocks.FirstBlock);
        Assert.Equal("heading", Visible(heading));
        Assert.Equal(FontWeights.SemiBold, heading.FontWeight);
        Assert.Equal(18 * scale, heading.FontSize, 3);
        Assert.Equal(31 * scale, heading.LineHeight, 3);
        box.FontSize = 22;
        TextBlock.SetLineHeight(box, 38);
        StaHost.Layout(box, 280);
        Assert.Equal(22 * scale, heading.FontSize, 3);
        Assert.Equal(38 * scale, heading.LineHeight, 3);
    });

    [Fact]
    public Task Inline_styles_are_nested_and_selection_uses_visible_text() => ui.Run(() =>
    {
        var markdown = "**粗** 与 *斜* 与 ~~删~~ 与 `code` 与 ***都有***";
        var box = Render(markdown);
        var p = Assert.IsType<Paragraph>(box.Document.Blocks.FirstBlock);
        Assert.Equal("粗 与 斜 与 删 与 code 与 都有", Visible(p));
        var bold = p.Inlines.OfType<Span>().Single(span => Visible(span) == "粗");
        Assert.Equal(FontWeights.SemiBold, bold.FontWeight);
        Assert.IsType<Italic>(p.Inlines.OfType<Span>().Single(span => Visible(span) == "斜"));
        var strike = p.Inlines.OfType<Span>().Single(span => Visible(span) == "删");
        Assert.Contains(strike.TextDecorations, d => d.Location == TextDecorationLocation.Strikethrough);
        var code = p.Inlines.OfType<Run>().Single(run => run.Text == "code");
        Assert.Equal(16.2, code.FontSize, 3);
        Assert.Equal(Application.Current.FindResource("Font.Mono"), code.FontFamily);
        var nested = p.Inlines.OfType<Span>().Single(span => Visible(span) == "都有");
        var inner = Assert.Single(nested.Inlines.OfType<Span>());
        Assert.Equal(FontWeights.SemiBold, inner.FontWeight);
        Assert.Equal(FontStyles.Italic, inner.FontStyle);
        box.Selection.Select(bold.ContentStart, bold.ContentEnd);
        Assert.Equal("粗", box.EditableText);
        box.ResetSelection();
        Assert.Equal(markdown, box.EditableText);
    });

    [Fact]
    public Task Bullets_numbers_and_nested_lists_keep_their_structure() => ui.Run(() =>
    {
        var box = Render("- 外\n  - 内一\n  - 内二\n- 外二\n\n3. 丙\n4. 丁");
        var lists = box.Document.Blocks.Cast<FlowList>().ToArray();
        Assert.Equal(2, lists.Length);
        Assert.Equal(TextMarkerStyle.Disc, lists[0].MarkerStyle);
        Assert.Equal(2, lists[0].ListItems.Count);
        var inner = Assert.IsType<FlowList>(lists[0].ListItems.FirstListItem!.Blocks.LastBlock);
        Assert.Equal(2, inner.ListItems.Count);
        Assert.Equal(TextMarkerStyle.Decimal, lists[1].MarkerStyle);
        Assert.Equal(3, lists[1].StartIndex);
        Assert.Equal(2, lists[1].ListItems.Count);
    });

    [Fact]
    public Task A_mixed_task_list_keeps_ordinary_bullets_and_copyable_task_labels() => ui.Run(() =>
    {
        const string markdown = "- [ ] 待办\n- [x] 已办\n- 普通";
        var box = Render(markdown);
        var list = Assert.IsType<FlowList>(box.Document.Blocks.FirstBlock);
        var items = list.ListItems.Cast<ListItem>().Select(item => (Paragraph)item.Blocks.FirstBlock!).ToArray();
        Assert.Equal(3, items.Length);
        Assert.Equal(TextMarkerStyle.None, list.MarkerStyle);
        // TextRange inserts a tab for a list's marker column, even when
        // custom markers are used. Keep that structure, not private glyphs.
        Assert.Equal("\t• 普通", Visible(items[2]));
        box.Selection.Select(items[0].ContentStart, items[1].ContentEnd);
        Assert.Equal("\t☐ 待办\n\t☑ 已办", box.EditableText.ReplaceLineEndings("\n"));
        box.ResetSelection();
        Assert.Equal(markdown, box.EditableText);
    });

    [Fact]
    public Task A_task_in_a_numbered_list_keeps_the_other_numbers_and_the_visible_checkbox() => ui.Run(() =>
    {
        var list = Only<FlowList>("3. first\n4. [x] ready\n5. last");
        var items = list.ListItems.Cast<ListItem>().Select(item => (Paragraph)item.Blocks.FirstBlock!).ToArray();
        Assert.Equal("☑", Assert.IsType<Run>(items[1].Inlines.FirstInline).Text);
        Assert.Equal("\t3. first", Visible(items[0]));
        Assert.Equal("\t5. last", Visible(items[2]));
    });

    [Theory]
    [InlineData("```csharp\nvar a = 1;\n  var b = 2;\n```", "var a = 1;\n  var b = 2;")]
    [InlineData("```\nline one\nline tw", "line one\nline tw")]
    public Task Fenced_code_preserves_spacing_even_before_the_closing_fence(string markdown, string expected) => ui.Run(() =>
    {
        var code = Only<Paragraph>(markdown);
        Assert.Equal(expected, Visible(code));
        Assert.Equal(16.2, code.FontSize, 3);
        Assert.Equal(27.9, code.LineHeight, 3);
        Assert.Equal(Application.Current.FindResource("Font.Mono"), code.FontFamily);
        Assert.Equal(Application.Current.FindResource("Brush.SurfaceInput"), code.Background);
    });

    [Fact]
    public Task Quotes_and_rules_are_structural_not_literal_markers() => ui.Run(() =>
    {
        var box = Render("> 引一句\n> **还有**\n\n---\n\n下");
        var quote = Assert.IsType<Section>(box.Document.Blocks.FirstBlock);
        Assert.True(quote.BorderThickness.Left > 0);
        Assert.Equal("引一句\n还有", Visible(Assert.Single(quote.Blocks.Cast<Paragraph>())));
        Assert.IsType<Border>(Assert.IsType<BlockUIContainer>(quote.NextBlock).Child);
        Assert.Equal("下", Visible(box.Document.Blocks.LastBlock!));
        Assert.Equal("引一句\n还有\n\n下", MarkdownText.PasteText(box.Shown));
    });

    [Fact]
    public Task Tables_preserve_headers_alignment_nested_styles_and_plain_paste() => ui.Run(() =>
    {
        const string source = "| 词 | 释义 | 次数 |\n|:---|:---:|---:|\n| **apple** | 苹果 | 3 |\n| pear | 梨 | 1 |";
        var table = Only<Table>(source);
        var group = Assert.Single(table.RowGroups.Cast<TableRowGroup>());
        Assert.Equal(3, group.Rows.Count);
        Assert.Equal(3, table.Columns.Count);
        Assert.Equal(FontWeights.SemiBold, group.Rows[0].FontWeight);
        foreach (var row in group.Rows)
            Assert.Equal([TextAlignment.Left, TextAlignment.Center, TextAlignment.Right],
                row.Cells.Select(cell => cell.Blocks.FirstBlock!.TextAlignment));
        var first = Assert.IsType<Paragraph>(group.Rows[1].Cells[0].Blocks.FirstBlock);
        Assert.Equal("apple", Visible(first));
        Assert.Equal(FontWeights.SemiBold, first.Inlines.FirstInline!.FontWeight);
        Assert.Equal("词\t释义\t次数\napple\t苹果\t3\npear\t梨\t1", MarkdownText.PasteText(source));
    });

    [Theory]
    [InlineData("https://example.invalid/doc", true)]
    [InlineData("http://example.invalid/a?b=c", true)]
    [InlineData("mailto:someone@example.invalid", true)]
    [InlineData("relative/path", false)]
    [InlineData("file:///local.txt", false)]
    [InlineData("custom:example", false)]
    public Task Only_supported_links_are_navigable_without_opening_any_target(string url, bool navigable) => ui.Run(() =>
    {
        var link = Assert.Single(Only<Paragraph>($"[文档]({url})").Inlines.OfType<Hyperlink>());
        Assert.Equal("文档", Visible(link));
        Assert.Equal(navigable, link.NavigateUri is not null);
        Assert.Equal(url, link.ToolTip);
    });

    [Fact]
    public Task Preview_paste_and_editing_keep_distinct_link_semantics() => ui.Run(() =>
    {
        const string source = "- 参考 [文档](https://example.invalid/docs)";
        var list = Only<FlowList>(source);
        var label = Assert.IsType<Paragraph>(list.ListItems.FirstListItem!.Blocks.FirstBlock);
        Assert.Equal("•\t参考 文档", Visible(label));
        Assert.Equal("• 参考 文档", MarkdownText.Plain(source));
        Assert.Equal("- 参考 文档 (https://example.invalid/docs)", MarkdownText.PasteText(source));
        const string bare = "见 https://example.invalid 或 someone@example.invalid";
        Assert.Equal(bare, Visible(Only<Paragraph>(bare)));
        Assert.Equal(bare, MarkdownText.PasteText(bare));
        var links = Only<Paragraph>("看 [文档](https://example.invalid/doc) 或 https://example.org/x");
        Assert.Equal(["https://example.invalid/doc", "https://example.org/x"],
            links.Inlines.OfType<Hyperlink>().Select(link => link.NavigateUri?.AbsoluteUri));
    });

    [Theory]
    [InlineData("Just words.\nOn two lines.", "Just words.\nOn two lines.", "Just words.\nOn two lines.")]
    [InlineData("第一行\n第二行\n\n第二段", "第一行\n第二行\n第二段", "第一行\n第二行\n\n第二段")]
    [InlineData("上\n\n---\n\n下\n\n- [x] 完成\n- [ ] 待办", "上\n下\n☑ 完成\n☐ 待办", "上\n\n下\n\n☑ 完成\n☐ 待办")]
    [InlineData(@"2\*3\*4 与 \#号", "2*3*4 与 #号", "2*3*4 与 #号")]
    [InlineData("# 标题\n\n**粗** 和 `码`\n\n- 甲\n- [x] 乙\n\n2. 丙\n3. 丁\n\n> 引\n\n```\ncode\n```\n\n| a | b |\n|---|---|\n| 1 | 2 |",
        "标题\n粗 和 码\n• 甲\n☑ 乙\n2. 丙\n3. 丁\n引\ncode\na\tb\n1\t2",
        "标题\n\n粗 和 码\n\n- 甲\n☑ 乙\n\n2. 丙\n3. 丁\n\n引\n\ncode\n\na\tb\n1\t2")]
    public Task Whole_source_remains_available_for_preview_and_plain_paste(string source, string preview, string paste) =>
        ui.Run(() =>
        {
            var box = Render(source);
            Assert.Equal(MarkdownText.Parse(source).Count, box.Document.Blocks.Count);
            Assert.Equal(preview, MarkdownText.Plain(box.Shown));
            Assert.Equal(paste, MarkdownText.PasteText(box.EditableText));
            box.SelectAll();
            var visible = box.SelectedContent!;
            Assert.DoesNotContain("**", visible);
            Assert.DoesNotContain("```", visible);
            Assert.DoesNotContain('\uE73A', visible);
            box.ResetSelection();
            Assert.Equal(source, box.EditableText);
        });

    [Theory]
    [InlineData("**bold**", "*bold*")]
    [InlineData("[link](https://a.invalid)", "[link](https://b.invalid)")]
    [InlineData("```js\nx\n```", "```ts\nx\n```")]
    [InlineData("- [ ] task", "- [x] task")]
    [InlineData("1. one", "3. one")]
    [InlineData("# title", "## title")]
    [InlineData("| a |\n| :-- |\n| 1 |", "| a |\n| --: |\n| 1 |")]
    [InlineData("- one\n- tw", "- one\n- two")]
    public Task A_reinterpreted_tail_replaces_only_the_changed_block(string before, string after) => ui.Run(() =>
    {
        var box = Render("intro\n\n" + before, true);
        var first = box.Document.Blocks.FirstBlock!;
        var second = first.NextBlock;
        box.Show("intro\n\n" + after, false);
        Assert.Same(first, box.Document.Blocks.FirstBlock);
        Assert.NotSame(second, first.NextBlock);
        Assert.Equal(2, box.Document.Blocks.Count);
        Assert.Equal(0, first.NextBlock!.Margin.Bottom);
    });
}
