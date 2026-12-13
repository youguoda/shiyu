namespace Shiyu.Core.Tests;

public class OnboardingPracticeTests
{
    [Fact]
    public void Practice_can_only_deliver_an_entry_still_in_the_current_results()
    {
        using var practice = new OnboardingPractice();
        var initial = practice.Search("");
        Assert.Equal(3, initial.Count);
        var other = initial.First();
        Assert.False(practice.TryReceive(other.Id));
        Assert.Equal(other.Text, practice.Received);
        var meeting = Assert.Single(practice.Search("会议 8652"));
        Assert.Null(practice.Received);
        Assert.False(practice.TryReceive(other.Id));
        Assert.Null(practice.Received);
        Assert.True(practice.TryReceive(meeting.Id));
        Assert.Equal("周五会议号：8652", practice.Received);
        Assert.Empty(practice.Search("no match"));
        Assert.False(practice.TryReceive(meeting.Id));
        Assert.Null(practice.Received);
    }

    [Fact]
    public void Reopening_the_exercise_has_no_previous_query_or_delivery_and_never_searches_the_real_history()
    {
        using var database = new TempDatabase();
        using var history = EntryStore.Open(database.FilePath);
        history.Append("private fixture 8652", "notes", DateTimeOffset.UnixEpoch);
        using (var practice = new OnboardingPractice())
        {
            Assert.Empty(practice.Search("private"));
            Assert.True(practice.TryReceive(Assert.Single(practice.Search("8652")).Id));
        }
        using var replay = new OnboardingPractice();
        Assert.Null(replay.Received);
        Assert.Equal(3, replay.Search("").Count);
        Assert.Equal("private fixture 8652", Assert.Single(history.Recent(10)).Text);
    }

    [Fact]
    public void The_example_explains_real_destinations_without_displaying_private_url_parts()
    {
        var settings = new AppSettings();
        Assert.Contains("未配置", OnboardingPractice.TranslationNotice(settings));
        var free = OnboardingPractice.TranslationNotice(settings with { TranslationBackend = TranslationBackendKind.Free });
        Assert.Contains("微软", free);
        Assert.Contains("腾讯", free);
        var own = OnboardingPractice.TranslationNotice(settings with { BackendBaseUrl = "https://models.example:8443/api/v1" });
        Assert.Contains("models.example:8443", own);
        Assert.DoesNotContain("/api/", own);
        var malformed = OnboardingPractice.TranslationNotice(settings with { BackendBaseUrl = "not a url?private=1" });
        Assert.DoesNotContain("private", malformed);
    }
}
