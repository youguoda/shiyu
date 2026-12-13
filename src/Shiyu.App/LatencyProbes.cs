#if DEBUG
using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

internal sealed partial class TrayModule
{
    // TrayIcon throws if NIM_ADD fails. Take the timestamp on its successful
    // return, before wiring anything else. No file I/O on the measured path.
    internal static DateTime ReadyUtc { get; private set; }
    internal static long ReadyTick { get; private set; }
    partial void NoteTrayReady()
    {
        ReadyUtc = DateTime.UtcNow;
        ReadyTick = Stopwatch.GetTimestamp();
    }
}

public partial class App
{
    // Only capture monotonic ticks during startup. No formatting or I/O
    // until the cold and lightweight phases have both finished.
    private static readonly List<(string Name, long At)> StartupPhases = new(12);
    private static long _openStart, _openEnd;

    private static LibraryOpenResult OpenProbeLibrary()
    {
        _openStart = Stopwatch.GetTimestamp();
        var store = EntryStore.Open(AppPaths.DatabaseFile);
        _openEnd = Stopwatch.GetTimestamp();
        return new(store, AppPaths.DataDirectory, null);
    }

    static partial void NoteStartupPhase(string phase)
        => StartupPhases.Add((phase, Stopwatch.GetTimestamp()));

    internal static void WriteStartupPhases(long firstSummon)
    {
        var log = new StringBuilder("launch");
        var previous = StartupPhases[0].At;
        foreach (var (name, tick) in StartupPhases.Skip(1))
        {
            Add(name, tick);
            if (name == "pipeline") Add("tray", TrayModule.ReadyTick);
        }
        Add("dispatch", firstSummon);
        // The worker is joined before reading these ticks. Its duration is
        // not another term to add to the main thread's launch intervals.
        var begin = Math.Max(_openStart, StartupPhases.Single(p => p.Name == "prepare").At);
        var end = Math.Min(_openEnd, StartupPhases.Single(p => p.Name == "theme").At);
        var overlap = Stopwatch.GetElapsedTime(begin, Math.Max(begin, end)).TotalMilliseconds;
        var duration = Stopwatch.GetElapsedTime(_openStart, _openEnd).TotalMilliseconds;
        log.AppendLine().Append(FormattableString.Invariant($"library|duration={duration:F3}|overlap={overlap:F3}"));
        File.AppendAllText(Path.Combine(DebugOverrides.ProbeDirectory!, "phases.log"), log.AppendLine().ToString());

        void Add(string name, long at)
        {
            log.Append(FormattableString.Invariant($"|{name}={Stopwatch.GetElapsedTime(previous, at).TotalMilliseconds:F3}"));
            previous = at;
        }
    }

    private async void ProbeLatency(string command, Func<StringBuilder, Task> measure)
    {
        if (_shell is not { IsProbe: true, Tray: not null, Clipboard: null } shell
            || !DebugOverrides.FakeBackend || DebugOverrides.ProbeClipboard
            || DebugOverrides.ProbeDirectory is not { } directory) return;
        var log = new StringBuilder();
        try
        {
            using var process = Process.GetCurrentProcess();
            var tray = (TrayModule.ReadyUtc - process.StartTime.ToUniversalTime()).TotalMilliseconds;
            if (tray <= 0 || TrayModule.ReadyTick <= 0 || shell.Store.Count() != 17)
                throw new InvalidOperationException("invalid-start");
            log.AppendLine(FormattableString.Invariant(
                $"start|pid={process.Id}|tray={tray:F3}|rows=17|render={RenderOptions.ProcessRenderMode}|tier={RenderCapability.Tier >> 16}"));
            await measure(log);
            if (shell.Store.Count() != 17) throw new InvalidOperationException("unexpected-history");
        }
        catch (Exception failure)
        {
            // expected: report missing readiness as invalid, never as a short run.
            log.AppendLine($"error|type={failure.GetType().Name}|at={failure.TargetSite?.Name}");
        }
        log.AppendLine("done");
        var path = Path.Combine(directory, command + ".log");
        File.WriteAllText(path + ".part", log.ToString());
        File.Move(path + ".part", path, overwrite: true);
        Shutdown();
    }
}

internal partial class BarWindow
{
    internal static Action<string>? ProbePhase;
    static partial void NoteColdPhase(string phase) => ProbePhase?.Invoke(phase);

    private FirstWindowTiming? _firstTiming;

    protected override void OnSourceInitialized(EventArgs e)
    {
        if (_firstTiming is { } timing) timing.Source = Stopwatch.GetTimestamp();
        base.OnSourceInitialized(e);
        if (_firstTiming is { } attached) attached.Attached = Stopwatch.GetTimestamp();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (_firstTiming is not { } timing) return base.MeasureOverride(constraint);
        var at = Stopwatch.GetTimestamp();
        var size = base.MeasureOverride(constraint);
        timing.Measure += Stopwatch.GetTimestamp() - at;
        timing.Measures++;
        return size;
    }

