using Shiyu.Core;

namespace Shiyu.Core.Tests;

public class ResultTrailTests
{
    [Fact]
    public void A_second_question_does_not_throw_away_an_edited_sibling()
    {
        var trail = new ResultTrail("source");
        var first = new ResultDraft("edited source", 0, 6);
        trail.Capture(first);
        trail.AddAnswer("one");
        var child = new ResultDraft("第一份修改", 1, 2);
        trail.Capture(child);
        trail.Navigate(trail.Parent);
        Assert.Equal(first, trail.Draft);
        trail.AddAnswer("two");
        Assert.Equal(0, trail.Parent);
        Assert.Equal(3, trail.Count);
        Assert.True(trail.HasChanges);
        Assert.False(trail.Changed(2));
        trail.Navigate(1);
        Assert.Equal(child, trail.Draft);
        Assert.Equal("一份", trail.Draft.Explanation(new ExclusionPolicy(), null)?.UserContent);
    }

    [Fact]
    public void Empty_answers_and_selection_changes_are_not_edits()
    {
        var trail = new ResultTrail("abc");
        trail.Capture(new ResultDraft("abc", 0, 1));
        trail.AddAnswer("  ");
        trail.Navigate(trail.Parent);
        Assert.Equal(1, trail.Count);
        Assert.Equal("a", trail.Draft.Target);
        Assert.False(trail.HasChanges);
        trail.AddAnswer("reply");
        trail.Capture(new ResultDraft("changed"));
        trail.Navigate(0);
        Assert.True(trail.HasChanges);
        trail.Navigate(1);
        trail.Capture(new ResultDraft("reply"));
        Assert.False(trail.HasChanges);
    }
}
