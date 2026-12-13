namespace Shiyu.Core.Tests;

public sealed class RelativeTimeTests
{
    private static readonly TimeZoneInfo East = TimeZoneInfo.CreateCustomTimeZone(
        "fixture", TimeSpan.FromHours(8), "fixture", "fixture");

    [Theory]
    [InlineData(-2, "刚刚")]
    [InlineData(0, "刚刚")]
    [InlineData(59, "刚刚")]
    [InlineData(60, "1 分钟前")]
    [InlineData(3599, "59 分钟前")]
    [InlineData(3600, "今天 01:30")]
    [InlineData(9000, "今天 00:00")]
    [InlineData(9001, "昨天 23:59")]
    [InlineData(172800, "2 天前")]
    [InlineData(604800, "12-06")]
    public void Minute_and_calendar_labels_follow_the_display_zone(int ageSeconds, string label)
    {
        var now = new DateTimeOffset(2026, 12, 12, 18, 30, 0, TimeSpan.Zero);
        Assert.Equal(label, RelativeTime.For(now.AddSeconds(-ageSeconds), now, East));
    }

    [Fact]
    public void Two_calendar_days_ago_must_not_read_as_one_day_ago()
    {
        var now = new DateTimeOffset(2026, 12, 13, 0, 1, 0, TimeSpan.Zero);
        var then = new DateTimeOffset(2026, 12, 11, 23, 59, 0, TimeSpan.Zero);
        Assert.Equal("2 天前", RelativeTime.For(then, now, TimeZoneInfo.Utc));
        Assert.Equal("昨天 07:59", RelativeTime.For(then, now, East));
        Assert.Equal(HistoryGroups.ThisWeek, HistoryGroups.DateKeyOf(then, now, TimeZoneInfo.Utc));
        Assert.Equal(HistoryGroups.Yesterday, HistoryGroups.DateKeyOf(then, now, East));
    }

    [Fact]
    public void Week_boundary_and_old_year_match_the_calendar_not_elapsed_hours()
    {
        var now = new DateTimeOffset(2026, 1, 3, 0, 1, 0, TimeSpan.Zero);
        Assert.Equal("6 天前", RelativeTime.For(now.AddDays(-6), now, TimeZoneInfo.Utc));
        var then = now.AddDays(-7).AddHours(22);
        Assert.Equal(HistoryGroups.Earlier, HistoryGroups.DateKeyOf(then, now, TimeZoneInfo.Utc));
        Assert.Equal("2025-12-27", RelativeTime.For(then, now, TimeZoneInfo.Utc));
    }
}
