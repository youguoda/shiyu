using System.Diagnostics;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App.Tests;

/// <summary>
/// 划词热键取词挪出 UI 线程（10WH R1）：热键在 UI 线程按下，<c>SelectionCapture.Capture()</c>
/// 里四处 <c>Thread.Sleep</c> 的等待（修饰键、轮询剪贴板、BusyRead、还原重试）整段在
/// 线程池上跑完；await 回到 UI 线程后才弹面板/托盘提示。这里用真实 <see cref="SelectionCapture"/>
/// 配一个走真实 <c>Thread.Sleep</c> 的假平台，在 <see cref="StaHost"/> 的 Dispatcher 线程上
/// 驱动 <see cref="SelectionModule.TranslateSelection"/>，量的是 UI 线程有没有被占住。
/// </summary>
[Collection(nameof(StaHost))]
public sealed class SelectionHotkeyTests(StaHost ui)
{
    // 15ms 轮询，与产品默认一致；等修饰键 150ms、答案 30ms 应答，取词整段 ~180ms。
    private static readonly CaptureTiming Timing =
        new(TimeSpan.FromMilliseconds(15), TimeSpan.FromMilliseconds(400))
        {
            ModifierRelease = TimeSpan.FromMilliseconds(150),
        };

    /// <summary>
    /// 假取词平台，但 <see cref="Wait"/> 用真实 <see cref="Thread.Sleep(TimeSpan)"/>：等待真的
    /// 占住调用线程（修复前它就是 UI 线程），所以测试能直接量到 UI 线程是否被阻塞。
    /// </summary>
    private sealed class TimedPlatform : ICapturePlatform
    {
        private readonly TimeSpan _modifierHold;
        private readonly TimeSpan _answerAfter;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private uint _sequence = 10;
        private string? _clipboard = "before";
        private bool _answered;
        private TimeSpan _copyAt;
        private int _heldChecks;
        private int _copies;
        private int _restores;

        public TimedPlatform(TimeSpan modifierHold, TimeSpan answerAfter)
        {
            _modifierHold = modifierHold;
            _answerAfter = answerAfter;
        }

        public bool FailCopy { get; set; }
        public bool ReadFails { get; set; }
        public bool RestoreFails { get; set; }
        public int CopyThreadId { get; private set; }
        public int Copies => _copies;
        public int Restores => _restores;
        public int RestoreAttempts { get; private set; }
        public string? CurrentClipboard => _clipboard;

        public uint ClipboardSequenceNumber() => _sequence;

        public string? ReadClipboardText() => _clipboard;

        public ClipboardBackup? Backup()
            => ReadFails ? null : new(_clipboard, null, null, [], false, [], _clipboard is null);

        public bool Restore(ClipboardBackup backup, uint? expectedSequence = null)
        {
            RestoreAttempts++;
            if (RestoreFails || (expectedSequence is not null && expectedSequence != _sequence))
            {
                return false;
            }

            _clipboard = backup.Text;
            _sequence++;
            _restores++;
            return true;
        }

        public bool OwnsClipboard() => false;

        public void SendCopyKeystroke()
        {
            CopyThreadId = Environment.CurrentManagedThreadId;
            _copies++;
            if (FailCopy)
            {
                throw new InvalidOperationException("fixture capture failure");
            }

            _answered = false;
            _copyAt = _clock.Elapsed;
        }

        public bool ModifiersHeld() => _heldChecks++ * 15 < _modifierHold.TotalMilliseconds;

        public void Wait(TimeSpan duration)
        {
            Thread.Sleep(duration);
            // 目标应用在约定的应答时间之后把选中文字放上剪贴板（像真的 Ctrl+C 应答）。
            if (!_answered && _copies > 0 && _clock.Elapsed - _copyAt >= _answerAfter)
            {
                _answered = true;
                _clipboard = "the selected words";
                _sequence++;
            }
        }

        public bool WriteClipboardText(string? text, uint? expectedSequence = null) => throw new NotSupportedException();

        public void SendPasteKeystroke() => throw new NotSupportedException();
    }

    private static SelectionModule Build(
        TimedPlatform platform, Action<string, Action?, string?> showPanel, Action<string, string> notify,
        Action? warmUp = null, string? sourceApp = "fixture", bool elevated = false,
        ExclusionPolicy? exclusions = null, List<int>? threads = null, CaptureTiming? timing = null)
    {
        var capture = new SelectionCapture(platform, timing ?? Timing);
        return new SelectionModule(new SelectionModule.SelectionHotkeyDependencies(
            capture,
            () => exclusions ?? new ExclusionPolicy(),
            () =>
            {
                threads?.Add(Environment.CurrentManagedThreadId);
                return sourceApp;
            },
            () =>
            {
                threads?.Add(Environment.CurrentManagedThreadId);
                return elevated;
            },
            notify,
            showPanel,
            warmUp));
    }