    protected override Size ArrangeOverride(Size arrangeBounds)
    {
        if (_firstTiming is not { } timing) return base.ArrangeOverride(arrangeBounds);
        var at = Stopwatch.GetTimestamp();
        var size = base.ArrangeOverride(arrangeBounds);
        timing.Arrange += Stopwatch.GetTimestamp() - at;
        timing.Arranges++;
        return size;
    }

    // Diagnostics within the existing wall clock. Do not force a layout pass,
    // subscribe to Rendering, post marker operations or move the idle endpoint.
    internal sealed class FirstWindowTiming : IDisposable
    {
        private readonly BarWindow _bar;
        private long _activated, _inputStart, _inputEnd, _loaded;
        internal long Source, Attached, Measure, Arrange;
        internal int Measures, Arranges;
        private int _layouts;
        private long _renderWork, _loadedWork, _inputWork, _started;
        private DispatcherOperation? _outer;

        internal FirstWindowTiming(BarWindow bar)
        {
            _bar = bar;
            bar._firstTiming = this;
            bar.Activated += Activated;
            bar.SearchBox.PreviewGotKeyboardFocus += InputStart;
            bar.SearchBox.GotKeyboardFocus += InputEnd;
            bar.Loaded += Loaded;
            bar.LayoutUpdated += Layout;
        }

        private void Activated(object? sender, EventArgs e) => _activated = Stopwatch.GetTimestamp();
        private void InputStart(object sender, KeyboardFocusChangedEventArgs e) => _inputStart = Stopwatch.GetTimestamp();
        private void InputEnd(object sender, KeyboardFocusChangedEventArgs e) => _inputEnd = Stopwatch.GetTimestamp();
        private void Loaded(object sender, RoutedEventArgs e) => _loaded = Stopwatch.GetTimestamp();
        private void Layout(object? sender, EventArgs e) => _layouts++;

        internal void WatchQueue()
        {
            _bar.Dispatcher.Hooks.OperationStarted += Started;
            _bar.Dispatcher.Hooks.OperationCompleted += Ended;
        }

        private void Started(object? sender, DispatcherHookEventArgs e)
        {
            if (_outer is not null) return;
            _outer = e.Operation;
            _started = Stopwatch.GetTimestamp();
        }

        private void Ended(object? sender, DispatcherHookEventArgs e)
        {
            if (e.Operation != _outer) return;
            var ticks = Stopwatch.GetTimestamp() - _started;
            switch (_outer.Priority)
            {
                case DispatcherPriority.Render: _renderWork += ticks; break;
                case DispatcherPriority.Loaded: _loadedWork += ticks; break;
                case DispatcherPriority.Input: _inputWork += ticks; break;
            }
            _outer = null;
        }

        internal void Write(StringBuilder log, long start)
        {
            static double Ms(long ticks) => ticks * 1000d / Stopwatch.Frequency;
            log.AppendLine().Append(FormattableString.Invariant(
                $"first-window|source={Ms(Source - start):F3}|attached={Ms(Attached - start):F3}|activated={Ms(_activated - start):F3}"));
            log.Append(FormattableString.Invariant(
                $"|inputStart={Ms(_inputStart - start):F3}|inputEnd={Ms(_inputEnd - start):F3}|loaded={Ms(_loaded - start):F3}"));
            log.Append(FormattableString.Invariant(
                $"|measure={Ms(Measure):F3}|arrange={Ms(Arrange):F3}|renderWork={Ms(_renderWork):F3}|loadedWork={Ms(_loadedWork):F3}|inputWork={Ms(_inputWork):F3}"));
            log.AppendLine().Append($"first-layout|measures={Measures}|arranges={Arranges}|updates={_layouts}");
        }

        public void Dispose()
        {
            _bar.Dispatcher.Hooks.OperationStarted -= Started;
            _bar.Dispatcher.Hooks.OperationCompleted -= Ended;
            _bar.LayoutUpdated -= Layout;
            _bar.Loaded -= Loaded;
            _bar.SearchBox.PreviewGotKeyboardFocus -= InputStart;
            _bar.SearchBox.GotKeyboardFocus -= InputEnd;
            _bar.Activated -= Activated;
            _bar._firstTiming = null;
        }
    }

    internal long ProbeCardGeneration => _cardBackfills.Epoch;
    internal bool ProbeFacetsReady => _groupsById.Count == 2 && _groupChips.Count == 2
        && _tagChoices.Count == 4 && _selectedGroup is null && _selectedTag == AnyTag;

