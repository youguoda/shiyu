using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.Windows.Tests;

[CollectionDefinition("Clipboard diagnostics", DisableParallelization = true)]
public sealed class ClipboardDiagnosticsCollection;

// Drive the real message handler with synthetic payloads and a virtual clock.
// No listener registration, clipboard access, timer or OS input is involved.
[Collection("Clipboard diagnostics")]
public sealed class ClipboardMonitorTests
{
    private sealed class TestImage(long fingerprint = 0) : IClipboardImage
    {
        public Task<RenderedImage> RenderAsync(CancellationToken cancellation = default)
            => fingerprint == 0 ? throw new InvalidOperationException("unexpected image decode")
                : Task.FromResult(new RenderedImage([1], [2], 10, 10, fingerprint));
    }

    private sealed class Diagnostics : ILogSink
    {
        public List<string> Lines { get; } = [];
        public void WriteLine(string line) => Lines.Add(line);
    }

    private sealed class Fixture : IDisposable
    {
        public static readonly IntPtr Self = new(77);
        public IntPtr Owner = new(81);
        public uint Sequence = 123;
        public string Source = "fixture-a";
        public string? Text = "sample";
        public bool Excluded;
        public IReadOnlyList<string> Files = [];
        public IClipboardImage? Image;
        public int Opens, Closes, PayloadReads, Origins, Clock, BusyUntil;
        public bool FailTimer;
        public bool Locked;
        public Action? AfterOpen, DuringOrigin, DuringMarker, DuringRead;
        public readonly RecordingPause Pause = new();
        public readonly List<ClipboardSnapshot> Received = [];
        public readonly List<uint> Delays = [];
        public readonly WindowsClipboardMonitor Monitor;
        public IntPtr Timer, LastRequestedTimer;
        private int _due;

        public Fixture()
        {
            Monitor = new WindowsClipboardMonitor(Self, new ClipboardReadPort(
                Sequence: () => Sequence,
                Owner: () => Owner,
                Foreground: () =>
                {
                    Origins++;
                    var source = Source;
                    DuringOrigin?.Invoke();
                    return (source, source + ".exe");
                },
                Open: () =>
                {
                    Opens++;
                    if (Clock < BusyUntil) return false;
                    Assert.False(Locked);
                    Locked = true;
                    AfterOpen?.Invoke();
                    return true;
                },
                Close: () => { Assert.True(Locked); Locked = false; Closes++; },
                Excluded: () => { Assert.True(Locked); DuringMarker?.Invoke(); return Excluded; },
                Text: () => { DuringRead?.Invoke(); return Read(Text); },
                Html: () => Read("<b>sample</b>"),
                Rtf: () => Read("sample-rtf"),
                Files: () => Read(Files),
                Image: () => Read(Image),
                Schedule: (id, delay) =>
                {
                    // A nested notification may queue a retry while its caller
                    // is still reading. The retry runs on the next message.
                    Assert.Equal(IntPtr.Zero, Timer);
                    Assert.NotEqual(IntPtr.Zero, id);
                    LastRequestedTimer = id;
                    Delays.Add(delay);
                    if (FailTimer) return false;
                    Timer = id;
                    _due = Clock + (int)delay;
                    return true;
                },
                Cancel: id => { if (id == Timer) Timer = IntPtr.Zero; }), Pause);
            Monitor.Changed += row => { Assert.False(Locked); Received.Add(row); };
        }

        private T Read<T>(T value)
        {
            Assert.True(Locked);
            PayloadReads++;
            return value;
        }

        public void Notify() => Monitor.OnMessage(new WindowMessage(NativeMethods.WmClipboardUpdate, 0, 0));
        public void Tick(IntPtr timer) => Monitor.OnMessage(new WindowMessage(NativeMethods.WmTimer, timer, 0));
        public void Drain()
        {
            for (var i = 0; Timer != 0 && i < 50; i++)
            {
                Clock = _due;
                Tick(Timer);
            }
            Assert.Equal(IntPtr.Zero, Timer);
        }

        public void Dispose() => Monitor.Dispose();
    }

