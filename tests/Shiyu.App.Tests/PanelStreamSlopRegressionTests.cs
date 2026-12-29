using System.Windows;
using System.Windows.Controls;
using Shiyu.Core;

namespace Shiyu.App.Tests;

/// <summary>
/// Slop audit regressions: appa04-F003 (sentence mode leaking into word mode) and
/// appa06-F001 (stream scroll never following the first large overflow).
/// </summary>
public sealed class PanelOutputPolicyTests
{
    private static bool Shows(bool sentenceMode, PromptTemplate template, bool templatesApply, bool wordMode)
    {
        var state = PanelTemplateState.For(template, templatesApply, wordMode);
        return PanelOutputPolicy.ShowsSentencePairs(sentenceMode, state.WordLayout, state.Template.Kind);
    }

    [Fact]
    public void A_word_translation_never_uses_sentence_pairs_after_sentence_mode_was_on()
    {
        foreach (var template in new[] { PromptTemplates.Standard, PromptTemplates.Colloquial, PromptTemplates.Formal })
        {
            var state = PanelTemplateState.For(template, templatesApply: true, wordMode: true);
            Assert.True(state.WordLayout);
            Assert.False(state.ModeSegmentVisible);
            Assert.False(PanelOutputPolicy.ShowsSentencePairs(
                sentenceMode: true, state.WordLayout, state.Template.Kind));
        }
    }

    [Fact]
    public void Word_mode_without_an_applicable_template_still_refuses_sentence_pairs()
    {
        var freeEngineWord = PanelTemplateState.For(PromptTemplates.Standard, templatesApply: false, wordMode: true);
        Assert.True(freeEngineWord.WordLayout);
        Assert.False(PanelOutputPolicy.ShowsSentencePairs(
            sentenceMode: true, freeEngineWord.WordLayout, freeEngineWord.Template.Kind));

        var rewriteWord = PanelTemplateState.For(PromptTemplates.PromptOptimize, templatesApply: true, wordMode: true);
        Assert.False(rewriteWord.WordLayout);
        Assert.False(PanelOutputPolicy.ShowsSentencePairs(
            sentenceMode: true, rewriteWord.WordLayout, rewriteWord.Template.Kind));

        var rewriteFreeWord = PanelTemplateState.For(PromptTemplates.PromptOptimize, templatesApply: false, wordMode: true);
        Assert.True(rewriteFreeWord.WordLayout);
        Assert.False(PanelOutputPolicy.ShowsSentencePairs(
            sentenceMode: true, rewriteFreeWord.WordLayout, rewriteFreeWord.Template.Kind));
    }

    [Fact]
    public void Sentence_mode_still_applies_to_sentences_and_survives_a_detour_through_word_mode()
    {
        var sentence = PanelTemplateState.For(PromptTemplates.Standard, templatesApply: true, wordMode: false);
        Assert.True(PanelOutputPolicy.ShowsSentencePairs(
            sentenceMode: true, sentence.WordLayout, sentence.Template.Kind));

        // Looking up a word keeps the preference; the next sentence can still switch
        // between whole and paired views because the mode segment is back.
        var word = PanelTemplateState.For(PromptTemplates.Standard, templatesApply: true, wordMode: true);
        Assert.False(PanelOutputPolicy.ShowsSentencePairs(true, word.WordLayout, word.Template.Kind));
        Assert.True(sentence.ModeSegmentVisible);
        Assert.True(Shows(sentenceMode: true, PromptTemplates.Standard, templatesApply: true, wordMode: false));
        Assert.False(Shows(sentenceMode: false, PromptTemplates.Standard, templatesApply: true, wordMode: false));
    }

    [Fact]
    public void Rewrite_templates_force_the_whole_layout_even_when_sentence_mode_is_chosen()
    {
        Assert.False(Shows(sentenceMode: true, PromptTemplates.PromptOptimize, templatesApply: true, wordMode: false));
        Assert.True(Shows(sentenceMode: true, PromptTemplates.Standard, templatesApply: true, wordMode: false));
    }
}

