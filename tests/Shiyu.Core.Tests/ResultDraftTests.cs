using Shiyu.Core;

namespace Shiyu.Core.Tests;

public class ResultDraftTests
{
    [Fact]
    public void The_model_receives_only_the_edited_selection()
    {
        var draft = new ResultDraft("前文\r\nrate limit\r\n后文", 4, 10);
        var request = draft.Explanation(new ExclusionPolicy(), null);
        Assert.NotNull(request);
        Assert.Equal("rate limit", draft.Target);
        Assert.Equal(draft.Target, request.UserContent);
        Assert.DoesNotContain("前文", request.SystemPrompt);
        Assert.DoesNotContain("后文", request.SystemPrompt);
    }

    [Fact]
    public void Without_selection_copy_and_explain_use_the_whole_current_draft()
    {
        var draft = new ResultDraft("**edited**\n第二行", 3, 0);
        Assert.Equal(draft.Text, draft.Target);
        Assert.Equal(draft.Text, draft.Explanation(new ExclusionPolicy(), null)?.UserContent);
    }

    [Fact]
    public void A_whitespace_selection_never_falls_back_to_the_whole_page()
    {
        var draft = new ResultDraft("a   b", 1, 3);
        Assert.Equal("   ", draft.Target);
        Assert.Null(draft.Explanation(new ExclusionPolicy(), null));
        Assert.Null(new ResultDraft("").Explanation(new ExclusionPolicy(), null));
    }

    [Fact]
    public void Active_exclusions_are_rechecked_for_each_explanation_but_do_not_block_local_copy()
    {
        var rules = ExclusionPolicy.WithPresets();
        var draft = new ResultDraft("preface private", 8, 7);
        Assert.NotNull(draft.Explanation(rules, "notepad"));
        Assert.Null(draft.Explanation(rules, "KeePassXC"));
        rules.Add(ExclusionRule.ForContentPattern("^private$"));
        Assert.Null(draft.Explanation(rules, "notepad"));
        Assert.Equal("private", draft.Target);
    }

    [Fact]
    public void Multi_source_explanations_recheck_every_known_app_without_sending_provenance()
    {
        var rules = ExclusionPolicy.WithPresets();
        var draft = new ResultDraft("only this phrase", 5, 4);
        string?[] sources = [null, "notes", "fixture"];
        var request = draft.ExplanationFor(rules, sources);
        Assert.Equal("this", request?.UserContent);
        Assert.DoesNotContain("fixture", request!.SystemPrompt);
        rules.Add(ExclusionRule.ForSourceApp("fixture"));
        Assert.Null(draft.ExplanationFor(rules, sources));
        Assert.Equal("this", draft.Target);
        Assert.Null(draft.ExplanationFor(rules, ["notes", "KeePassXC"]));
        Assert.Null(new ResultDraft("a  b", 1, 2).ExplanationFor(rules, []));
    }
}
