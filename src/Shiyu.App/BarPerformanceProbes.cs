#if DEBUG
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

internal partial class BarWindow
{
    private Action? _filterStarting;

    internal void ProbeSummonAt(ForegroundWindow target, ScreenRect anchor) => SummonAt(target, anchor);
    internal void ProbeHideAfterFocusLost() => HideAfterFocusLost();

    internal string ProbeRealization()
    {
        var scroller = Tree.FindDescendant<ScrollViewer>(Cards);
        var realized = Enumerable.Range(0, Cards.Items.Count)
            .Count(i => Cards.ItemContainerGenerator.ContainerFromIndex(i) is not null);
        return $"loaded={_browser.Loaded.Count}|realized={realized}|pinned={_pinned.Count}|contentScroll={scroller?.CanContentScroll}|viewport={scroller?.ViewportHeight:F0}";
    }

    // A recycled neighbour can be realized and IsVisible while completely
    // outside the viewport. Such a row is not a usable shortcut target.
    private bool VisibleIn(BarCardsList list, BarCard? card)
    {
        if (card is null || list.ItemContainerGenerator.ContainerFromItem(card) is not BarCardContainer row
            || !row.IsVisible || !row.IsArrangeValid || row.ActualHeight <= 0 || row.ActualWidth <= 0
            || row.DataContext != card || Tree.FindDescendant<ScrollViewer>(list) is not { ActualHeight: > 0 } scroll)
            return false;
        var top = row.TranslatePoint(default, scroll).Y;
        var screen = row.TranslatePoint(default, this).Y;
        return top < scroll.ActualHeight - 1 && top + row.ActualHeight > 1
            && screen < ActualHeight && screen + row.ActualHeight > 0;
    }

    internal bool ProbeReady(long expected, string query, long? firstUnpinned = null)
    {
        bool HasRow(BarCardsList list, long id)
            => list.ItemContainerGenerator.ContainerFromIndex(0) is BarCardContainer { DataContext: BarCard card }
                && card.Id == id && VisibleIn(list, card);
        var first = VisibleRows.FirstOrDefault();
        var host = _pinned.Count > 0 ? PinnedList : Cards;
        return IsVisible && IsActive && !_edgeCollapsed && SearchBox.IsKeyboardFocused
            && SearchBox.Text == query && _browser.Query == query && !_searchDebounce.IsEnabled
            && first?.Id == expected && _selected == first && HasRow(host, expected)
            && (firstUnpinned is null || HasRow(Cards, firstUnpinned.Value));
    }

    internal async Task ProbeSearchLatency(string query, long expected, StringBuilder log)
    {
        // The normal TextChanged / DispatcherTimer path must fire. The handler
        // added here runs after ApplyFilter, not instead of it.
        var watch = new Stopwatch();
        var applied = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        double debounce = -1;
        void OnApplied(object? sender, EventArgs args) => applied.TrySetResult(watch.Elapsed.TotalMilliseconds);
        _filterStarting = () => debounce = watch.Elapsed.TotalMilliseconds;
        _searchDebounce.Tick += OnApplied;
        try
        {
            watch.Start();
            SearchBox.Text = query;
            var bound = await applied.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            if (debounce < 0 || bound < debounce || !ProbeReady(expected, query))
                throw new InvalidOperationException("search-not-ready");
            var total = watch.Elapsed.TotalMilliseconds;
            log.AppendLine(FormattableString.Invariant(
                $"input|wait={debounce:F2}|apply={bound - debounce:F2}|layout={total - bound:F2}|total={total:F2}"));
        }
        finally
        {
            _filterStarting = null;
            _searchDebounce.Tick -= OnApplied;
        }
    }
}

internal sealed partial class BarModule
{
    // Both performance commands start from a freshly isolated seed. Only the
    // synthetic suffix is old enough to sweep; two expired controls must survive.
    internal static int ProbeSeedHistory(EntryStore store, int target)
    {
        var fill = target - store.Count() - 2;
        if (fill < 500) throw new InvalidOperationException("invalid-seed-size");
        var now = DateTimeOffset.UtcNow;
        var pinned = store.Append("perf-keep-pin", "fixture", now.AddDays(-60));
        var favorite = store.Append("perf-keep-star", "fixture", now.AddDays(-60));
        store.SetPinned(pinned.Id, true);
        store.SetFavorite(favorite.Id, true);
        store.AppendMany(Enumerable.Range(0, fill).Select(i => new NewEntry(
            $"bigdata-{i:D5} " + new string('占', 20 + i % 60), "probe",
            now.AddDays(-(i % 45)).AddHours(-12).AddMilliseconds(-i))));
        if (store.Count() != target) throw new InvalidOperationException("incomplete-seed");
        return Enumerable.Range(0, fill).Count(i => i % 45 >= 7);
    }

    internal async void ProbeSummonTiming()
    {
        var log = new StringBuilder();
        try
        {
            var store = _shell!.Store;
            var runs = int.TryParse(DebugOverrides.ProbeItem, out var requested) ? requested : 100;
            if (runs is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(runs));
            await Task.Run(() => ProbeSeedHistory(store, 20_000));
            log.AppendLine($"seed|rows={store.Count()}|runs={runs}|render={RenderOptions.ProcessRenderMode}|tier={RenderCapability.Tier >> 16}");
            await ProbeSummons(log, runs, compareModes: true);
        }
        catch (Exception failure)
        {
            // expected: a lost foreground or missing frame is not a latency sample.
            log.AppendLine($"error|type={failure.GetType().Name}");
        }
        log.AppendLine("done");
        File.WriteAllText(Path.Combine(DebugOverrides.ProbeDirectory!, "summon-timing.log"), log.ToString());
    }

