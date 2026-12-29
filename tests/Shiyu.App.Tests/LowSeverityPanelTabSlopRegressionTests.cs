using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;
using Shiyu.Core;

namespace Shiyu.App.Tests;

/// <summary>
/// Slop audit regression appa04-F002: the panel's mode tabs were ToggleButtons wired
/// only to Checked, so clicking the already-active tab unchecked it and left neither
/// 整段 nor 逐句 selected while _sentenceMode and the view stayed on the old mode.
/// </summary>
[Collection(nameof(StaHost))]
public sealed class LowSeverityPanelTabSlopRegressionTests(StaHost ui)
{
    // Panel construction stores the port but these mode-tab tests never translate.
    private sealed class NoClipboard : IHistoryClipboard
    {
        public uint SequenceNumber() => throw new NotSupportedException();
        public bool SetText(string text, uint? expectedSequence = null) => throw new NotSupportedException();
        public bool SetRich(string text, string? html, string? rtf, uint? expectedSequence = null) => throw new NotSupportedException();
        public bool SetImage(byte[] png, uint? expectedSequence = null) => throw new NotSupportedException();
        public bool SetFiles(IReadOnlyList<string> paths, uint? expectedSequence = null) => throw new NotSupportedException();
    }

    private static PanelWindow NewPanel() => new(
        () => throw new NotSupportedException(),
        new NoClipboard(),
        () => throw new NotSupportedException(),
        new AppSettings());

    /// <summary>
    /// ToggleButton.OnClick flips IsChecked (raising Checked/Unchecked) and then raises
    /// Click. Reproduce that without a presentation source or a mouse device.
    /// </summary>
    private static void Click(ToggleButton tab)
    {
        tab.IsChecked = tab.IsChecked != true;
        tab.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private static void AssertMode(PanelWindow panel, bool sentence)
    {
        Assert.Equal(!sentence, panel.WholeSegment.IsChecked == true);
        Assert.Equal(sentence, panel.SentenceSegment.IsChecked == true);
        Assert.True(panel.WholeSegment.IsChecked != panel.SentenceSegment.IsChecked);
        Assert.Equal(sentence ? Visibility.Visible : Visibility.Collapsed, panel.SentencePairs.Visibility);
        Assert.Equal(sentence ? Visibility.Collapsed : Visibility.Visible, panel.OriginalText.Visibility);
    }

    [Fact]
    public Task Switching_tabs_updates_selection_and_view_in_both_directions() => ui.Run(() =>
    {
        var panel = NewPanel();
        try
        {
            AssertMode(panel, sentence: false);

            Click(panel.SentenceSegment);
            AssertMode(panel, sentence: true);

            Click(panel.WholeSegment);
            AssertMode(panel, sentence: false);
        }
        finally
        {
            panel.CloseForGood();
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Clicking_the_active_tab_repeatedly_keeps_exactly_one_selected_and_mode_unchanged(bool sentenceMode) => ui.Run(() =>
    {
        var panel = NewPanel();
        try
        {
            AssertMode(panel, sentence: false);
            if (sentenceMode)
            {
                Click(panel.SentenceSegment);
                AssertMode(panel, sentence: true);
            }

            var active = sentenceMode ? panel.SentenceSegment : panel.WholeSegment;
            for (var i = 0; i < 3; i++)
            {
                Click(active);
                AssertMode(panel, sentence: sentenceMode);
            }

            // Switching still works after the no-op clicks, and the other tab also
            // survives repeated clicks while active.
            var other = sentenceMode ? panel.WholeSegment : panel.SentenceSegment;
            Click(other);
            AssertMode(panel, sentence: !sentenceMode);
            Click(other);
            AssertMode(panel, sentence: !sentenceMode);
        }
        finally
        {
            panel.CloseForGood();
        }
    });

    [Fact]
    public Task Toggling_the_active_tab_through_automation_restores_its_checked_state() => ui.Run(() =>
    {
        var panel = NewPanel();
        try
        {
            var whole = new ToggleButtonAutomationPeer(panel.WholeSegment);
            ((IToggleProvider)whole).Toggle();
            AssertMode(panel, sentence: false);

            Click(panel.SentenceSegment);
            AssertMode(panel, sentence: true);
            var sentence = new ToggleButtonAutomationPeer(panel.SentenceSegment);
            ((IToggleProvider)sentence).Toggle();
            AssertMode(panel, sentence: true);
        }
        finally
        {
            panel.CloseForGood();
        }
    });
}
