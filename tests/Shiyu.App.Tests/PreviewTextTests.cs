using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Shiyu.Core;
using Shiyu.Windows;
using static Shiyu.App.Tests.StaHost;

namespace Shiyu.App.Tests;

/// <summary>
/// 预览窗大文本的两条防线（10WH preview-bigtext）：
/// 1. 测量封顶：TextSize 对超长文本只量到「刚过面板高度封顶」的行数，结果与整篇测量一致；
/// 2. 分块虚拟化：> TextChunks.ThresholdChars 的正文改走 ChunkedBody（首屏只排可见块），
///    TextBody.Text 仍保留全文（折叠、不布局），短文本完全走原路径。
/// </summary>
[Collection(nameof(StaHost))]
public sealed class PreviewTextTests(StaHost ui)
{
    private const double LineHeight = 31;
    private const double Box = PreviewSizing.MaxWidth - PreviewSizing.ChromeHorizontal;

    private static string MakeDoc(int chars, string line)
    {
        var sb = new StringBuilder(chars + line.Length);
        while (sb.Length < chars) sb.Append(line);
        return sb.ToString(0, chars);
    }

    private static string CjkDoc(int chars) =>
        MakeDoc(chars, "这是一段中文文本，用来测试预览面板的文本排版成本。\n");

    private static PreviewWindow NewWindow() =>
        new(new FileTypeIcons(), new FileExistenceCache()) { TryReservePin = () => true };

