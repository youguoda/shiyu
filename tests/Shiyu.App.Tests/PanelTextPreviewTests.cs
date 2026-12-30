using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App.Tests;

/// <summary>
/// 10WH: the real PanelWindow used to hand the whole original to a two-line
/// TextBlock and a 320-wide ToolTip, so a 100k selection typeset 100k chars
/// (163.9 ms measured) and 1 MB cost 1.15 s — while <c>_original</c> must keep
/// the full text for translation, copy, history and the direction label.
/// These tests drive the actual window on the STA host: the display is bounded,
/// the backend still receives every character, and short text stays unchanged.
/// </summary>
[Collection(nameof(StaHost))]
public sealed class PanelTextPreviewTests(StaHost ui)
{
    private const string MixedLine =
        "The quick brown fox jumps over the lazy dog. 这是一段中文文本，用来测试翻译面板原文块的排版成本。\n";

    private static string MixedText(int chars)
    {
        var builder = new StringBuilder(chars + MixedLine.Length);
        while (builder.Length < chars)
        {
            builder.Append(MixedLine);
        }

        return builder.ToString(0, chars);
    }

    private static AppSettings Settings => new()
    {
        AutoCopyTranslation = false,
        TranslationLogEnabled = false,
    };

    private sealed class NoClipboard : IHistoryClipboard
    {
        public uint SequenceNumber() => throw new InvalidOperationException();
        public bool SetText(string text, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetRich(string text, string? html, string? rtf, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetImage(byte[] png, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetFiles(IReadOnlyList<string> paths, uint? expectedSequence = null) => throw new InvalidOperationException();
    }

    private sealed class NeverBackend : ITranslationBackend
    {
        public async IAsyncEnumerable<string> TranslateAsync(TranslationRequest request,
            [EnumeratorCancellation] CancellationToken cancellation)
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            yield break;
        }
    }

    /// <summary>Captures the request the panel hands to the backend, then never finishes.</summary>
    private sealed class CapturingBackend : ITranslationBackend
    {
        public TaskCompletionSource<TranslationRequest> Requested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<string> TranslateAsync(TranslationRequest request,
            [EnumeratorCancellation] CancellationToken cancellation)
        {
            Requested.TrySetResult(request);
            await Task.Delay(Timeout.Infinite, cancellation);
            yield break;
        }
    }

    private static PanelWindow NewPanel(HotkeyRegistry hotkeys, Func<ITranslationBackend> backend)
        => new(() => hotkeys, new NoClipboard(), backend, Settings, backendReady: () => true)
        {
            ShowActivated = false,
            IsHitTestVisible = false,
        };

    // Pumps the STA dispatcher until the condition holds or the timeout expires.
    // The test action runs on the dispatcher thread, so async continuations of
    // TranslateAsync (and stream refresh posts) need a frame to run in.
    private static void PumpUntil(Dispatcher dispatcher, Func<bool> condition, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < timeout)
        {
            var frame = new DispatcherFrame();
            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(1);
        }
    }

    // After CloseForGood cancels the in-flight request, let its continuations
    // finish on the STA thread before the host asserts no windows are open.
    private static void Drain(Dispatcher dispatcher, params Task?[] pending)
        => PumpUntil(dispatcher, () => pending.All(task => task is null || task.IsCompleted),
            TimeSpan.FromSeconds(3));

    [Fact]
    public Task A_long_original_shows_a_bounded_preview_while_the_backend_gets_the_whole_text() => ui.Run(() =>
    {
        var text = MixedText(100_000);
        var backend = new CapturingBackend();
        using var messageWindow = new MessageWindow();
        using var hotkeys = new HotkeyRegistry(messageWindow);
        var panel = NewPanel(hotkeys, () => backend);
        Task? running = null;
        try
        {
            running = panel.TranslateAsync(text);

            // The whole text must reach the backend, not the preview.
            Assert.True(backend.Requested.Task.Wait(TimeSpan.FromSeconds(5)),
                "the backend never received a translation request");
            var request = backend.Requested.Task.Result;
            Assert.Equal(100_000, request.Text.Length);
            Assert.Equal(text, request.Text);

            var shown = panel.OriginalText.Text;
            Assert.True(shown.Length <= 700, $"OriginalText.Text was {shown.Length} chars");
            Assert.EndsWith("…", shown, StringComparison.Ordinal);
            Assert.Equal(PanelTextPreview.ForOriginal(text), shown);
            AssertNoLoneSurrogates(shown);

            var toolTip = panel.OriginalText.ToolTip?.ToString() ?? string.Empty;
            Assert.Contains("共 100,000 字", toolTip, StringComparison.Ordinal);
            Assert.True(toolTip.Length < 400, $"tooltip was {toolTip.Length} chars");
            Assert.Equal(PanelTextPreview.ForToolTip(text), toolTip);

            // The block stays at its two-line cap, and the full original lives on.
            Assert.InRange(panel.OriginalText.ActualHeight, 1, 48.5);
            Assert.Same(text, panel.CurrentOriginal);
            // Non-word text never needs the headword copy.
            Assert.Equal(string.Empty, panel.CardWord.Text);
            Assert.False(running.IsCompleted);
        }
        finally
        {
            panel.CloseForGood();
            Drain(panel.Dispatcher, running);
        }
    });