    [Theory]
    [InlineData("sequence")]
    [InlineData("self")]
    [InlineData("other-owner")]
    [InlineData("pause")]
    public void Opening_must_still_belong_to_the_notification_before_reading_any_payload(string change)
    {
        using var f = new Fixture();
        f.AfterOpen = () =>
        {
            switch (change)
            {
                case "sequence": f.Sequence++; f.Text = "next"; break;
                case "self": f.Owner = Fixture.Self; break;
                case "other-owner": f.Owner = new IntPtr(82); break;
                case "pause": f.Pause.PauseUntilResumed(); break;
            }
        };
        f.Notify();
        Assert.Equal(1, f.Closes);
        Assert.Empty(f.Received);
        Assert.Equal(0, f.PayloadReads);
        Assert.Empty(f.Delays);
    }

    [Fact]
    public void A_copy_during_foreground_lookup_never_inherits_the_old_source()
    {
        using var f = new Fixture();
        f.DuringOrigin = () => { f.Sequence++; f.Source = "fixture-b"; f.Text = "next"; };
        f.Notify();
        f.DuringOrigin = null;
        f.Notify();
        var row = Assert.Single(f.Received);
        Assert.Equal("fixture-b", row.SourceApp);
        Assert.Equal("next", row.Text);
    }

    [Fact]
    public void A_busy_app_can_hold_the_clipboard_for_700ms_without_blocking_the_message_window()
    {
        using var f = new Fixture { BusyUntil = 700 };
        f.Notify();
        Assert.Equal(1, f.Opens);
        Assert.Equal(0, f.Clock);
        Assert.NotEqual(IntPtr.Zero, f.Timer);
        f.Source = "later-foreground";
        f.Drain();
        var row = Assert.Single(f.Received);
        Assert.Equal("fixture-a", row.SourceApp);
        Assert.Equal("fixture-a.exe", row.SourceExePath);
        Assert.Equal("sample", row.Text);
        Assert.Equal("<b>sample</b>", row.Html);
        Assert.Equal("sample-rtf", row.Rtf);
        Assert.Equal(1, f.Origins);
        Assert.Equal(1, f.Closes);
        Assert.InRange(f.Clock, 700, 1700);
    }

    [Fact]
    public void A_queued_old_timer_cannot_spend_the_new_copys_retry_or_cancel_it()
    {
        using var f = new Fixture { BusyUntil = 3000 };
        f.Notify();
        var old = f.Timer;
        f.Sequence++;
        f.Source = "fixture-b";
        f.Text = "next";
        f.Notify();
        var current = f.Timer;
        var attempts = f.Opens;
        f.Tick(old);
        Assert.Equal(attempts, f.Opens);
        Assert.NotEqual(IntPtr.Zero, current);
        Assert.Equal(current, f.Timer);
        f.BusyUntil = 0;
        f.Drain();
        Assert.Equal("fixture-b", Assert.Single(f.Received).SourceApp);
    }

    [Fact]
    public void A_failed_timer_is_not_a_future_read_request()
    {
        using var f = new Fixture { BusyUntil = 3000, FailTimer = true };
        f.Notify();
        Assert.Single(f.Delays);
        f.BusyUntil = 0;
        f.Tick(f.LastRequestedTimer);
        Assert.Empty(f.Received);
        Assert.Equal(0, f.PayloadReads);
        f.Notify();
        Assert.Single(f.Received);
    }

    [Theory]
    [InlineData(false, 32, 1620, 3)]
    [InlineData(true, 1, 0, 0)]
    public void Exhaustion_or_timer_failure_reports_one_numeric_miss_and_stops(
        bool failTimer, int opens, int elapsed, int rereads)
    {
        using var f = new Fixture { BusyUntil = int.MaxValue, FailTimer = failTimer };
        var log = new Diagnostics();
        Log.Attach(log);
        try
        {
            f.Notify();
            f.Drain();
            f.Tick(f.LastRequestedTimer);
        }
        finally { Log.Detach(); }
        Assert.Equal(opens, f.Opens);
        Assert.Equal(elapsed, f.Clock);
        Assert.Equal(0, f.Closes);
        Assert.Empty(f.Received);
        Assert.Matches($@"^\S+ info ClipboardReadMissed rereads={rereads}$", Assert.Single(log.Lines));
    }

