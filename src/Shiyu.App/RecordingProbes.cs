#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

internal static class RecordingProbes
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static async Task Settle() => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

    internal static async void Run(AppShell shell)
    {
        if (!shell.IsProbe || DebugOverrides.ProbeClipboard || DebugOverrides.ProbeDirectory is not { } directory) return;
        var log = new StringBuilder();
        var stage = "start";
        void Check(string name, bool result) => log.AppendLine($"{name}={result}");
        var io = new PasteFixture();
        var clock = new Clock();
        using var display = new RecordingDisplay(clock);
        var pause = display.Pause;
        var automatic = 0;
        display.AutoResumed += () => automatic++;
        using var store = EntryStore.Open(":memory:");
        BarWindow? bar = null;
        LibraryWindow? library = null;
        SettingsWindow? settings = null;
        try
        {
            var before = File.ReadAllBytes(AppPaths.SettingsFile);
            var config = new AppSettings
            {
                BarWidth = 320, BarHeight = 360, BarPinned = true, BarEdgeDock = false,
                PreviewOnHover = false, ShowSourceIcons = false,
            };
            settings = new SettingsWindow(new SettingsStore(config)) { ShowActivated = false, Width = 650, Height = 480 };
            settings.FollowRecording(display);
            settings.Show();
            settings.JumpToItem("record.text");
            bar = new BarWindow(store, shell.Icons, io, new SelectionCapture(io), config, shell.FileIcons, shell.FileProbe)
                { ShowActivated = false };
            bar.FollowRecording(display);
            bar.Show();
            await Settle();
            var state = settings.ProbeRecordingLabel;
            Check("active", !bar.RecordingNotice.IsVisible && bar.Empty.Description.Contains("复制")
                && state is { IsVisible: true, Text: "记录中" });

            stage = "timed";
            pause.PauseFor(TimeSpan.FromMinutes(15), clock.Now);
            library = new LibraryWindow(store, io, shell.Images, _ => throw new NotSupportedException(), shell.Icons, () => config)
                { ShowActivated = false, Width = 720, Height = 480 };
            library.FollowRecording(display);
            library.Show();
            await Settle();
            var lines = new[] { bar.RecordingNotice, library.RecordingNotice, state };
            bool Visible(TextBlock line, Window window)
            {
                var start = line.TranslatePoint(default, window);
                var end = line.TranslatePoint(new Point(line.ActualWidth, line.ActualHeight), window);
                return line.IsVisible && start.X >= 0 && start.Y >= 0 && end.X <= window.ActualWidth && end.Y <= window.ActualHeight
                    && line.ActualWidth > 0 && line.ActualHeight > 0;
            }
            Check("fit", Visible(lines[0], bar) && Visible(lines[1], library) && Visible(lines[2], settings));
            Check("consistent", lines.All(l => l.Text.Contains("12:15") && l.Text.Contains("暂停"))
                && pause.Describe(clock.Now)!.Contains("12:15"));
            Check("accessible", lines.All(l => AutomationProperties.GetLiveSetting(l) == AutomationLiveSetting.Polite
                && AutomationProperties.GetName(l).Contains("历史") && l.ToolTip is string help && help.Contains("托盘")));
            Check("empty", bar.Empty.Description.Contains("恢复") && library.ProbePausedEmpty
                && !bar.EmptyClear.IsVisible && !bar.Empty.Description.Contains("它们会出现在这里"));
            library.ShowTranslationLogPage();
            await Settle();
            // The empty overlay is drawn above the still-mounted list.
            Check("log", !library.RecordingNotice.IsVisible && !library.HistoryContent.IsVisible
                && library.LogEmpty.IsVisible && library.LogList.Items.Count == 0 && bar.RecordingNotice.IsVisible);
            library.HistoryTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            stage = "deadline";
            clock.Now = clock.Now.AddMinutes(-5);
            display.OnMessage(new WindowMessage(0x001E, IntPtr.Zero, IntPtr.Zero));
            Check("early", automatic == 0 && pause.Status(clock.Now)?.Remaining == TimeSpan.FromMinutes(20));
            clock.Now = clock.Now.AddHours(4);
            display.OnMessage(new WindowMessage(0x0218, new IntPtr(18), IntPtr.Zero));
            display.OnMessage(new WindowMessage(0x0218, new IntPtr(7), IntPtr.Zero));
            await Settle();
            Check("wake", automatic == 1 && !bar.RecordingNotice.IsVisible && !library.RecordingNotice.IsVisible
                && state.Text == "记录中" && bar.Empty.Description.Contains("复制") && !library.ProbePausedEmpty);

            stage = "history";
            var item = store.Append("周五的会议安排", "fixture", clock.Now);
            await Settle();
            pause.PauseUntilResumed();
            display.OnMessage(new WindowMessage(0x0218, new IntPtr(18), IntPtr.Zero));
            var barRows = bar.ProbeSearchOrder("会议");
            var libraryRows = library.ProbeSearchOrder("会议");
            await Settle();
            Check("search", barRows.SequenceEqual([item.Id]) && libraryRows.SequenceEqual([item.Id])
                && bar.RecordingNotice.Text.Contains("历史可用") && automatic == 1);
            Check("manual", lines.All(l => l.IsVisible && l.Text.Contains("手动恢复")));
            library.EntryList.SelectedIndex = 0;
            await Settle();
            var selected = library.EntryList.SelectedItem;
            await Task.Run(pause.Resume);
            await Settle();
            Check("resume", state.Text == "记录中" && !bar.RecordingNotice.IsVisible && !library.RecordingNotice.IsVisible
                && selected is not null && ReferenceEquals(selected, library.EntryList.SelectedItem)
                && bar.SearchBox.Text == "会议" && library.SearchBox.Text == "会议" && automatic == 1);
            bar.ProbeSearchOrder("无匹配");
            library.ProbeSearchOrder("无匹配");
            pause.PauseFor(TimeSpan.FromMinutes(15), clock.Now);
            await Settle();
            Check("filter", bar.EmptyClear.IsVisible && bar.Empty.Title.Contains("无匹配") && library.ProbePausedFilter
                && library.RecordingNotice.IsVisible);
            bar.ProbeSearchOrder("会议");
            await Settle();
            App.RenderToPng(bar.Shell, Path.Combine(directory, "recording.png"));

            stage = "timer";
            pause.PauseFor(TimeSpan.FromMilliseconds(60), clock.Now);
            clock.Now = clock.Now.AddSeconds(1);
            for (var i = 0; i < 100 && automatic == 1; i++) await Task.Delay(20);
            Check("timer", automatic == 2 && !pause.IsPaused(clock.Now) && !bar.RecordingNotice.IsVisible);
            settings.Close();
            library.Close();
            bar.Close();
            pause.PauseUntilResumed();
            Check("closed", state.Text == "记录中" && bar.RecordingNotice.Visibility == Visibility.Collapsed
                && library.RecordingNotice.Visibility == Visibility.Collapsed);
            stage = "badge";
            shell.ShowBadge!.Invoke("fixture", null, "fixture");
            var badge = Application.Current.Windows.OfType<BadgeWindow>().Single(w => w.IsVisible);
            var dismissed = 0;
            badge.Dismissed += () => dismissed++;
            shell.RecordingPause.PauseUntilResumed();
            await Settle();
            Check("badgeDismiss", !badge.IsVisible && dismissed == 1);
            shell.ShowBadge.Invoke("late fixture", null, "fixture");
            Check("badgeLate", !badge.IsVisible && dismissed == 1);
            shell.RecordingPause.Resume();
            shell.ShowBadge.Invoke("after resume", null, "fixture");
            Check("badgeAgain", badge.IsVisible);
            shell.RecordingPause.PauseUntilResumed();
            shell.RecordingPause.Resume();
            Check("untouched", before.SequenceEqual(File.ReadAllBytes(AppPaths.SettingsFile)) && io.Writes == 0 && io.Pastes == 0
                && store.Count() == 1 && store.CountTranslationLog() == 0);
            stage = "barRefresh";
            await BarWindow.ProbeStoreRefresh(shell, Check);
        }
        catch (Exception failure)
        {
            // expected: do not write clipboard contents, settings or paths to the probe log.
            log.AppendLine($"error={stage}:{failure.GetType().Name}:{failure.TargetSite?.Name}");
        }
        finally
        {
            if (settings?.IsVisible == true) settings.Close();
            if (library?.IsVisible == true) library.Close();
            if (bar?.IsVisible == true) bar.Close();
            log.AppendLine("done");
            File.WriteAllText(Path.Combine(directory, "recording.log"), log.ToString());
        }
    }
}