    [Fact]
    public async Task Hotkey_capture_runs_off_the_ui_thread_and_keeps_the_dispatcher_responsive()
    {
        var platform = new TimedPlatform(
            modifierHold: TimeSpan.FromMilliseconds(150),
            answerAfter: TimeSpan.FromMilliseconds(30));
        var shown = new TaskCompletionSource<(string Text, string? App, int Thread)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = new List<string>();
        var gateThreads = new List<int>();
        var warmUpThread = 0;
        var module = Build(
            platform,
            (text, _, app) => shown.TrySetResult((text, app, Environment.CurrentManagedThreadId)),
            (_, message) => notified.Add(message),
            warmUp: () => warmUpThread = Environment.CurrentManagedThreadId,
            threads: gateThreads);

        int uiThread = 0;
        var callElapsed = TimeSpan.Zero;
        var captureElapsed = TimeSpan.Zero;
        var pingElapsed = TimeSpan.Zero;
        var pingThread = 0;
        var pingDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new Stopwatch();
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await ui.Run(() =>
        {
            uiThread = Environment.CurrentManagedThreadId;

            var ping = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            ping.Tick += (_, _) =>
            {
                ping.Stop();
                pingElapsed = clock.Elapsed;
                pingThread = Environment.CurrentManagedThreadId;
                pingDone.TrySetResult();
            };
            ping.Start();

            clock.Restart();
            module.TranslateSelection();
            callElapsed = clock.Elapsed;
            returned.SetResult();
        });

        await returned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var panel = await shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        captureElapsed = clock.Elapsed;
        await pingDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 1) 热键调用本身立刻返回：取词没有在 UI 线程上同步跑。
        Assert.True(callElapsed < TimeSpan.FromMilliseconds(80),
            $"TranslateSelection returned after {callElapsed.TotalMilliseconds:F1} ms on the UI thread");

        // 2) 取词期间 UI 线程仍在处理消息：20ms 的 DispatcherTimer 在取词结束前就响了。
        Assert.Equal(uiThread, pingThread);
        Assert.True(pingElapsed < captureElapsed - TimeSpan.FromMilliseconds(50),
            $"UI ping at {pingElapsed.TotalMilliseconds:F1} ms vs capture completion at {captureElapsed.TotalMilliseconds:F1} ms");

        // 3) Capture() 的 Ctrl+C 不在 UI 线程上发；闸口（前台名、管理员判定）与预热仍在 UI 线程。
        Assert.NotEqual(uiThread, platform.CopyThreadId);
        Assert.Equal(new[] { uiThread, uiThread }, gateThreads);
        Assert.Equal(uiThread, warmUpThread);

