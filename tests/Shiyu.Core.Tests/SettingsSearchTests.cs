using Shiyu.Core;

namespace Shiyu.Core.Tests;

/// <summary>
/// Settings search has to find what the user would actually type — product
/// words in the labels, user words in the hand-written keywords — cap itself
/// before it floods the screen, and say where each hit lives.
/// </summary>
public class SettingsSearchTests
{
    [Theory]
    [InlineData("重看教学", "about.onboarding")]
    [InlineData("字太小", "look.content-size")]
    [InlineData("历史存在哪", "store.directory")]
    [InlineData("不记录截图", "record.images")]
    [InlineData("排除某个应用", "exclusions")]
    [InlineData("不自动复制", "translate.auto-copy")]
    [InlineData("清空翻译记录", "translate.log-clear")]
    [InlineData("翻译很慢", "service.preset")]
    [InlineData("腾讯超时", "service.free-status")]
    [InlineData("免费翻译失败", "service.free-status")]
    [InlineData("免费引擎 限流", "service.free-status")]
    [InlineData("译文不完整", "service.free-status")]
    [InlineData("API Key", "service.api-key")]
    [InlineData("换模型", "service.model")]
    [InlineData("窄条不消失", "bar.pinned")]
    [InlineData("拖到顶部", "bar.edge-dock")]
    [InlineData("关闭提示音", "action.sound")]
    [InlineData("Win+V", "winv.takeover")]
    [InlineData("快捷键冲突", "hotkey.quickbar")]
    [InlineData("翻译剪贴板", "hotkey.clipboard")]
    [InlineData("反向输入", "hotkey.reverse")]
    [InlineData("检查更新", "about.update-check")]
    public void A_task_or_exact_label_wins_before_the_result_limit(string query, string expected)
        => Assert.Equal(expected, SettingsSearch.Find(query).FirstOrDefault()?.Item.Id);

    [Fact]
    public void Exact_setting_names_beat_earlier_mentions_in_hints_and_keep_a_stable_order()
    {
        foreach (var item in SettingsSchema.Tree.SelectMany(p => p.Sections).SelectMany(s => s.Items))
            Assert.Equal(item.Label, SettingsSearch.Find(item.Label).FirstOrDefault()?.Item.Label);
        Assert.Equal(SettingsSearch.Find("翻译"), SettingsSearch.Find(" 翻译  翻译 "));
    }

    [Fact]
    public void Searching_the_users_words_finds_the_retention_setting()
    {
        var hits = SettingsSearch.Find("多久删");

        // 「历史保留」（评审 2026-10-16 F-13b）与「图片保留」同节，两条都回答"多久删"。
        Assert.Equal(["store.history-retention", "store.retention-days"], hits.Select(hit => hit.Item.Id));
        Assert.All(hits, hit => Assert.Equal("记录与隐私", hit.PageTitle));
        Assert.All(hits, hit => Assert.Equal("保留与保护", hit.SectionTitle));
    }

    [Fact]
    public void A_label_word_matches_without_knowing_keywords()
    {
        Assert.Contains(SettingsSearch.Find("凭据"), hit => hit.Item.Id == "service.api-key");
        Assert.Contains(SettingsSearch.Find("主题"), hit => hit.Item.Id == "theme");
    }

    [Fact]
    public void Keywords_reach_beyond_labels()
    {
        Assert.Contains(SettingsSearch.Find("夜间模式"), hit => hit.Item.Id == "theme");
        Assert.Contains(SettingsSearch.Find("误删"), hit => hit.Item.Id == "store.protect");
        Assert.Contains(SettingsSearch.Find("迁移"), hit => hit.Item.Id == "store.directory");
    }

    [Fact]
    public void Multiple_words_narrow_rather_than_flood()
    {
        var oneWord = SettingsSearch.Find("保护");
        var twoWords = SettingsSearch.Find("保护 收藏");

        Assert.Contains(twoWords, hit => hit.Item.Id == "store.protect-favorites");
        Assert.True(twoWords.Count <= oneWord.Count);
        Assert.DoesNotContain(twoWords, hit => hit.Item.Id == "store.protect-pinned");
    }

    [Fact]
    public void Results_carry_their_page_and_section()
    {
        var hit = SettingsSearch.Find("快捷键").Single(item => item.Item.Id == "hotkey.quickbar");

        Assert.Equal("快捷键", hit.PageTitle);
        Assert.Equal("全局", hit.SectionTitle);
    }

    [Fact]
    public void Results_never_exceed_the_cap_whatever_the_query()
    {
        // The tree today is small, so no real query floods it yet; the cap
        // still has to hold for the widest queries there are, and it will
        // keep holding the day the tree grows past it.
        foreach (var broad in new[] { "的", "设置", "拾语", "a" })
        {
            Assert.True(SettingsSearch.Find(broad).Count <= SettingsSearch.ResultCap);
        }
    }

    [Fact]
    public void Gibberish_finds_nothing_and_that_is_the_answer()
    {
        Assert.Empty(SettingsSearch.Find("zzzqqqxxx"));
    }

    [Fact]
    public void Blank_input_is_no_search_at_all()
    {
        Assert.Empty(SettingsSearch.Find("   "));
    }
}