internal sealed partial class ActionTray
{
    internal bool ProbeHasCard => _card is not null || _buttons?.Children.Count > 0;
}

internal sealed partial class BarCardContainer
{
    internal bool ProbeSubscribed => _subscribed is not null;
}

internal partial class BarWindow
{
    internal static async Task ProbeStoreRefresh(AppShell shell, Action<string, bool> check)
    {
        using var store = EntryStore.Open(":memory:");
        var io = new PasteFixture();
        var data = new AppSettings { LightweightWhenHidden = true, BarPinned = true, PreviewOnHover = false };
        var bar = new BarWindow(store, shell.Icons, io, new SelectionCapture(io), data,
            shell.FileIcons, shell.FileProbe) { ShowActivated = false, IsHitTestVisible = false, Topmost = false };
        var now = DateTimeOffset.UtcNow;
        var next = 0;
        // Let the real worker finish its write before the dispatcher processes
        // its notification. The store raises Changed outside the SQLite gate.
        void Queue(int count) => Task.Run(() =>
        {
            if (bar.Dispatcher.CheckAccess()) throw new InvalidOperationException("expected-worker");
            for (var i = 0; i < count; i++)
                store.Append($"fixture {++next}", "probe", now.AddMilliseconds(next));
        }).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        void ShowPage()
        {
            bar.LoadForShow();
            bar.Show();
        }
        try
        {
            ShowPage();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var generation = bar.ProbeCardGeneration;
            Queue(12);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            check("batch", bar.ProbeCardGeneration == generation + 1 && bar._cards.Count == 12
                && bar._cards[0].Text == "fixture 12");

            var previous = bar._cards[0];
            var row = (BarCardContainer)bar.Cards.ItemContainerGenerator.ContainerFromIndex(0);
            var body = Tree.FindDescendant<EntryBodyText>(row);
            var tray = Tree.FindDescendant<ActionTray>(row)!;
            tray.Open();
            var oldAction = Tree.FindDescendant<StackPanel>(tray)!.Children.OfType<Button>()
                .First(button => button.ToolTip?.ToString()?.StartsWith("收藏") == true);
            bar.SelfWrite(() => Queue(1));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            check("concurrent", bar._cards[0].Text == "fixture 13");
            var refreshed = bar.Cards.ItemContainerGenerator.ContainerFromIndex(1) as BarCardContainer;
            check("retainedRow", refreshed is not null && row == refreshed && body is not null
                && Tree.FindDescendant<EntryBodyText>(refreshed) == body && body.Text == "fixture 12"
                && refreshed.DataContext == bar._cards[1] && refreshed.ProbeSubscribed
                && bar._cards[1].Id == previous.Id && bar._cards[1].RowKeyText == "2");
            oldAction.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check("retiredAction", oldAction.Parent is null && store.Get(previous.Id)?.Favorite == false
                && store.Get(bar._cards[0].Id)?.Favorite == false && bar._selected == bar._cards[0]);
            var containers = bar.RealizedContainers().ToArray();
            var trays = containers.Select(row => Tree.FindDescendant<ActionTray>(row)!).ToArray();
            var bound = containers.Length > 0 && containers.All(row => row.ProbeSubscribed)
                && trays.All(tray => tray is { ProbeHasCard: true });
            if (bound) trays[0].Open();
            Queue(1);
            bar.ProbeHideAfterFocusLost();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            check("released", bar.ProbeReleased);
            check("unbound", bound && containers.All(row => !row.ProbeSubscribed)
                && trays.All(tray => !tray.ProbeHasCard && !tray.IsHitTestVisible));
            generation = bar.ProbeCardGeneration;
            bar.ApplySettings(data with { BarTextLines = data.BarTextLines + 1 });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            check("hiddenLayout", bar.ProbeReleased && bar.ProbeCardGeneration == generation);
            // A queued filter or a menu/dialog finishing after dismissal
            // must not undo the release by asking for the old list again.
            bar.SearchBox.Text = "fixture";
            bar.ApplyFilter();
            bar.ReloadData();
            check("lateReload", bar.ProbeReleased && bar.ProbeCardGeneration == generation);
            bar.SearchBox.Clear();

            ShowPage();
            check("reopenLayout", bar._cards.Count == 14 && bar._cards[0].Text == "fixture 14"
                && bar._cards.All(row => row.TextLines == data.BarTextLines + 1));
            Queue(1);
            bar.ProbeHideAfterFocusLost();
            ShowPage();
            generation = bar.ProbeCardGeneration;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            check("fresh", bar.ProbeCardGeneration == generation && bar._cards[0].Text == "fixture 15");

            // Exercise the bounded first page as well as the growing one.
            // A fresh head must evict just the tail, not the pinned row.
            var pin = bar._cards[2].Id;
            store.SetPinned(pin, true);
            Queue(85);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var pinned = bar.PinnedList.ItemContainerGenerator.ContainerFromIndex(0);
            var displaced = bar._cards[^1].Id;
            var oldTop = bar._cards[0].Id;
            bar.SelfWrite(() => store.SetFavorite(oldTop, true));
            Queue(1);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            check("fullPage", pinned is BarCardContainer && bar.PinnedList.ItemContainerGenerator.ContainerFromIndex(0) == pinned
                && bar._pinned.Count == 1 && bar._pinned[0].Id == pin && bar._cards.Count == 99
                && bar._cards[0].Text == "fixture 101" && bar._cards[1].Id == oldTop && bar._cards[1].Favorite
                && bar._cards[1].RowKeyText == "3" && !bar._cards.Any(c => c.Id == displaced)
                && bar.VisibleRows.Select(c => c.Id).SequenceEqual(store.Recent(100).Select(e => e.Id)));
            Tree.FindDescendant<ScrollViewer>(bar.Cards)?.ScrollToEnd();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            check("nextPage", bar.VisibleRows.Count() == 101 && bar._cards[^1].Id == displaced
                && bar.VisibleRows.Select(c => c.Id).SequenceEqual(store.Recent(101).Select(e => e.Id)));
            Queue(1);
            bar.Close();
            generation = bar.ProbeCardGeneration;
            Queue(1);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            check("detached", bar.ProbeCardGeneration == generation && store.Count() == 103
                && io.Writes == 0 && io.Pastes == 0);
        }
        finally { if (bar.IsVisible) bar.Close(); }
    }
}

public partial class SettingsWindow
{
    internal TextBlock ProbeRecordingLabel => _recordingNotice ?? throw new InvalidOperationException();
}

public partial class LibraryWindow
{
    internal bool ProbePausedEmpty => _listEmpty is { IsVisible: true } empty && empty.Description.Contains("恢复");
    internal bool ProbePausedFilter => _listEmpty is { IsVisible: true, Content: Button { IsVisible: true } } empty
        && empty.Title.Contains("无匹配");
}
#endif