        // 4) 回到 UI 线程弹面板；文字对、来源对；取词已把借走的剪贴板还原。
        Assert.Equal(uiThread, panel.Thread);
        Assert.Equal("the selected words", panel.Text);
        Assert.Equal("fixture", panel.App);
        Assert.Equal("before", platform.CurrentClipboard);
        Assert.Equal(1, platform.Copies);
        Assert.Equal(1, platform.Restores);
        Assert.Empty(notified);
    }

    [Fact]
    public async Task A_second_hotkey_while_a_capture_is_in_flight_is_ignored()
    {
        var platform = new TimedPlatform(
            modifierHold: TimeSpan.FromMilliseconds(150),
            answerAfter: TimeSpan.FromMilliseconds(30));
        var shown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var panelCalls = 0;
        var module = Build(
            platform,
            (text, _, _) =>
            {
                Interlocked.Increment(ref panelCalls);
                shown.TrySetResult(text);
            },
            (_, _) => { });

        await ui.Run(() =>
        {
            module.TranslateSelection();
            // 第一次还在后台等修饰键/答案：第二次热键直接忽略，不再借一次剪贴板。
            module.TranslateSelection();
        });

        Assert.Equal("the selected words", await shown.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await Task.Delay(100);
        Assert.Equal(1, platform.Copies);
        Assert.Equal(1, panelCalls);
    }

    [Fact]
    public async Task A_throwing_capture_is_logged_and_does_not_crash_or_wedge_the_next_hotkey()
    {
        var platform = new TimedPlatform(
            modifierHold: TimeSpan.Zero,
            answerAfter: TimeSpan.FromMilliseconds(15)) { FailCopy = true };
        var notified = new List<(string Message, int Thread)>();
        var shown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var module = Build(
            platform,
            (text, _, _) => shown.TrySetResult(text),
            (_, message) => notified.Add((message, Environment.CurrentManagedThreadId)));

        var sink = new CapturingLogSink();
        Log.Attach(sink);
        try
        {
            int uiThread = 0;
            await ui.Run(() =>
            {
                uiThread = Environment.CurrentManagedThreadId;
                module.TranslateSelection();
            });
            await Task.Delay(400);

            // 异常被 catch：记一条 TranslationFailed、托盘在 UI 线程说一声、没有开面板、进程没崩。
            var line = Assert.Single(sink.Lines, line => line.Contains("TranslationFailed", StringComparison.Ordinal));
            Assert.Contains("selection=1", line);
            var note = Assert.Single(notified);
            Assert.Equal(uiThread, note.Thread);
            Assert.Contains("取词时出了点问题", note.Message);
            Assert.False(shown.Task.IsCompleted);

            // 取词失败后重入标志已放开：下一次热键照常取词、弹面板。
            platform.FailCopy = false;
            await ui.Run(() => module.TranslateSelection());
            Assert.Equal("the selected words", await shown.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(2, platform.Copies);
        }
        finally
        {
            Log.Detach();
        }
    }

    [Fact]
    public async Task Nothing_captured_notifies_once_on_the_ui_thread_and_does_not_open_the_panel()
    {
        // 目标一直不应答：跑满 400ms 轮询后 NothingCaptured。只有托盘一句提示，不弹面板。
        var platform = new TimedPlatform(
            modifierHold: TimeSpan.Zero,
            answerAfter: TimeSpan.FromSeconds(5));
        var notified = new List<(string Title, string Message, int Thread)>();
        var notifyDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var panelCalls = 0;
        var module = Build(
            platform,
            (_, _, _) => Interlocked.Increment(ref panelCalls),
            (title, message) =>
            {
                notified.Add((title, message, Environment.CurrentManagedThreadId));
                notifyDone.TrySetResult();
            });

        int uiThread = 0;
        await ui.Run(() =>
        {
            uiThread = Environment.CurrentManagedThreadId;
            module.TranslateSelection();
        });

        await notifyDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        var note = Assert.Single(notified);
        Assert.Equal(uiThread, note.Thread);
        Assert.Equal("拾语", note.Title);
        Assert.Contains("没有取到文字", note.Message);
        Assert.Equal(0, panelCalls);
        Assert.Equal(0, platform.Restores);
    }

    [Fact]
    public async Task A_clipboard_that_cannot_be_read_notifies_unavailable_on_the_ui_thread_without_capture()
    {
        var platform = new TimedPlatform(
            modifierHold: TimeSpan.Zero,
            answerAfter: TimeSpan.FromMilliseconds(15)) { ReadFails = true };
        var notified = new List<(string Title, string Message, int Thread)>();
        var notifyDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var panelCalls = 0;
        var module = Build(
            platform,
            (_, _, _) => Interlocked.Increment(ref panelCalls),
            (title, message) =>
            {
                notified.Add((title, message, Environment.CurrentManagedThreadId));
                notifyDone.TrySetResult();
            });

        int uiThread = 0;
        await ui.Run(() =>
        {
            uiThread = Environment.CurrentManagedThreadId;
            module.TranslateSelection();
        });

        await notifyDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        var note = Assert.Single(notified);
        Assert.Equal(uiThread, note.Thread);
        Assert.Contains("剪贴板正被其他程序占用", note.Message);
        Assert.Equal(0, panelCalls);
        // 借都没借到：不发 Ctrl+C，也没有要还原的东西。
        Assert.Equal(0, platform.Copies);
    }

    [Fact]
    public async Task A_busy_restore_notifies_once_and_still_opens_the_panel_once_on_the_ui_thread()
    {
        // 取到了答案，但剪贴板一直被别的程序占着，还原重试一次后仍 Busy：
        // 先托盘说明「没能放回你原来的内容」，然后照常弹面板（翻译不丢），各恰好一次，都在 UI 线程。
        var timing = Timing with { RestoreRetryDelays = [TimeSpan.FromMilliseconds(10)] };
        var platform = new TimedPlatform(
            modifierHold: TimeSpan.Zero,
            answerAfter: TimeSpan.FromMilliseconds(15)) { RestoreFails = true };
        var events = new List<(string Kind, string Detail, int Thread)>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var module = Build(
            platform,
            (text, _, app) =>
            {
                events.Add(("panel", text + "|" + app, Environment.CurrentManagedThreadId));
                done.TrySetResult();
            },
            (_, message) =>
            {
                events.Add(("notify", message, Environment.CurrentManagedThreadId));
                done.TrySetResult();
            },
            timing: timing);

        var sink = new CapturingLogSink();
        Log.Attach(sink);
        try
        {
            int uiThread = 0;
            await ui.Run(() =>
            {
                uiThread = Environment.CurrentManagedThreadId;
                module.TranslateSelection();
            });
            await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(150);

            var panel = Assert.Single(events, e => e.Kind == "panel");
            var note = Assert.Single(events, e => e.Kind == "notify");
            Assert.Equal(uiThread, panel.Thread);
            Assert.Equal(uiThread, note.Thread);
            Assert.Equal("the selected words|fixture", panel.Detail);
            Assert.Contains("没能放回你原来的内容", note.Detail);
            Assert.True(events.IndexOf(note) < events.IndexOf(panel), "通知应在面板之前");
            Assert.Contains(sink.Lines, line => line.Contains("ClipboardRestoreFailed", StringComparison.Ordinal)
                && line.Contains("hotkey=true", StringComparison.Ordinal)
                && line.Contains("busy=true", StringComparison.Ordinal));
            // 还原本身尝试过（首试 + 一次重试）但写不上，所以没有真正写回。
            Assert.Equal(2, platform.RestoreAttempts);
            Assert.Equal(0, platform.Restores);
        }
        finally
        {
            Log.Detach();
        }
    }

    [Fact]
    public async Task A_throwing_panel_callback_is_logged_and_releases_the_reentry_guard()
    {
        var platform = new TimedPlatform(
            modifierHold: TimeSpan.Zero,
            answerAfter: TimeSpan.FromMilliseconds(15));
        var calls = 0;
        var module = Build(
            platform,
            (_, _, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new InvalidOperationException("fixture panel failure");
                }
            },
            (_, _) => { });

        var sink = new CapturingLogSink();
        Log.Attach(sink);
        try
        {
            await ui.Run(() => module.TranslateSelection());
            await Task.Delay(400);

            // 外层 catch 记 selection=2，异常不逃出 async void；finally 放开 _capturing。
            Assert.Contains(sink.Lines, line => line.Contains("TranslationFailed", StringComparison.Ordinal)
                && line.Contains("selection=2", StringComparison.Ordinal));
            Assert.Equal(1, calls);

            // 闸门已放开：下一次热键照常取词并再次调用面板回调。
            await ui.Run(() => module.TranslateSelection());
            await Task.Delay(400);
            Assert.Equal(2, calls);
            Assert.Equal(2, platform.Copies);
        }
        finally
        {
            Log.Detach();
        }
    }

    [Fact]
    public async Task Exclusion_and_elevation_gates_stay_on_the_ui_thread_and_never_capture()
    {
        var exclusions = new ExclusionPolicy([ExclusionRule.ForSourceApp("fixture")]);
        var platform = new TimedPlatform(
            modifierHold: TimeSpan.Zero,
            answerAfter: TimeSpan.FromMilliseconds(15));
        var notified = new List<(string Message, int Thread)>();
        var calls = 0;
        var module = Build(
            platform,
            (_, _, _) => Interlocked.Increment(ref calls),
            (_, message) =>
            {
                lock (notified) { notified.Add((message, Environment.CurrentManagedThreadId)); }
            },
            exclusions: exclusions);

        var elevatedPlatform = new TimedPlatform(
            modifierHold: TimeSpan.Zero,
            answerAfter: TimeSpan.FromMilliseconds(15));
        var elevatedNotes = new List<(string Message, int Thread)>();
        var elevatedModule = Build(
            elevatedPlatform,
            (_, _, _) => Interlocked.Increment(ref calls),
            (_, message) =>
            {
                lock (elevatedNotes) { elevatedNotes.Add((message, Environment.CurrentManagedThreadId)); }
            },
            elevated: true);

        int uiThread = 0;
        await ui.Run(() =>
        {
            uiThread = Environment.CurrentManagedThreadId;
            module.TranslateSelection();
            module.TranslateSelection(); // 排除名单只在第一回提醒
            elevatedModule.TranslateSelection();
        });
        await Task.Delay(150);

        Assert.Equal(0, platform.Copies);
        Assert.Equal(0, elevatedPlatform.Copies);
        Assert.Equal(0, calls);
        var excluded = Assert.Single(notified);
        Assert.Equal(uiThread, excluded.Thread);
        Assert.Contains("排除名单", excluded.Message);
        var elevated = Assert.Single(elevatedNotes);
        Assert.Equal(uiThread, elevated.Thread);
        Assert.Contains("管理员身份运行", elevated.Message);
    }

    private sealed class CapturingLogSink : ILogSink
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines
        {
            get { lock (_lines) { return [.. _lines]; } }
        }

        public void WriteLine(string line)
        {
            lock (_lines) { _lines.Add(line); }
        }
    }
}