    [Fact]
    public Task A_short_original_keeps_its_exact_text_and_tooltip_and_translates_normally() => ui.Run(() =>
    {
        const string text = "Please confirm the meeting on Friday.\n周五上午十点半。😀";
        string? captured = null;
        var backend = new WholeTextBackend((request, _) =>
        {
            captured = request.Text;
            return Task.FromResult("你好");
        });
        using var messageWindow = new MessageWindow();
        using var hotkeys = new HotkeyRegistry(messageWindow);
        var panel = NewPanel(hotkeys, () => backend);
        Task? running = null;
        try
        {
            running = panel.TranslateAsync(text);
            Assert.Equal(text, panel.OriginalText.Text);
            Assert.Equal(text, panel.OriginalText.ToolTip?.ToString());
            Assert.Same(text, panel.CurrentOriginal);

            PumpUntil(panel.Dispatcher, () => running.IsCompleted, TimeSpan.FromSeconds(10));
            Assert.True(running.IsCompletedSuccessfully, "the short translation did not settle");
            Assert.Equal(text, captured);
            Assert.Equal(text, panel.OriginalText.Text);
            Assert.Equal(text, panel.OriginalText.ToolTip?.ToString());
            Assert.Equal("你好", panel.TranslatedText.Shown);
            Assert.Equal(Visibility.Visible, panel.TranslatedText.Visibility);
            Assert.True(panel.OriginalText.ActualHeight > 0 && panel.OriginalText.ActualHeight <= 48.5);
        }
        finally
        {
            panel.CloseForGood();
            Drain(panel.Dispatcher, running);
        }
    });

    [Fact]
    public Task A_short_text_after_a_long_one_restores_the_full_original_and_tooltip() => ui.Run(() =>
    {
        var longText = MixedText(100_100);
        const string shortText = "Back to a short selection. 回到短文本。\n第二行。";
        using var messageWindow = new MessageWindow();
        using var hotkeys = new HotkeyRegistry(messageWindow);
        var panel = NewPanel(hotkeys, () => new NeverBackend());
        Task? first = null;
        Task? second = null;
        try
        {
            first = panel.TranslateAsync(longText);
            Assert.Equal(PanelTextPreview.ForOriginal(longText), panel.OriginalText.Text);
            Assert.Equal(PanelTextPreview.ForToolTip(longText), panel.OriginalText.ToolTip?.ToString());
            Assert.Same(longText, panel.CurrentOriginal);

            second = panel.TranslateAsync(shortText);
            Assert.Equal(shortText, panel.OriginalText.Text);
            Assert.Equal(shortText, panel.OriginalText.ToolTip?.ToString());
            Assert.Same(shortText, panel.CurrentOriginal);
            Assert.False(panel.OriginalText.Text.EndsWith('…'));
        }
        finally
        {
            panel.CloseForGood();
            Drain(panel.Dispatcher, first, second);
        }
    });

    [Fact]
    public Task Opening_a_megabyte_original_stays_well_under_the_interactive_budget() => ui.Run(() =>
    {
        var warmup = "Warm up.";
        var big = MixedText(1_000_000);
        using var messageWindow = new MessageWindow();
        using var hotkeys = new HotkeyRegistry(messageWindow);
        var panel = NewPanel(hotkeys, () => new NeverBackend());
        Task? warm = null;
        Task? timed = null;
        try
        {
            // Warm the window, styles and JIT first (first Show alone costs
            // ~0.3 s); the measured segment below is the second open.
            warm = panel.TranslateAsync(warmup);
            Assert.Equal(warmup, panel.OriginalText.Text);

            var watch = Stopwatch.StartNew();
            timed = panel.TranslateAsync(big);
            watch.Stop();
            var elapsed = watch.Elapsed.TotalMilliseconds;

            var shown = panel.OriginalText.Text;
            Assert.True(shown.Length <= 700, $"OriginalText.Text was {shown.Length} chars");
            Assert.EndsWith("…", shown, StringComparison.Ordinal);
            Assert.Contains("共 1,000,000 字", panel.OriginalText.ToolTip?.ToString() ?? string.Empty,
                StringComparison.Ordinal);
            Assert.InRange(panel.OriginalText.ActualHeight, 1, 48.5);
            Assert.Same(big, panel.CurrentOriginal);

            // The pre-fix panel laid out the whole 1 MB original here: 1,152 ms
            // measured on this machine (and 1MB ToolTip hover 3.16 s). After the
            // truncation the sync segment is a few tens of ms; 500 ms leaves a
            // wide margin for a loaded CI runner while still failing on the old
            // full-text layout.
            Assert.True(elapsed < 500, $"TranslateAsync sync segment took {elapsed:F1} ms (budget 500 ms)");
        }
        finally
        {
            panel.CloseForGood();
            Drain(panel.Dispatcher, warm, timed);
        }
    });

    private static void AssertNoLoneSurrogates(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                Assert.True(i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]),
                    $"high surrogate at {i} is not followed by a low surrogate");
                i++;
            }
            else
            {
                Assert.False(char.IsLowSurrogate(text[i]), $"lone low surrogate at {i}");
            }
        }
    }
}
