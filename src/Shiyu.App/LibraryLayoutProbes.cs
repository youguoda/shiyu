#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

public partial class LibraryWindow
{
    // 旧版报告的 ExtendViewport 异常由全局 UI 兜底吞掉，不能仅以进程存活判定通过。
    internal static async void ProbeHistoryLayout(AppShell shell)
    {
        const string prefix = "layoutfixture";
        const int total = 240;
        const int cycles = 12;
        var log = new StringBuilder();
        var store = shell.Store;
        LibraryWindow? window = null;
        var phase = "seed";
        var errors = 0;
        var dispatcher = Application.Current.Dispatcher;
        void Note(Exception ex)
        {
            errors++;
            log.AppendLine($"error={phase}:{ex.GetType().Name}:{ex.TargetSite?.Name}");
        }
        void Observe(object sender, DispatcherUnhandledExceptionFilterEventArgs e) => Note(e.Exception);
        dispatcher.UnhandledExceptionFilter += Observe;
        try
        {
            var image = store.Get(store.Recent(50).First(item => item.Kind == EntryKind.Image).Id)!;
            var groupId = store.CreateGroup("layout test");
            var today = DateTimeOffset.Now.Date.AddHours(12);
            static string ImageWords(string label) => $"recognized-{label[^3..]}";
            for (var index = 0; index < total; index++)
            {
                var name = $"{prefix} item {index:D3}";
                var at = new DateTimeOffset(today.AddDays(-(index % 10)).AddSeconds(-index));
                var entry = index % 7 == 0
                    ? store.AppendImage(name, image.ThumbnailPng!, image.OriginalPath!, "fixture", at, image.ImageWidth, image.ImageHeight)
                    : store.Append(name, "fixture", at);
                if (entry.Kind == EntryKind.Image) store.SetOcrText(entry.Id, ImageWords(name));
                if (index % 19 == 0) store.SetPinned(entry.Id, true);
                if (index % 3 == 0) store.SetEntryGroup(entry.Id, groupId);
            }

            phase = "open";
            window = new LibraryWindow(store, null!, shell.Images, _ => throw new NotSupportedException(), shell.Icons);
            window.Show();
            window.SearchBox.Text = prefix;
            window.ApplyFilter();
            async Task Layout()
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
            }
            await Layout();
            var list = window.EntryList;
            var scroller = Tree.FindDescendant<ScrollViewer>(list) ?? throw new InvalidOperationException();
            var initial = window._items.Count;
            phase = "page";
            for (var step = 0; step < 6 && window._items.Count < total; step++)
            {
                scroller.ScrollToEnd();
                await Layout();
            }
            var loaded = window._items.Count;
            var buckets = window._items.Select(item => item.GroupKey).Distinct().Count();
            var paged = initial < total && scroller.VerticalOffset > 0 && loaded == total
                && window._items.Select(item => item.Id).Distinct().Count() == total;
            log.AppendLine($"pages={paged}");
            log.AppendLine($"initial={initial}|loaded={loaded}|buckets={buckets}|scroller={list.Scroller == scroller}");
            scroller.ScrollToEnd();
            await Layout();
            var pinnedHeader = window.StickyHeader.IsVisible && window.StickyTitle.Text == HistoryGroups.Earlier;
            scroller.ScrollToTop();
            await Layout();
            log.AppendLine($"sticky={pinnedHeader && !window.StickyHeader.IsVisible}");
            var mixed = window._items.Any(item => item.Thumbnail is not null) && window._items.Any(item => item.Kind == EntryKind.Text);
            log.AppendLine($"groups={buckets == 5 && mixed && VirtualizingPanel.GetIsVirtualizingWhenGrouping(list)}");

            var restored = 0;
            var resized = 0;
            var refreshed = 0;
            var searchable = 0;
            for (var i = 0; i < cycles; i++)
            {
                phase = $"filter-{i}";
                scroller.ScrollToEnd();
                window.Width = i % 2 == 0 ? 760 : 1100;
                window.Height = i % 2 == 0 ? 480 : 700;
                window._groupFilter = store.Groups().Single(group => group.Id == groupId);
                window.UpdateToken("group", true);
                await Layout();
                if (window._items.Count == total / 3 && window.DetailPane.IsVisible == (i % 2 != 0)
                    && scroller.ViewportHeight > 0) resized++;

                phase = $"select-{i}";
                scroller.ScrollToEnd();
                await Layout();
                // 跨四个日期分段交替选图文两种高度，选中后触发一次外部重建。
                var chosen = window._items.Where(item => !item.IsPinned)
                    .GroupBy(item => item.GroupKey)
                    .Select((group, index) => group.Last(item => item.Kind ==
                        ((index + i) % 2 == 0 ? EntryKind.Image : EntryKind.Text)))
                    .ToArray();
                list.SelectedItems.Clear();
                foreach (var row in chosen) list.SelectedItems.Add(row);
                phase = $"refresh-{i}";
                store.RenameGroup(groupId, $"layout {i}");
                await Layout();
                if (chosen.Length == 4 && chosen.Count(item => item.Thumbnail is not null) == 2
                    && window.SelectedItems().Select(item => item.Id).ToHashSet().SetEquals(chosen.Select(item => item.Id))
                    && window._groupFilter?.Name == $"layout {i}") refreshed++;
                phase = $"delete-{i}";
                var before = store.Count();
                window.DeleteSelection();
                await Layout();
                var removed = chosen.Length == 4 && store.Count() == before - 4 && window._items.Count == total / 3 - 4;
                phase = $"undo-{i}";
                window.UndoDelete();
                await Layout();
                if (removed && store.Count() == before && window._items.Count == total / 3
                    && chosen.All(row => window._items.Any(item => item.Text == row.Text && item.GroupKey == row.GroupKey
                        && item.Kind == row.Kind && (item.Thumbnail is null) == (row.Thumbnail is null)))) restored++;
                foreach (var row in chosen.Where(row => row.Kind == EntryKind.Image))
                {
                    var hits = store.Find(new HistoryFilter { Query = ImageWords(row.Text) }, 2);
                    if (hits.Count == 1 && hits[0].Id != row.Id && hits[0].Text == row.Text) searchable++;
                }

                phase = $"reset-{i}";
                window.ResetToken("group");
                window.SearchBox.Text = "nohitslayoutfixture";
                window.ApplyFilter();
                await Layout();
                if (window._items.Count != 0) throw new InvalidOperationException();
                window.SearchBox.Text = prefix;
                window.ApplyFilter();
                await Layout();
            }
            log.AppendLine($"resize={resized == cycles}");
            log.AppendLine($"selection={refreshed == cycles}");
            log.AppendLine($"undo={restored == cycles}");
            log.AppendLine($"ocr={searchable == 2 * cycles}");
            log.AppendLine($"rounds={cycles}|reflow={resized}|refresh={refreshed}|restored={restored}|found={searchable}");

            phase = "worker";
            window._groupFilter = store.Groups().Single(group => group.Id == groupId);
            window.UpdateToken("group", true);
            await Layout();
            list.SelectedItems.Clear();
            var selectedIds = window._items.Take(3).Reverse().Select(item => item.Id).ToArray();
            foreach (var id in selectedIds) list.SelectedItems.Add(window._items.Single(item => item.Id == id));
            int resets = 0;
            window._items.CollectionChanged += (_, e) =>
            {
                if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++;
            };
            void Rename(string label, int count) => Task.Run(() =>
            {
                if (window.Dispatcher.CheckAccess()) throw new InvalidOperationException("expected-worker");
                for (var i = 1; i <= count; i++) store.RenameGroup(groupId, $"{label}-{i}");
            }).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Rename("batch", 8);
            await Layout();
            log.AppendLine($"oneBatch={resets == 1 && window._groupFilter?.Name == "batch-8"}");
            var effectiveOrder = window._selectionOrder.Arrange([.. window.SelectedItems().Select(row => row.Id)]);
            log.AppendLine($"keepOrder={effectiveOrder.SequenceEqual(selectedIds)}");
            window.SelfWrite(() => Rename("parallel", 1));
            await Layout();
            log.AppendLine($"otherWriter={window._groupFilter?.Name == "parallel-1"}");
            Rename("late", 1);
            window.Close();
            var atClose = resets;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            log.AppendLine($"closed={resets == atClose}");
        }
        catch (Exception failure)
        {
            // expected: 复现异常是探针的失败结果，只记录阶段和类型。
            Note(failure);
        }
        finally
        {
            dispatcher.UnhandledExceptionFilter -= Observe;
            if (window?.IsVisible == true) window.Close();
            log.AppendLine($"clean={errors == 0}");
            File.WriteAllText(Path.Combine(DebugOverrides.ProbeDirectory!, "library-layout.log"), log.ToString());
        }
    }
}
#endif
