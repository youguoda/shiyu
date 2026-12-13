namespace Shiyu.Core;

/// <summary>
/// 管理窗列表的日期分组（票 24 / UI 报告 §6.4）：今天 / 昨天 / 本周 / 更早。
/// 日期按本地日历日切（与 <see cref="RelativeTime"/> 的"今天/昨天"同一口径：
/// 凌晨复制的东西在早上八点仍属于"今天"）；"本周"是 7 天内的口语周，不是
/// 周一起算的历法周——用户翻历史时想的是"这几天"，不是本周几。
/// </summary>
public static class HistoryGroups
{
    public const string Pinned = "置顶";

    public const string ExactMatch = "正文完全匹配";

    public const string Today = "今天";

    public const string Yesterday = "昨天";

    public const string ThisWeek = "本周";

    public const string Earlier = "更早";

    /// <summary>
    /// The date bucket a timestamp belongs to. Both instants are UTC; the
    /// calendar-day comparison runs in <paramref name="zone"/> (defaults to
    /// local, like the list's relative times, so the two never disagree).
    /// </summary>
    public static string DateKeyOf(DateTimeOffset utc, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var local = TimeZoneInfo.ConvertTime(utc, zone);
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;

        return (today - local.Date).Days switch
        {
            <= 0 => Today,
            1 => Yesterday,
            < 7 => ThisWeek,
            _ => Earlier,
        };
    }

    /// <summary>与查询游标一致：置顶、正文完全匹配、日期由新到旧；空查询没有匹配组。</summary>
    public static int Rank(string key) => key switch
    {
        Pinned => 0,
        ExactMatch => 1,
        Today => 2,
        Yesterday => 3,
        ThisWeek => 4,
        Earlier => 5,
        _ => 6,
    };
}
