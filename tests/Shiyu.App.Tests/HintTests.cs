using Shiyu.Core;

namespace Shiyu.App.Tests;

public sealed class HintTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shiyu-teach-");
    public void Dispose() => _root.Delete(true);

    [Fact]
    public void Five_summons_or_three_actions_end_hints_across_restarts()
    {
        var progress = new FirstUseHints(_root.FullName);
        Assert.Contains("Ctrl", progress.Text());
        Assert.Contains("Enter", progress.Text());
        for (var i = 0; i < 5; i++)
        {
            Assert.True(progress.ShowOnSummon);
            progress.RegisterSummon();
            progress = new FirstUseHints(_root.FullName);
        }
        Assert.False(progress.ShowOnSummon);
        progress.RegisterSummon();
        Assert.False(progress.ShowOnSummon);
        var other = _root.CreateSubdirectory("second-library").FullName;
        for (var i = 0; i < 3; i++)
        {
            var step = new FirstUseHints(other);
            Assert.True(step.ShowOnSummon);
            step.RegisterAction();
        }
        Assert.False(new FirstUseHints(other).ShowOnSummon);
    }

    [Theory]
    [InlineData("copy")]
    [InlineData("pin")]
    [InlineData("delete")]
    [InlineData("group")]
    [InlineData("favorite")]
    [InlineData("open")]
    [InlineData("note")]
    public void Each_letter_is_taught_once_on_its_third_click(string id)
    {
        var key = KeyMap.TrayKey(id);
        Assert.NotNull(key);
        var hints = new MouseKeyHints(_root.FullName);
        Assert.Null(hints.Note(id));
        Assert.Null(hints.Note(id));
        var restarted = new MouseKeyHints(_root.FullName);
        Assert.Equal($"下次可以直接按 {key}", restarted.Note(id));
        Assert.Null(restarted.Note(id));
        Assert.Null(new MouseKeyHints(_root.FullName).Note(id));
    }

    [Fact]
    public void Actions_without_letters_do_not_write_or_count_against_other_actions()
    {
        var hints = new MouseKeyHints(_root.FullName);
        foreach (var id in new[] { "paste", "plain", "ocr", "locate", "unknown" })
            for (var i = 0; i < 4; i++) Assert.Null(hints.Note(id));
        Assert.Empty(_root.EnumerateFiles());
        Assert.Null(hints.Note("pin"));
        Assert.Null(hints.Note("copy"));
        Assert.Null(hints.Note("pin"));
        Assert.Null(hints.Note("copy"));
        Assert.EndsWith("P", hints.Note("pin"));
        Assert.EndsWith("C", hints.Note("copy"));
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("null")]
    public void Broken_progress_is_not_a_startup_failure(string data)
    {
        File.WriteAllText(Path.Combine(_root.FullName, "hints.json"), data);
        File.WriteAllText(Path.Combine(_root.FullName, "keymap-hints.json"), data);
        Assert.True(new FirstUseHints(_root.FullName).ShowOnSummon);
        Assert.Null(new MouseKeyHints(_root.FullName).Note("pin"));
    }

    [Fact]
    public void A_missing_directory_does_not_interrupt_the_action_or_repeat_a_hint_in_memory()
    {
        var missing = Path.Combine(_root.FullName, "missing");
        var first = new FirstUseHints(missing);
        var mouse = new MouseKeyHints(missing);
        for (var i = 1; i <= 5; i++)
        {
            first.RegisterSummon();
            first.RegisterAction();
            Assert.Equal(i == 3, mouse.Note("copy") is not null);
        }
        Assert.False(first.ShowOnSummon);
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public void A_completed_action_count_wins_over_leftover_summons()
    {
        File.WriteAllText(Path.Combine(_root.FullName, "hints.json"), """{"ActionsSeen":3,"SummonsLeft":5}""");
        Assert.False(new FirstUseHints(_root.FullName).ShowOnSummon);
    }
}