    internal bool ProbeReleased => !IsVisible && _cards.Count == 0 && _pinned.Count == 0 && _selected is null
        && _browser.Loaded.Count == 0 && !_browser.HasMore && _pendingBackfills.Count == 0;

    internal bool ProbeKeptPage => !IsVisible && _browser.Loaded.Count > 0
        && _browser.Loaded.Select(row => row.Id).SequenceEqual(VisibleRows.Select(card => card.Id));
}

internal sealed partial class BarModule
{
    private readonly record struct ColdPoint(long At, TimeSpan Jit, long Bytes)
    {
        public static ColdPoint Now() => new(Stopwatch.GetTimestamp(),
            JitInfo.GetCompilationTime(currentThread: true), GC.GetAllocatedBytesForCurrentThread());
    }

    internal async Task ProbeColdBar(StringBuilder log)
    {
        var shell = _shell!;
        if (_bar is not null || !shell.Settings.LightweightWhenHidden || shell.Settings.BarPinned || shell.Settings.BarEdgeDock)
            throw new InvalidOperationException("not-cold");
        var anchor = BarPlacement.Pointer(new ScreenPoint(80, 80));
        var interrupted = false;
        void Guard(object sender, PreProcessInputEventArgs args)
        {
            if (args.StagingItem.Input is KeyEventArgs { IsDown: true } or MouseButtonEventArgs { ButtonState: MouseButtonState.Pressed })
            {
                args.Cancel();
                interrupted = true;
            }
        }
        InputManager.Current.PreProcessInput += Guard;
        try
        {
            long firstSummon = 0;
            // Two intervals, never mixed: creation of the first WPF window,
            // then showing the SAME instance after a verified lightweight release.
            foreach (var phase in new[] { "first", "released" })
            {
                if (interrupted || (phase == "released" && _bar?.ProbeReleased != true))
                    throw new InvalidOperationException("not-released");
                var phases = new List<(string Label, ColdPoint Point)>(16);
                BarWindow.ProbePhase = label => phases.Add((label, ColdPoint.Now()));
                var before = ColdPoint.Now();
                var start = before.At;
                if (phase == "first") firstSummon = start;
                var bar = EnsureBar()!;
                phases.Add(("construct", ColdPoint.Now()));
                var windowTiming = phase == "first" ? new BarWindow.FirstWindowTiming(bar) : null;
                long rendered = 0;
                void OnRendered(object? sender, EventArgs args)
                {
                    if (rendered == 0) rendered = Stopwatch.GetTimestamp();
                }
                bar.ContentRendered += OnRendered;
                long shown;
                ColdPoint end;
                try
                {
                    bar.ProbeSummonAt(default, anchor);
                    var returned = ColdPoint.Now();
                    shown = returned.At;
                    phases.Add(("hint", returned));
                    windowTiming?.WatchQueue();
                    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                    end = ColdPoint.Now();
                }
                finally
                {
                    windowTiming?.Dispose();
                    bar.ContentRendered -= OnRendered;
                    BarWindow.ProbePhase = null;
                }
                var ready = end.At;
                var page = shell.Store.Recent(100);
                if (interrupted || !bar.ProbeReady(page[0].Id, "", page.First(e => !e.IsPinned).Id))
                    throw new InvalidOperationException("bar-not-ready");
                phases.Add(("ready", end));
                var previous = before;
                var detail = new StringBuilder(phase);
                foreach (var (label, point) in phases)
                {
                    detail.Append(FormattableString.Invariant($"|{label}={Stopwatch.GetElapsedTime(previous.At, point.At).TotalMilliseconds:F3}"));
                    previous = point;
                }
                // WPF's notification is diagnostic only, not a desktop present
                // and not a replacement for the above layout and focus checks.
                var content = rendered == 0 ? -1 : Stopwatch.GetElapsedTime(start, rendered).TotalMilliseconds;
                detail.AppendLine().Append(FormattableString.Invariant(
                    $"{phase}-ui|content={content:F3}|jitMs={(end.Jit - before.Jit).TotalMilliseconds:F3}|bytes={end.Bytes - before.Bytes}"));
                previous = before;
                foreach (var (label, point) in phases)
                {
                    detail.Append(FormattableString.Invariant($"|{label}={(point.Jit - previous.Jit).TotalMilliseconds:F3}/{point.Bytes - previous.Bytes}"));
                    previous = point;
                }
                detail.AppendLine().Append($"{phase}-rows|{bar.ProbeRealization()}");
                windowTiming?.Write(detail, start);
                File.AppendAllText(Path.Combine(DebugOverrides.ProbeDirectory!, "phases.log"), detail.AppendLine().ToString());
                if (phase == "first" && (bar.ProbeCardGeneration != 1 || !bar.ProbeFacetsReady))
                {
                    log.AppendLine($"error|generations={bar.ProbeCardGeneration}|facets={bar.ProbeFacetsReady}");
                    return;
                }
                log.AppendLine(FormattableString.Invariant(
                    $"bar|phase={phase}|fromTray={Stopwatch.GetElapsedTime(TrayModule.ReadyTick, ready).TotalMilliseconds:F3}|show={Stopwatch.GetElapsedTime(start, shown).TotalMilliseconds:F3}|layout={Stopwatch.GetElapsedTime(shown, ready).TotalMilliseconds:F3}|total={Stopwatch.GetElapsedTime(start, ready).TotalMilliseconds:F3}"));
                bar.ProbeHideAfterFocusLost();
                if (phase == "first") await Task.Delay(400);
            }
            App.WriteStartupPhases(firstSummon);
        }
        finally
        {
            BarWindow.ProbePhase = null;
            InputManager.Current.PreProcessInput -= Guard;
        }
    }
}

