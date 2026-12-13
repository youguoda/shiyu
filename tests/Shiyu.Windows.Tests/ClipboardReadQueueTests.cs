using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.Windows.Tests;

public class ClipboardReadQueueTests
{
    [Fact]
    public void A_notification_during_pause_cannot_become_a_retry_after_the_deadline()
    {
        var now = DateTimeOffset.UnixEpoch;
        var pause = new RecordingPause();
        var queue = new ClipboardReadQueue(pause);
        Assert.True(queue.Begin(now));
        Assert.Equal(15u, queue.Defer(new("earlier", null, 123, 81)));
        pause.PauseFor(TimeSpan.FromSeconds(1), now);
        Assert.False(queue.Begin(now.AddMilliseconds(999)));
        Assert.Null(queue.Take(123, now.AddSeconds(1)));
        Assert.True(queue.Begin(now.AddSeconds(1)));
        Assert.Equal(15u, queue.Defer(new("new", null, 124, 82)));
        Assert.Equal("new", queue.Take(124, now.AddSeconds(2))?.SourceApp);
    }

    [Fact]
    public void A_retry_during_pause_is_discarded_even_if_the_user_resumes_manually()
    {
        var now = DateTimeOffset.UnixEpoch;
        var pause = new RecordingPause();
        var queue = new ClipboardReadQueue(pause);
        queue.Begin(now);
        queue.Defer(new("old", null, 7, 81));
        pause.PauseUntilResumed();
        Assert.Null(queue.Take(7, now));
        pause.Resume();
        Assert.Null(queue.Take(7, now));
    }

    [Fact]
    public void Quick_retries_preserve_origin_stop_after_three_backoffs_and_discard_changed_sequences()
    {
        var now = DateTimeOffset.UnixEpoch;
        var queue = new ClipboardReadQueue(null);
        Assert.True(queue.Begin(now));
        var request = new ClipboardReadQueue.Pending("notes", "fixture.exe", 7, 81);
        foreach (var gap in new uint[] { 100, 300, 800, 0 })
        {
            for (var i = 0; i < 7; i++)
            {
                Assert.Equal(15u, queue.Defer(request));
                Assert.Equal(request, queue.Take(7, now));
                Assert.Null(queue.Take(7, now));
            }
            if (gap == 0) break;
            Assert.Equal(gap, queue.Defer(request));
            Assert.Equal(request, queue.Take(7, now));
        }
        Assert.Equal(3, queue.Retries);
        Assert.Null(queue.Defer(request));
        queue.Begin(now);
        Assert.Equal(15u, queue.Defer(request with { Sequence = 9 }));
        Assert.Null(queue.Take(10, now));
        Assert.Null(queue.Take(9, now));
    }

    [Theory]
    [InlineData(0x001E, 0, true)]   // WM_TIMECHANGE
    [InlineData(0x0218, 18, true)]  // PBT_APMRESUMEAUTOMATIC
    [InlineData(0x0218, 7, true)]   // PBT_APMRESUMESUSPEND
    [InlineData(0x0218, 6, true)]   // PBT_APMRESUMECRITICAL
    [InlineData(0x0218, 4, false)]  // PBT_APMSUSPEND
    [InlineData(0x0113, 7, false)]
    public void Only_clock_and_resume_messages_require_a_deadline_check(int message, int code, bool expected)
    {
        var received = new WindowMessage((uint)message, new IntPtr(code), IntPtr.Zero);
        Assert.Equal(expected, received.ClockOrResume);
        Assert.False(received.Handled);
    }
}