    [Theory]
    [InlineData("sequence")]
    [InlineData("owner")]
    [InlineData("self")]
    [InlineData("pause")]
    [InlineData("paused-notification")]
    [InlineData("disposed")]
    public void Invalidated_retries_do_not_reopen_or_replay_after_resume(string change)
    {
        using var f = new Fixture { BusyUntil = 1 };
        f.Notify();
        var id = f.Timer;
        Assert.NotEqual(IntPtr.Zero, id);
        switch (change)
        {
            case "sequence": f.Sequence++; break;
            case "owner": f.Owner = 82; break;
            case "self": f.Owner = Fixture.Self; break;
            case "pause": f.Pause.PauseUntilResumed(); break;
            case "paused-notification": f.Pause.PauseUntilResumed(); f.Notify(); f.Pause.Resume(); break;
            case "disposed": f.Monitor.Dispose(); break;
        }
        f.Drain();
        f.Pause.Resume();
        f.Tick(id);
        Assert.Equal(1, f.Opens);
        Assert.Equal(1, f.Origins);
        Assert.Empty(f.Received);
    }

    [Theory]
    [InlineData("foreground")]
    [InlineData("open")]
    [InlineData("read")]
    public void Reentrant_update_wins_even_if_the_system_sequence_has_not_advanced(string phase)
    {
        using var f = new Fixture();
        void Replace()
        {
            f.DuringOrigin = f.AfterOpen = f.DuringRead = null;
            if (phase == "foreground") f.BusyUntil = 1;
            f.Source = "fixture-b";
            f.Notify();
        }
        switch (phase)
        {
            case "foreground": f.DuringOrigin = Replace; break;
            case "open": f.AfterOpen = Replace; break;
            case "read": f.DuringRead = Replace; break;
        }
        f.Notify();
        Assert.Empty(f.Received);
        Assert.False(f.Locked);
        Assert.Single(f.Delays);
        f.Drain();
        Assert.Equal("fixture-b", Assert.Single(f.Received).SourceApp);
    }

    [Theory]
    [InlineData("marker", 0)]
    [InlineData("text", 1)]
    public void Pausing_while_the_owner_renders_a_format_stops_before_the_next(string format, int expectedReads)
    {
        using var f = new Fixture();
        if (format == "marker") f.DuringMarker = f.Pause.PauseUntilResumed;
        else f.DuringRead = f.Pause.PauseUntilResumed;
        f.Notify();
        Assert.Equal(expectedReads, f.PayloadReads);
        Assert.Empty(f.Received);
        Assert.Equal(1, f.Closes);
    }

    [Fact]
    public void An_empty_clipboard_and_a_failed_reader_both_close_without_a_retry()
    {
        using var f = new Fixture { Text = null };
        f.Notify();
        f.DuringRead = () => throw new IOException("test reader");
        Assert.Throws<IOException>(f.Notify);
        Assert.Empty(f.Received);
        Assert.Empty(f.Delays);
        Assert.Equal(2, f.Closes);
        Assert.False(f.Locked);
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("self")]
    [InlineData("unknown-sequence")]
    [InlineData("disposed")]
    public void Unusable_notifications_do_not_even_query_the_foreground(string reason)
    {
        using var f = new Fixture();
        switch (reason)
        {
            case "paused": f.Pause.PauseUntilResumed(); break;
            case "self": f.Owner = Fixture.Self; break;
            case "unknown-sequence": f.Sequence = 0; break;
            case "disposed": f.Monitor.Dispose(); break;
        }
        f.Notify();
        Assert.Equal(0, f.Origins);
        Assert.Equal(0, f.Opens);
        Assert.Empty(f.Received);
    }

    [Fact]
    public void Exclusion_marker_precedes_every_payload_format()
    {
        using var f = new Fixture { Excluded = true, Text = null, Image = new TestImage() };
        f.Notify();
        Assert.Equal(0, f.PayloadReads);
        Assert.Empty(f.Received);
        Assert.Equal(1, f.Closes);
    }