internal sealed partial class SelectionModule
{
    // The copy and restoration both happen in memory. Preserve the product's
    // actual polling interval; no key, system clipboard or model is involved.
    private sealed class LocalSelection : ICapturePlatform
    {
        private uint _sequence = 10;
        private string _current = "before";
        public string Selected { get; set; } = "";
        public int Restores { get; private set; }
        public uint ClipboardSequenceNumber() => _sequence;
        public string ReadClipboardText() => _current;
        public ClipboardBackup Backup() => new(_current, null, null, [], false, [], false);
        public bool Restore(ClipboardBackup backup, uint? expectedSequence = null)
        {
            if (expectedSequence != _sequence || backup.Text != "before") throw new InvalidOperationException();
            _current = backup.Text;
            _sequence++;
            Restores++;
            return true;
        }
        public void SendCopyKeystroke() { _current = Selected; _sequence++; }
        public bool ModifiersHeld() => false;
        public void Wait(TimeSpan duration) => Thread.Sleep(duration);
        public bool OwnsClipboard() => false;
        public bool WriteClipboardText(string? text, uint? expectedSequence = null) => throw new NotSupportedException();
        public void SendPasteKeystroke() => throw new NotSupportedException();
    }

    internal async Task ProbeCapturePanel(StringBuilder log)
    {
        if (!int.TryParse(DebugOverrides.ProbeItem, out var runs) || runs is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(runs));
        var shell = _shell!;
        var source = new LocalSelection();
        var capture = new SelectionCapture(source);
        var io = new PasteFixture();
        var settings = shell.Settings with { AutoCopyTranslation = false, TranslationLogEnabled = false };
        PanelWindow? panel = null;
        try
        {
            for (int i = 0; i <= runs; ++i)
            {
                source.Selected = $"Please confirm the meeting on Friday, sample {i}.";
                Task? translated = null;
                double captured = -1, shown = -1;
                var clock = Stopwatch.StartNew();
                TranslateSelectionFrom(capture, "fixture", static () => false, (text, _, app) =>
                {
                    captured = clock.Elapsed.TotalMilliseconds;
                    if (text != source.Selected || app != "fixture" || source.ReadClipboardText() != "before"
                        || source.Restores != i + 1 || translated is not null) throw new InvalidOperationException();
                    panel ??= new PanelWindow(shell.Hotkeys!, io, () => new DebugFakeBackend(), settings)
                        { ShowActivated = false, IsHitTestVisible = false };
                    translated = panel.TranslateAsync(text, () =>
                    {
                        if (!panel.ProbePanelVisible(text)) throw new InvalidOperationException();
                        shown = clock.Elapsed.TotalMilliseconds;
                    }, app);
                });
                if (panel is null || translated is null || shown < captured) throw new InvalidOperationException();
                await translated.WaitAsync(TimeSpan.FromSeconds(5));
                if (io.Writes != 0 || io.Pastes != 0 || !panel.ProbeFinishTiming(source.Selected))
                    throw new InvalidOperationException();
                log.AppendLine(FormattableString.Invariant(
                    $"panel|run={i}|capture={captured:F3}|show={shown - captured:F3}|total={shown:F3}|restored=True"));
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            }
        }
        finally { panel?.CloseForGood(); }
    }
}

public partial class PanelWindow
{
    internal bool ProbePanelVisible(string selection)
    {
        _foregroundTick?.Stop();
        return IsVisible && !IsActive && IsArrangeValid && ActualWidth > 0 && ActualHeight > 0
            && OriginalText.IsVisible && OriginalText.Text == selection && !SetupCard.IsVisible;
    }

    internal bool ProbeFinishTiming(string selection)
    {
        var ok = _session?.State == TranslationState.Finished && _session.Text == DebugFakeBackend.Prefix + selection;
        Dismiss();
        return ok && !IsVisible;
    }
}
#endif