    /// <summary>Full, uncapped measurement identical to what TextSize used to do.</summary>
    private static (double Width, double Height) FullMeasure(string text)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(DesignTokens.FamilyUi),
            ThemeManager.Content.Content,
            Brushes.Transparent,
            pixelsPerDip: 1.0)
        {
            MaxTextWidth = Box,
        };
        var lineCount = (int)Math.Ceiling(formatted.Height / ThemeManager.Content.ContentLine);
        return PreviewSizing.ForText(lineCount, Math.Min(formatted.Width, Box), ThemeManager.Content.ContentLine);
    }

    private static (double Width, double Height) PreviewSize(string text)
    {
        var window = NewWindow();
        try
        {
            var card = new BarCard { Id = 1, Kind = EntryKind.Text, Text = text };
            return window.TextSize(card, ThemeManager.Content.ContentLine);
        }
        finally
        {
            window.Close();
        }
    }

    // --- 测量封顶 ---------------------------------------------------------------

    [Fact]
    public Task Long_CJK_text_measures_to_the_same_capped_panel_as_the_whole_text() => ui.Run(() =>
    {
        var text = CjkDoc(124_000);

        var capped = PreviewSize(text);
        var full = FullMeasure(text);

        Assert.Equal(476, capped.Width);
        Assert.Equal(PreviewSizing.MaxHeight, capped.Height);
        Assert.Equal(full, capped);
    });

    [Fact]
    public Task A_one_megabyte_document_measures_to_the_same_capped_panel_as_the_whole_text() => ui.Run(() =>
    {
        var text = CjkDoc(1_000_000);

        var capped = PreviewSize(text);
        var full = FullMeasure(text);

        Assert.Equal(476, capped.Width);
        Assert.Equal(PreviewSizing.MaxHeight, capped.Height);
        Assert.Equal(full, capped);
    });

    [Fact]
    public Task A_long_single_line_measures_to_the_same_capped_panel_as_the_whole_text() => ui.Run(() =>
    {
        // A single unbroken line: no newline to cut at, the cap still has to agree.
        var text = new string('中', 124_000);

        var capped = PreviewSize(text);
        var full = FullMeasure(text);

        Assert.Equal(476, capped.Width);
        Assert.Equal(PreviewSizing.MaxHeight, capped.Height);
        Assert.Equal(full, capped);
    });

    [Theory]
    [InlineData("短文本")]
    [InlineData("line one\nline two")]
    [InlineData("第一行\n第二行\n第三行")]
    public Task Short_text_keeps_the_exact_uncapped_measurement(string text) => ui.Run(() =>
    {
        var capped = PreviewSize(text);
        var full = FullMeasure(text);

        Assert.Equal(full, capped);
        Assert.True(capped.Height < PreviewSizing.MaxHeight, "a short text should not reach the height cap");
    });

    [Fact]
    public Task A_text_just_under_the_chunk_threshold_is_still_measured_in_full() => ui.Run(() =>
    {
        // ≤ ThresholdChars stays on the whole-block path and the uncapped measurement.
        var text = string.Join("\n", Enumerable.Repeat("short line", 330)); // ~3.6k chars
        Assert.False(TextChunks.NeedsChunking(text));

        var measured = PreviewSize(text);

        Assert.Equal(FullMeasure(text), measured);
    });

    [Fact]
    public Task Measuring_a_one_megabyte_text_is_fast() => ui.Run(() =>
    {
        var text = CjkDoc(1_000_000);

        // Sanity ceiling only: uncapped FormattedText takes >0.5 s here (often 1–2 s);
        // the capped path is sub-millisecond. Generous bound so CI load cannot flake.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var size = PreviewSize(text);
        watch.Stop();

        Assert.Equal(PreviewSizing.MaxHeight, size.Height);
        Assert.True(watch.ElapsedMilliseconds < 1000, $"capped measure took {watch.ElapsedMilliseconds} ms");
    });

    // --- 分块虚拟化视图 ---------------------------------------------------------

    [Fact]
    public Task A_large_text_uses_chunked_body_and_keeps_the_full_text_in_TextBody() => ui.Run(() =>
    {
        var window = NewWindow();
        try
        {
            var text = CjkDoc(124_000);

            window.ShowTextBody(text, chunk: true);

            Assert.Equal(text, window.TextBody.Text);
            Assert.Equal(Visibility.Collapsed, window.TextBody.Visibility);
            Assert.Equal(Visibility.Collapsed, window.TextScroller.Visibility);
            Assert.Equal(Visibility.Visible, window.ChunkedBody.Visibility);
            Assert.Equal(TextChunks.Display(text).Count, window.ChunkedBody.Items.Count);
            Assert.True(window.ChunkedBody.Items.Count > 1);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task A_short_text_stays_on_the_original_whole_block_path() => ui.Run(() =>
    {
        var window = NewWindow();
        try
        {
            window.ShowTextBody("next", chunk: true);

            Assert.Equal("next", window.TextBody.Text);
            Assert.Equal(Visibility.Visible, window.TextBody.Visibility);
            Assert.Equal(Visibility.Visible, window.TextScroller.Visibility);
            Assert.Equal(Visibility.Collapsed, window.ChunkedBody.Visibility);
            Assert.Empty(window.ChunkedBody.Items);

            // A large text must not leave chunked rows behind when switching back to a short card.
            window.ShowTextBody(CjkDoc(20_000), chunk: true);
            Assert.Equal(Visibility.Visible, window.ChunkedBody.Visibility);
            window.ShowTextBody("next", chunk: true);
            Assert.Equal(Visibility.Collapsed, window.ChunkedBody.Visibility);
            Assert.Empty(window.ChunkedBody.Items);
            Assert.Equal("next", window.TextBody.Text);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Releasing_the_body_clears_both_the_text_and_the_chunks() => ui.Run(() =>
    {
        var window = NewWindow();
        try
        {
            window.ShowTextBody(CjkDoc(20_000), chunk: true);
            Assert.True(window.ChunkedBody.Items.Count > 0);

            // ProbeBodyReleased requires TextBody.Text.Length == 0 after TakeDown.
            window.ReleaseTextBody();

            Assert.Equal(string.Empty, window.TextBody.Text);
            Assert.Equal(Visibility.Visible, window.TextBody.Visibility);
            Assert.Equal(Visibility.Collapsed, window.ChunkedBody.Visibility);
            Assert.Empty(window.ChunkedBody.Items);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Escaping_the_editor_restores_the_chunked_view_with_the_edited_text() => ui.Run(() =>
    {
        var window = NewWindow();
        try
        {
            var edited = CjkDoc(20_000).Replace("预览", "编辑");

            // What OnWorkbenchEditKey does when Esc leaves the pinned editor.
            window.ShowTextBody(edited, chunk: true);

            Assert.Equal(edited, window.TextBody.Text);
            Assert.Equal(Visibility.Visible, window.ChunkedBody.Visibility);
            Assert.Equal(TextChunks.Display(edited).Count, window.ChunkedBody.Items.Count);

            // A short edit returns to the original TextBlock path.
            window.ShowTextBody("edited", chunk: true);
            Assert.Equal("edited", window.TextBody.Text);
            Assert.Equal(Visibility.Visible, window.TextBody.Visibility);
            Assert.Equal(Visibility.Collapsed, window.ChunkedBody.Visibility);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Chunked_body_layout_only_realizes_the_visible_rows() => ui.Run(() =>
    {
        var window = NewWindow();
        try
        {
            var text = CjkDoc(124_000);
            window.ShowTextBody(text, chunk: true);
            window.ChunkedBody.Width = Box;
            window.ChunkedBody.Height = 502;

            window.ChunkedBody.Measure(new Size(Box, 502));
            window.ChunkedBody.Arrange(new Rect(0, 0, Box, 502));
            window.ChunkedBody.UpdateLayout();

            var viewer = window.ChunkedBody.Viewer;
            Assert.NotNull(viewer);
            Assert.True(viewer!.ExtentHeight > viewer.ViewportHeight * 100, "the whole document must stay scrollable");
            Assert.InRange(window.ChunkedBody.RealizedCount, 1, 6);
            Assert.True(window.ChunkedBody.RealizedCount < window.ChunkedBody.Items.Count / 10);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Chunked_rows_share_the_original_body_typography_and_drop_the_boundary_newline() => ui.Run(() =>
    {
        var window = NewWindow();
        try
        {
            var text = CjkDoc(20_000);
            window.ShowTextBody(text, chunk: true);
            window.ChunkedBody.Width = Box;
            window.ChunkedBody.Height = 502;
            window.ChunkedBody.Measure(new Size(Box, 502));
            window.ChunkedBody.Arrange(new Rect(0, 0, Box, 502));
            window.ChunkedBody.UpdateLayout();

            var rows = Visuals<TextBlock>(window.ChunkedBody).Where(row => row.Text.Length > 0).ToArray();
            Assert.NotEmpty(rows);
            Assert.All(rows, row =>
            {
                Assert.Equal(ThemeManager.Content.Content, row.FontSize);
                Assert.Equal(ThemeManager.Content.ContentLine, row.LineHeight);
                Assert.Equal(LineStackingStrategy.BlockLineHeight, row.LineStackingStrategy);
                Assert.Equal(TextWrapping.Wrap, row.TextWrapping);
                Assert.Equal(0, row.Margin.Top + row.Margin.Bottom);
            });

            // Chunks cut at newlines; the display list drops one boundary newline per
            // chunk so the rows' combined line count matches the whole-block body.
            var display = TextChunks.Display(text);
            Assert.All(display.SkipLast(1), chunk => Assert.False(chunk.EndsWith('\n')));
            Assert.StartsWith(display[0], rows[0].Text);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Fill_switches_between_text_short_and_large_and_resets_the_chunk_view() => ui.Run(() =>
    {
        var window = NewWindow();
        try
        {
            window.Fill(new BarCard { Id = 1, Kind = EntryKind.Text, Text = "small" }, 1.0);
            Assert.Equal("small", window.TextBody.Text);
            Assert.Equal(Visibility.Visible, window.TextBody.Visibility);
            Assert.Equal(Visibility.Collapsed, window.ChunkedBody.Visibility);

            var large = CjkDoc(30_000);
            window.Fill(new BarCard { Id = 2, Kind = EntryKind.Text, Text = large }, 1.0);
            Assert.Equal(large, window.TextBody.Text);
            Assert.Equal(Visibility.Visible, window.ChunkedBody.Visibility);
            Assert.Equal(TextChunks.Display(large).Count, window.ChunkedBody.Items.Count);

            // Switching to a non-text card must collapse the text host entirely.
            window.Fill(new BarCard { Id = 3, Kind = EntryKind.Files, Text = string.Empty }, 1.0);
            Assert.Equal(Visibility.Collapsed, window.TextHost.Visibility);
        }
        finally
        {
            window.Close();
        }
    });
}