    [Fact]
    public void Text_files_and_images_have_distinct_priority_and_unneeded_formats_are_not_requested()
    {
        var image = new TestImage();
        using var f = new Fixture { Files = ["first.txt", "second.txt"], Image = image };
        f.Notify();
        Assert.Equal(3, f.PayloadReads); // Unicode, HTML, RTF
        f.Sequence++;
        f.Text = null;
        f.Notify();
        Assert.Equal(5, f.PayloadReads); // Unicode, files
        f.Sequence++;
        f.Files = [];
        f.Notify();
        Assert.Equal(8, f.PayloadReads); // Unicode, files, image bytes
        Assert.Collection(f.Received,
            row => Assert.Equal("sample", row.Text),
            row => Assert.Equal(["first.txt", "second.txt"], row.Files),
            row => Assert.Same(image, row.Image));
        Assert.Equal(3, f.Closes);
    }

    [Fact]
    public void Delayed_rendering_can_advance_the_sequence_inside_a_successful_read()
    {
        using var f = new Fixture();
        f.DuringRead = () => f.Sequence++;
        f.Notify();
        Assert.Equal("sample", Assert.Single(f.Received).Text);
        Assert.Equal(1, f.Closes);
    }

    [Fact]
    public void Content_replaced_during_retry_cannot_bypass_source_exclusion_or_trigger_a_badge()
    {
        using var f = new Fixture { BusyUntil = 1 };
        using var store = EntryStore.Open(":memory:");
        using var pipeline = new ClipboardPipeline(f.Monitor, store, TimeProvider.System,
            new ExclusionPolicy([ExclusionRule.ForSourceApp("fixture-b")])) { Pause = f.Pause };
        var badges = new List<string?>();
        pipeline.BadgeDeserved += (_, app) => badges.Add(app);
        f.Notify();
        f.AfterOpen = () =>
        {
            f.Sequence++;
            f.Source = "fixture-b";
            f.Text = "This copy belongs to another application.";
        };
        f.Drain();
        f.AfterOpen = null;
        f.Notify();
        Assert.Empty(store.Recent(10));
        Assert.Empty(badges);

        f.Sequence++;
        f.Owner = 0; // A stable null owner is legal.
        f.Source = "fixture-c";
        f.Text = "An ordinary copy should still work.";
        f.Notify();
        var row = Assert.Single(store.Recent(10));
        Assert.Equal(f.Source, row.SourceApp);
        Assert.Equal(f.Text, row.Text);
        Assert.Equal(f.Source, Assert.Single(badges));
    }

    [Fact]
    public async Task Mixed_busy_notifications_keep_all_100_origins_in_order_through_storage()
    {
        using var f = new Fixture();
        using var store = EntryStore.Open(":memory:");
        var dir = Directory.CreateTempSubdirectory("shiyu-read-");
        using var pipeline = new ClipboardPipeline(f.Monitor, store, TimeProvider.System,
            new ExclusionPolicy(), new ImageArchive(dir.FullName));
        try
        {
            for (var i = 0; i < 100; i++)
            {
                f.Sequence++;
                f.Owner = 100 + i;
                f.Source = $"fixture-{i}";
                f.Text = i % 3 == 0 ? $"copy {i}" : null;
                f.Image = i % 3 == 1 ? new TestImage(i) : null;
                f.Files = i % 3 == 2 ? [$"copy-{i}.txt"] : [];
                f.BusyUntil = f.Clock + (i % 2 == 0 ? 1 : 700);
                f.Notify();
                f.Source = "focus-moved";
                f.Drain();
            }
            await pipeline.Idle;
            var rows = store.Recent(101).Reverse().ToArray();
            Assert.Equal(100, rows.Length);
            for (var i = 0; i < rows.Length; i++)
            {
                Assert.Equal($"fixture-{i}", rows[i].SourceApp);
                Assert.Equal((i % 3) switch { 0 => EntryKind.Text, 1 => EntryKind.Image, _ => EntryKind.Files }, rows[i].Kind);
            }
        }
        finally
        {
            await pipeline.Idle;
            dir.Delete(recursive: true);
        }
    }
}
