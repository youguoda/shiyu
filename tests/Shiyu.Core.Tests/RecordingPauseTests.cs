using Shiyu.Core;
using Shiyu.Core.Tests.Fakes;

namespace Shiyu.Core.Tests;

/// <summary>
/// 暂停记录（评审 2026-10-16 F-06）：共享屏幕、演示、处理不在排除名单里的敏感内容时，不必退出拾语。暂停期间
/// 复制的内容不落库、不弹徽标；到点即恢复——按复制那一刻的时间判定，不等任何定时器。
/// </summary>
public class RecordingPauseTests
{
    private static readonly DateTimeOffset Noon = new(2026, 10, 16, 12, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public void Recording_runs_until_someone_pauses_it()
    {
        var pause = new RecordingPause();

        Assert.False(pause.IsPaused(Noon));
        Assert.Null(pause.Until);
        Assert.Null(pause.Describe(Noon));
    }

    [Fact]
    public void A_timed_pause_ends_at_its_moment_without_anyone_resuming_it()
    {
        var pause = new RecordingPause();
        pause.PauseFor(TimeSpan.FromMinutes(15), Noon);

        Assert.True(pause.IsPaused(Noon.AddMinutes(14)));
        Assert.False(pause.IsPaused(Noon.AddMinutes(15)));
        Assert.Equal(Noon.AddMinutes(15), pause.Until);
        Assert.Equal("已暂停记录剪贴板，12:15 自动恢复", pause.Describe(Noon));
        Assert.Null(pause.Describe(Noon.AddMinutes(16)));
    }

    [Fact]
    public void An_open_pause_lasts_until_resumed()
    {
        var pause = new RecordingPause();
        pause.PauseUntilResumed();

        Assert.True(pause.IsPaused(Noon.AddDays(3)));
        Assert.Null(pause.Until);
        Assert.Equal("已暂停记录剪贴板，直到你恢复", pause.Describe(Noon));

        pause.Resume();
        Assert.False(pause.IsPaused(Noon));
    }

    [Fact]
    public void Every_change_is_announced()
    {
        var pause = new RecordingPause();
        var changes = 0;
        pause.Changed += () => changes++;

        pause.PauseFor(TimeSpan.FromHours(1), Noon);
        pause.PauseUntilResumed();
        pause.Resume();

        Assert.Equal(3, changes);
    }

    [Fact]
    public void An_early_or_repeated_alarm_and_a_late_wake_only_end_the_current_deadline_once()
    {
        var pause = new RecordingPause();
        var changes = 0;
        pause.Changed += () => changes++;
        pause.PauseFor(TimeSpan.FromMinutes(15), Noon);
        pause.PauseFor(TimeSpan.FromHours(1), Noon.AddMinutes(5));
        Assert.False(pause.ResumeIfDue(Noon.AddMinutes(15)));
        var state = Assert.IsType<PausedRecording>(pause.Status(Noon.AddMinutes(15)));
        Assert.Equal(TimeSpan.FromMinutes(50), state.Remaining);
        Assert.Contains("13:05", state.Label);
        Assert.True(pause.ResumeIfDue(Noon.AddHours(4)));
        Assert.False(pause.ResumeIfDue(Noon.AddHours(4)));
        Assert.Null(pause.Until);
        Assert.Null(pause.Status(Noon));
        Assert.Equal(3, changes);
    }

    [Fact]
    public void Manual_pause_and_resume_are_not_undone_by_an_old_alarm()
    {
        var pause = new RecordingPause();
        pause.PauseFor(TimeSpan.FromMinutes(15), Noon);
        pause.PauseUntilResumed();
        Assert.False(pause.ResumeIfDue(Noon.AddHours(1)));
        var state = Assert.IsType<PausedRecording>(pause.Status(Noon));
        Assert.Null(state.Remaining);
        Assert.Contains("手动", state.Label);
        Assert.Contains("历史", state.Details);
        pause.Resume();
        Assert.Null(pause.Status(Noon));
        Assert.False(pause.ResumeIfDue(Noon.AddHours(1)));
    }

    [Fact]
    public void Moving_the_clock_back_or_changing_zone_recomputes_delay_and_the_displayed_time()
    {
        var pause = new RecordingPause();
        pause.PauseFor(TimeSpan.FromMinutes(15), Noon);
        var early = Noon.AddMinutes(-20).ToOffset(TimeSpan.FromHours(5.5));
        Assert.False(pause.ResumeIfDue(early));
        var status = Assert.IsType<PausedRecording>(pause.Status(early));
        Assert.Equal(TimeSpan.FromMinutes(35), status.Remaining);
        Assert.Contains("09:45", status.Label);
        Assert.Contains("09:45", status.Description);
        Assert.True(pause.ResumeIfDue(Noon.AddMinutes(15)));
        Assert.False(pause.IsPaused(Noon));
    }

    [Fact]
    public void Paused_empty_history_does_not_suggest_copying_and_filter_recovery_stays_available()
    {
        var empty = EmptyStates.For(HistoryFilter.None, null, 0, recordingPaused: true);
        Assert.Contains("恢复", empty.Hint);
        Assert.DoesNotContain("它们会出现在这里", empty.Hint);
        Assert.False(empty.OfferClear);
        var filter = new HistoryFilter { Query = "query" };
        Assert.Equal(EmptyStates.For(filter, null, 2), EmptyStates.For(filter, null, 2, recordingPaused: true));
        Assert.True(EmptyStates.For(filter, null, 2, recordingPaused: true).OfferClear);
    }

    [Fact]
    public async Task Paused_files_images_and_text_do_not_change_existing_history_or_start_image_work()
    {
        using var database = new TempDatabase();
        using var store = EntryStore.Open(database.FilePath);
        var kept = store.Append("previous", "fixture", Noon.AddMinutes(-1));
        var monitor = new FakeClipboardMonitor();
        var clock = new TestClock(Noon);
        var pause = new RecordingPause();
        using var pipeline = new ClipboardPipeline(monitor, store, clock, new ExclusionPolicy(),
            new ImageArchive(Path.Combine(Path.GetDirectoryName(database.FilePath)!, "images"))) { Pause = pause };
        var changes = 0;
        store.Changed += () => changes++;
        pause.PauseUntilResumed();
        monitor.EmitFiles(["fixture.txt"]);
        monitor.EmitImage("fixture");
        monitor.Emit("previous");
        await pipeline.Idle;
        Assert.Equal(0, changes);
        Assert.Equal(kept.Id, Assert.Single(store.Search("previous", 5)).Id);
        pause.Resume();
        monitor.EmitFiles(["next.txt"]);
        Assert.Equal(EntryKind.Files, store.MostRecent()!.Kind);
        Assert.Equal(2, store.Count());
    }

    [Fact]
    public void Copies_made_while_paused_leave_no_entry_and_no_badge_and_recording_resumes_on_time()
    {
        using var database = new TempDatabase();
        var clipboard = new FakeClipboardMonitor();
        var clock = new TestClock(Noon);
        using var store = EntryStore.Open(database.FilePath);
        var pause = new RecordingPause();
        using var pipeline = new ClipboardPipeline(clipboard, store, clock, new ExclusionPolicy()) { Pause = pause };
        var badges = new List<string>();
        pipeline.BadgeDeserved += (text, _) => badges.Add(text);

        pause.PauseFor(TimeSpan.FromMinutes(15), clock.GetUtcNow());
        clipboard.Emit("first secret");
        clipboard.Emit("second secret");
        clipboard.Emit("third secret");

        Assert.Empty(store.Recent(limit: 10));
        Assert.Empty(badges);

        clock.Advance(TimeSpan.FromMinutes(15));
        clipboard.Emit("after the pause");

        Assert.Equal("after the pause", Assert.Single(store.Recent(limit: 10)).Text);
    }
}