    internal async Task ProbeSummons(StringBuilder log, int runs, bool compareModes)
    {
        var shell = _shell!;
        var firstPage = shell.Store.Recent(100);
        var expected = firstPage.First().Id;
        var newest = firstPage.First(e => !e.IsPinned).Id;
        var receiver = new Window
        {
            Title = "拾语 · 仅测呼出（切出即停止）",
            ShowInTaskbar = false, Width = 300, Height = 86,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = 48, Top = 48,
            Content = new TextBox { IsReadOnly = true, Text = "合成历史 · 不读写剪贴板" },
        };
        var interrupted = false;
        void StopOnInput(object sender, PreProcessInputEventArgs args)
        {
            if (args.StagingItem.Input is KeyEventArgs { IsDown: true } or MouseButtonEventArgs { ButtonState: MouseButtonState.Pressed })
            {
                interrupted = true;
                args.Cancel();
            }
        }

        InputManager.Current.PreProcessInput += StopOnInput;
        try
        {
            receiver.Show();
            var target = new ForegroundWindow(new WindowInteropHelper(receiver).Handle);
            receiver.Activate();
            ((TextBox)receiver.Content).Focus();
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            var local = DebugOverrides.ProbeText == "local-focus";
            log.AppendLine($"focus={(local ? "wpf" : "desktop")}");
            bool AtReceiver() => local ? receiver.IsVisible : receiver.IsActive && target.IsForeground;
            void Require(bool ready, string stage)
            {
                if (!interrupted && ready) return;
                log.AppendLine($"aborted|stage={stage}|input={interrupted}|receiver={target.IsForeground}|active={receiver.IsActive}|bar={_bar?.IsVisible}|owned={ForegroundWindow.Current().BelongsToThisProcess}");
                throw new InvalidOperationException(stage);
            }

            foreach (var light in compareModes ? new[] { true, false } : new[] { true })
            {
                Require(shell.TryUpdateSettings(s => s with
                {
                    LightweightWhenHidden = light, BarPinned = false, BarEdgeDock = false, PreviewOnHover = false,
                }), "settings");
                var mode = light ? "lightweight" : "steady";
                var samples = new List<double>();
                for (var run = compareModes ? 0 : 1; run <= runs; run++)
                {
                    Require(AtReceiver() && _bar?.IsVisible != true, "receiver");
                    var watch = Stopwatch.StartNew();
                    if (local)
                    {
                        // No OS foreground or caret lookup in local mode. This
                        // is a WPF timing, not desktop hotkey acceptance.
                        Require(WindowRects.TryGet(target.Handle, out var bounds), "anchor");
                        EnsureBar()!.ProbeSummonAt(target, bounds);
                    }
                    else ShowQuickPaste();
                    var shown = watch.Elapsed.TotalMilliseconds;
                    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                    var bar = _bar!;
                    Require(bar.ReturnTarget == target && bar.ProbeReady(expected, "", newest), "bar");
                    var total = watch.Elapsed.TotalMilliseconds;
                    if (run <= 1) log.AppendLine($"rows|mode={mode}|run={run}|{bar.ProbeRealization()}");
                    if (run > 0)
                    {
                        samples.Add(total);
                        log.AppendLine(FormattableString.Invariant(
                            $"summon|run={run}|ms={total:F3}|mode={mode}|show={shown:F3}|layout={total - shown:F3}"));
                    }
                    if (compareModes && run == runs)
                    {
                        await MeasureQueries(bar, shell.Store, log);
                    }

                    // Let the normal focus-loss path hide the bar. Dismiss()
                    // would try to reclaim a foreground the user may have taken.
                    Require(bar.IsActive && (local || ForegroundWindow.Current().BelongsToThisProcess), "return");
                    if (local) bar.ProbeHideAfterFocusLost();
                    else receiver.Activate();
                    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                    Require(AtReceiver() && !bar.IsVisible, "hidden");
                    await Task.Delay(400);
                    Require(light ? bar.ProbeReleased : bar.ProbeKeptPage, "release-mode");
                    if (run is 0 || run == runs || run % 25 == 0)
                    {
                        using var process = Process.GetCurrentProcess();
                        log.AppendLine($"hidden|mode={mode}|run={run}|working={process.WorkingSet64}|private={process.PrivateMemorySize64}|handles={process.HandleCount}");
                    }
                }
                samples.Sort();
                double At(double p) => samples[(int)Math.Ceiling(samples.Count * p) - 1];
                log.AppendLine(FormattableString.Invariant(
                    $"{mode}|runs={runs}|p50={At(.5):F2}|p95={At(.95):F2}|max={samples[^1]:F2}|within={At(.95) <= 150}"));
            }
        }
        finally
        {
            InputManager.Current.PreProcessInput -= StopOnInput;
            receiver.Close();
        }
    }

    private static async Task MeasureQueries(BarWindow bar, EntryStore store, StringBuilder log)
    {
        string[] terms = ["bigdata-00042", "占", "probe 00123", "bigdata-1"];
        foreach (var term in terms)
        {
            var filter = new HistoryFilter { Query = term };
            var watch = Stopwatch.StartNew();
            var page = store.Find(filter, 100);
            var count = store.CountMatching(filter);
            var queryMs = watch.Elapsed.TotalMilliseconds;
            if (page.Count == 0 || page.Count != Math.Min(100, count)) throw new InvalidOperationException("query-count");
            // Independent replay, not subtracted from the UI's measured apply time.
            log.AppendLine(FormattableString.Invariant($"query|hits={count}|ms={queryMs:F2}"));
            await bar.ProbeSearchLatency(term, page[0].Id, log);
        }
    }
}
#endif
