using System.Globalization;

namespace Shiyu.Core;

/// <summary>免费引擎里的哪一家（票 41：必应为主，腾讯兜底）。</summary>
public enum FreeEngineName
{
    Bing,
    Tencent,
}

/// <summary>
/// 免费引擎的近况（评审 2026-10-16 F-14）：免费引擎坏了只能发版修，用户却看不到它此刻怎样。设置的
/// 翻译方式卡据此写出上次成功、上次失败各是几点、哪一家，以及此刻在用哪一家。
///
/// 只记时间、引擎名与固定的状态文案，不记原文、译文、语言；进程级，重启从空白开始——它回答的是"刚才那几次怎么了"，
/// 不是一份要存盘的履历。线程安全：翻译在后台线程上记，设置窗在界面线程上读。
/// </summary>
public sealed class FreeEngineStatus
{
    private readonly FreeEngineHealth _health;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private (DateTimeOffset At, FreeEngineName Engine)? _lastSuccess;
    private (DateTimeOffset At, string Description)? _lastFailure;

    internal FreeEngineStatus(FreeEngineHealth health, TimeProvider clock)
    {
        _health = health;
        _clock = clock;
    }

    /// <summary>生产用：与 <see cref="FreeEngineHealth.Shared"/> 同为进程级。</summary>
    public static FreeEngineStatus Shared { get; } = new(FreeEngineHealth.Shared, TimeProvider.System);

    /// <summary>记了新的一笔。可能在任何线程上触发；订阅方自己回界面线程。</summary>
    public event Action? Changed;

    /// <summary>一次翻译整段译完；<paramref name="engine"/> 是译最后一块的那一家。</summary>
    internal void RecordSuccess(FreeEngineName engine)
    {
        lock (_gate)
        {
            _lastSuccess = (_clock.GetUtcNow(), engine);
        }

        Changed?.Invoke();
    }

    internal void RecordBingFailure(bool tencentCooling) => RecordFailure(tencentCooling
        ? "微软必应未能提供译文，腾讯交互翻译暂停中，暂未重试"
        : "微软必应未能提供译文，转用腾讯");

    internal void RecordUnavailable(FreeEngineIssue issue) => RecordFailure(issue switch
    {
        FreeEngineIssue.Timeout => "微软必应未能提供译文，腾讯交互翻译超时",
        FreeEngineIssue.Busy => "腾讯交互翻译繁忙，已暂停请求",
        FreeEngineIssue.Incomplete => "腾讯交互翻译返回的译文不完整",
        FreeEngineIssue.Refused => "腾讯交互翻译未接受本次请求",
        _ => "微软和腾讯都未能提供译文",
    });

    private void RecordFailure(string description)
    {
        lock (_gate)
        {
            _lastFailure = (_clock.GetUtcNow(), description);
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// 卡上的几行字，时间按本机时区：今天的只写钟点，更早的带上日期。
    /// </summary>
    public IReadOnlyList<string> Describe(TimeZoneInfo? zone = null) => Snapshot(zone).Lines;

    /// <summary>状态和下一次改变的时间一起返回。只刷新显示，不触发翻译或网络预热。</summary>
    public (IReadOnlyList<string> Lines, TimeSpan? RefreshAfter) Snapshot(TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var now = _clock.GetUtcNow();
        (DateTimeOffset At, FreeEngineName Engine)? success;
        (DateTimeOffset At, string Description)? failure;
        lock (_gate)
        {
            success = _lastSuccess;
            failure = _lastFailure;
        }

        var lines = new List<string>();
        if (success is null && failure is null)
        {
            lines.Add("这次启动以来还没用免费引擎翻译过。");
        }

        if (success is { } ok)
        {
            lines.Add($"上次成功：{When(ok.At, now, zone)} · {NameOf(ok.Engine)}");
        }

        if (failure is { } bad)
        {
            lines.Add($"上次失败：{When(bad.At, now, zone)} · {bad.Description}");
        }

        var (bing, tencent) = _health.Cooldowns;
        TimeSpan? refreshAfter = null;
        if (tencent is { } retry)
        {
            var current = bing is null ? "现在用：微软必应" : "免费引擎暂时不可用";
            var (at, engine) = bing is { } first && first <= retry ? (first, "微软") : (retry, "腾讯");
            refreshAfter = at - now;
            lines.Add($"{current}（{RetryAt(at, now, zone)} 起再试{engine}）");
        }
        else if (bing is { } next)
        {
            refreshAfter = next - now;
            lines.Add($"现在用：{NameOf(FreeEngineName.Tencent)}（{RetryAt(next, now, zone)} 起再试微软）");
        }
        else lines.Add($"现在用：{NameOf(FreeEngineName.Bing)}，不可用时自动改用腾讯");

        return (lines, refreshAfter);
    }

    private static string RetryAt(DateTimeOffset deadline, DateTimeOffset now, TimeZoneInfo zone)
    {
        var remainder = deadline.Ticks % TimeSpan.TicksPerSecond;
        if (remainder != 0) deadline = deadline.AddTicks(TimeSpan.TicksPerSecond - remainder);
        var local = TimeZoneInfo.ConvertTime(deadline, zone);
        var format = local.Date == TimeZoneInfo.ConvertTime(now, zone).Date
            ? "HH':'mm':'ss" : "M'月'd'日' HH':'mm':'ss";
        return local.ToString(format, CultureInfo.InvariantCulture);
    }

    public static string NameOf(FreeEngineName engine) => engine switch
    {
        FreeEngineName.Bing => "微软必应",
        _ => "腾讯交互翻译",
    };

    private static string When(DateTimeOffset at, DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        return local.Date == TimeZoneInfo.ConvertTime(now, zone).Date
            ? local.ToString("HH':'mm", CultureInfo.InvariantCulture)
            : local.ToString("M'月'd'日' HH':'mm", CultureInfo.InvariantCulture);
    }
}