[Collection(nameof(StaHost))]
public sealed class StreamScrollRegressionTests(StaHost ui)
{
    private static (Border Host, ScrollViewer Viewer, StackPanel Content) Build()
    {
        var content = new StackPanel();
        var viewer = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = content,
        };
        var host = new Border { Width = 200, Height = 100, Child = viewer };
        host.Measure(new Size(200, 100));
        host.Arrange(new Rect(0, 0, 200, 100));
        host.UpdateLayout();
        return (host, viewer, content);
    }

    private static void Relayout(Border host)
    {
        host.UpdateLayout();
        Assert.Null(PresentationSource.FromVisual(host));
    }

    private static TextBlock Row(double height) => new() { Text = "row", Height = height };

    [Theory]
    [InlineData(0, 0, false, false, true)]      // fits the viewport: at the bottom by definition
    [InlineData(0, 10, false, false, true)]     // tiny overflow within the tolerance
    [InlineData(0, 100, false, false, false)]   // scrolled up in a real overflow
    [InlineData(76, 100, false, false, true)]   // exactly the tolerance
    [InlineData(75.9, 100, false, false, false)]
    [InlineData(100, 100, false, false, true)]
    [InlineData(0, 0, true, false, false)]      // selecting text pins the view
    [InlineData(0, 0, false, true, false)]      // captured scrollbar pins the view
    [InlineData(100, 100, true, false, false)]
    [InlineData(100, 100, false, true, false)]
    public void Follow_policy_treats_fitting_content_as_at_the_bottom(
        double offset, double scrollable, bool selecting, bool capturedInside, bool expected)
        => Assert.Equal(expected, StreamScroll.ShouldFollow(offset, scrollable, selecting, capturedInside));

    [Fact]
    public Task Content_that_fits_is_at_the_bottom_and_can_follow() => ui.Run(() =>
    {
        var (host, viewer, content) = Build();
        content.Children.Add(Row(40));
        Relayout(host);
        Assert.Equal(0, viewer.ScrollableHeight, 3);
        Assert.True(StreamScroll.ShouldFollow(viewer, selecting: false));
        Assert.False(StreamScroll.ShouldFollow(viewer, selecting: true));
    });

    [Fact]
    public Task First_overflow_leap_larger_than_the_tolerance_still_follows_to_the_bottom() => ui.Run(() =>
    {
        var (host, viewer, content) = Build();
        content.Children.Add(Row(40));
        Relayout(host);
        Assert.Equal(0, viewer.ScrollableHeight, 3);

        // RenderStream samples follow BEFORE the document grows; fitting content
        // must count as at-bottom or this pre-growth check returns false forever.
        var follow = StreamScroll.ShouldFollow(viewer, selecting: false);
        Assert.True(follow);

        content.Children.Add(Row(500)); // first overflow leaps far past 24 DIP
        if (follow) viewer.ScrollToEnd();
        Relayout(host);
        Assert.True(viewer.ScrollableHeight > StreamScroll.BottomTolerance);
        Assert.Equal(viewer.ScrollableHeight, viewer.VerticalOffset, 3);
        Assert.True(StreamScroll.ShouldFollow(viewer, selecting: false));

        // Following continues on later growth.
        follow = StreamScroll.ShouldFollow(viewer, selecting: false);
        content.Children.Add(Row(120));
        if (follow) viewer.ScrollToEnd();
        Relayout(host);
        Assert.Equal(viewer.ScrollableHeight, viewer.VerticalOffset, 3);
    });

    [Fact]
    public Task Collapsed_output_scroll_that_is_revealed_with_its_first_answer_follows_to_the_bottom() => ui.Run(() =>
    {
        // ReverseInputWindow.RenderOutput: OutputScroll starts Collapsed (ScrollableHeight 0)
        // and the output is shown in the same render pass.
        var (host, viewer, content) = Build();
        viewer.Visibility = Visibility.Collapsed;
        content.Children.Add(Row(40));
        Relayout(host);
        Assert.Equal(0, viewer.ScrollableHeight, 3);

        var follow = StreamScroll.ShouldFollow(viewer, selecting: false);
        Assert.True(follow);
        content.Children.Add(Row(500));
        viewer.Visibility = Visibility.Visible;
        if (follow) viewer.ScrollToEnd();
        Relayout(host);
        Assert.True(viewer.ScrollableHeight > StreamScroll.BottomTolerance);
        Assert.Equal(viewer.ScrollableHeight, viewer.VerticalOffset, 3);
    });

    [Fact]
    public Task Scrolling_up_holds_the_view_and_scrolling_back_near_the_bottom_restores_following() => ui.Run(() =>
    {
        var (host, viewer, content) = Build();
        content.Children.Add(Row(500));
        viewer.ScrollToEnd();
        Relayout(host);
        Assert.Equal(viewer.ScrollableHeight, viewer.VerticalOffset, 3);

        // The user scrolls up to re-read: new rows must not drag the viewport down.
        viewer.ScrollToVerticalOffset(0);
        Relayout(host);
        Assert.True(viewer.ScrollableHeight > StreamScroll.BottomTolerance);
        Assert.False(StreamScroll.ShouldFollow(viewer, selecting: false));
        content.Children.Add(Row(150));
        Relayout(host);
        Assert.Equal(0, viewer.VerticalOffset, 3);

        // Near the bottom within the tolerance counts as following again.
        viewer.ScrollToVerticalOffset(viewer.ScrollableHeight - 20);
        Relayout(host);
        Assert.True(StreamScroll.ShouldFollow(viewer, selecting: false));
        content.Children.Add(Row(150));
        viewer.ScrollToEnd();
        Relayout(host);
        Assert.Equal(viewer.ScrollableHeight, viewer.VerticalOffset, 3);

        // More than the tolerance away is still a deliberate reading position.
        viewer.ScrollToVerticalOffset(Math.Max(0, viewer.ScrollableHeight - 40));
        Relayout(host);
        Assert.True(viewer.ScrollableHeight > 40);
        Assert.False(StreamScroll.ShouldFollow(viewer, selecting: false));
    });
}
