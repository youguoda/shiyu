using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using Shiyu.Core;
using static Shiyu.App.Tests.StaHost;

namespace Shiyu.App.Tests;

// The history list scans only realized rows for the sticky header (10WH):
// grouped virtualization keeps a screenful of ListBoxItems in the tree, and
// the old full-Items ContainerFromItem pass cost a linear scan per scroll or
// selection change once thousands of rows were loaded.
[Collection(nameof(StaHost))]
public sealed class LibraryListTests(StaHost ui)
{
    private sealed class Host
    {
        public required LibraryList List { get; init; }
        public required ScrollViewer Scroller { get; init; }
        public required ObservableCollection<EntryItem> Items { get; init; }
        public required Grid Root { get; init; }
    }

    private Task WithList(Action<Host> body) => ui.Run(() =>
    {
        var items = new ObservableCollection<EntryItem>();
        var now = DateTimeOffset.Now;
        // Five date buckets, including pinned rows, so the list has real group headers.
        for (var i = 0; i < 240; i++)
        {
            var at = i < 4 ? now.AddMinutes(-i)
                : i < 40 ? now.AddDays(-1).AddMinutes(-i)
                : i < 100 ? now.AddDays(-3).AddMinutes(-i)
                : now.AddDays(-20).AddMinutes(-i);
            var entry = new Entry(i + 1, $"entry {i}", "fixture", at) { IsPinned = i < 4 };
            items.Add(EntryItem.From(entry, null, _ => null, false, null));
        }

        var list = new LibraryList
        {
            Style = (Style)Application.Current.Resources["BareList"],
            SelectionMode = SelectionMode.Extended,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);

        // Same grouping shape the window installs in SetupList.
        var view = (ListCollectionView)CollectionViewSource.GetDefaultView(items);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(EntryItem.GroupKey)));
        view.CustomSort = EntryRowOrder.Instance;
        var template = new DataTemplate();
        template.VisualTree = new FrameworkElementFactory(typeof(GroupHeaderView));
        list.GroupStyle.Add(new GroupStyle { HeaderTemplate = template });
        list.ItemsSource = items;

        var root = new Grid { Width = 600, Height = 320 };
        root.Children.Add(list);
        root.Measure(new Size(600, 320));
        root.Arrange(new Rect(0, 0, 600, 320));
        root.UpdateLayout();

        var host = new Host { List = list, Scroller = list.Scroller ?? throw new InvalidOperationException(), Items = items, Root = root };
        try
        {
            body(host);
        }
        finally
        {
            root.Children.Clear();
        }
    });

    [Fact]
    public Task Realized_rows_skip_group_headers_and_keep_list_order() => WithList(host =>
    {
        Assert.NotNull(host.List.Scroller);
        Assert.NotEmpty(Visuals<GroupItem>(host.List));
        var realized = host.List.RealizedRows().ToList();
        Assert.NotEmpty(realized);
        Assert.True(realized.Count < host.Items.Count);
        Assert.All(realized, row => Assert.IsType<EntryItem>(row.DataContext));
        var order = host.Items.Select((item, index) => (item, index)).ToDictionary(pair => pair.item, pair => pair.index);
        var indexes = realized.Select(row => order[(EntryItem)row.DataContext]).ToList();
        Assert.Equal(indexes.OrderBy(index => index), indexes);
        // Group headers are GroupItems, not ListBoxItems: no duplicate or placeholder row sneaks in.
        Assert.Equal(realized.Count, realized.Select(row => row.DataContext).Distinct().Count());
    });

    [Fact]
    public Task GroupAtViewportTop_matches_the_full_items_scan_across_scroll_offsets() => WithList(host =>
    {
        Assert.True(host.Scroller.ScrollableHeight > 0);
        for (var step = 0; step <= 12; step++)
        {
            host.Scroller.ScrollToVerticalOffset(host.Scroller.ScrollableHeight * step / 12.0);
            host.Root.UpdateLayout();
            foreach (var sticky in new[] { 0.0, 24.0, 28.0, 60.0 })
            {
                Assert.Equal(ReferenceScan(host.List, host.Scroller, sticky), host.List.GroupAtViewportTop(sticky));
            }
        }
    });

    [Fact]
    public Task GroupAtViewportTop_uses_the_sticky_minus_four_boundary() => WithList(host =>
    {
        // Find a scroll offset whose realized rows straddle a group boundary.
        ListBoxItem? lastOfOldGroup = null;
        ListBoxItem? firstOfNewGroup = null;
        for (var step = 0; step <= 24 && lastOfOldGroup is null; step++)
        {
            host.Scroller.ScrollToVerticalOffset(host.Scroller.ScrollableHeight * step / 24.0);
            host.Root.UpdateLayout();
            var rows = host.List.RealizedRows().Where(row => row.IsArrangeValid).ToList();
            for (var i = 1; i < rows.Count; i++)
            {
                if (((EntryItem)rows[i - 1].DataContext).GroupKey != ((EntryItem)rows[i].DataContext).GroupKey)
                {
                    lastOfOldGroup = rows[i - 1];
                    firstOfNewGroup = rows[i];
                    break;
                }
            }
        }
        Assert.NotNull(lastOfOldGroup);
        Assert.NotNull(firstOfNewGroup);
        var oldKey = ((EntryItem)lastOfOldGroup.DataContext).GroupKey;
        var newKey = ((EntryItem)firstOfNewGroup.DataContext).GroupKey;

        // The old group's last row sits exactly on the threshold y == stickyHeight - 4.
        var lastY = lastOfOldGroup.TranslatePoint(new Point(), host.Scroller).Y;
        Assert.Equal(oldKey, host.List.GroupAtViewportTop(lastY + 4));
        // Half a DIP past it, that row is above the line and the new group's first row wins.
        Assert.Equal(newKey, host.List.GroupAtViewportTop(lastY + 4.5));
        // The new group's first row exactly on the threshold also reports the new group.
        var firstY = firstOfNewGroup.TranslatePoint(new Point(), host.Scroller).Y;
        Assert.Equal(newKey, host.List.GroupAtViewportTop(firstY + 4));
    });

    [Fact]
    public Task Rebuild_without_realized_rows_reads_as_null_until_layout_runs() => WithList(host =>
    {
        host.Scroller.ScrollToVerticalOffset(host.Scroller.ScrollableHeight * 0.5);
        host.Root.UpdateLayout();
        Assert.NotNull(host.List.GroupAtViewportTop(28));
        // Rebuild clears and repopulates the same collection; no containers remain until layout.
        var kept = host.Items.Take(20).ToList();
        host.Items.Clear();
        Assert.Empty(host.List.RealizedRows());
        Assert.Null(host.List.GroupAtViewportTop(28));
        foreach (var item in kept) host.Items.Add(item);
        host.Root.UpdateLayout();
        Assert.NotEmpty(host.List.RealizedRows());
        Assert.NotNull(host.List.GroupAtViewportTop(28));
    });

    [Fact]
    public Task New_containers_follow_MultiCheckMode_and_realized_rows_can_be_updated() => WithList(host =>
    {
        // The window toggles the mode then stamps the realized rows in place;
        // containers realized later must pick the mode up while preparing.
        void Enter(bool multi)
        {
            host.List.MultiCheckMode = multi;
            foreach (var row in host.List.RealizedRows())
            {
                RowProps.SetShowCheck(row, multi);
            }
        }

        Enter(true);
        Assert.NotEmpty(host.List.RealizedRows());
        Assert.All(host.List.RealizedRows(), row => Assert.True(RowProps.GetShowCheck(row)));
        // Recycling pass: fresh containers prepared while mode is on.
        host.Scroller.ScrollToVerticalOffset(host.Scroller.ScrollableHeight);
        host.Root.UpdateLayout();
        Assert.NotEmpty(host.List.RealizedRows());
        Assert.All(host.List.RealizedRows(), row => Assert.True(RowProps.GetShowCheck(row)));
        Enter(false);
        Assert.All(host.List.RealizedRows(), row => Assert.False(RowProps.GetShowCheck(row)));
        host.Scroller.ScrollToTop();
        host.Root.UpdateLayout();
        Assert.NotEmpty(host.List.RealizedRows());
        Assert.All(host.List.RealizedRows(), row => Assert.False(RowProps.GetShowCheck(row)));
    });

    // The pre-fix algorithm, kept as the oracle: scan every loaded item's
    // container in item order and stop at the first row past stickyHeight - 4.
    private static string? ReferenceScan(ListBox list, ScrollViewer scroller, double stickyHeight)
    {
        string? current = null;
        foreach (var item in list.Items)
        {
            if (list.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem row
                || !row.IsArrangeValid)
            {
                continue;
            }

            var y = row.TranslatePoint(new Point(), scroller).Y;
            if (y >= stickyHeight - 4)
            {
                current = (item as EntryItem)?.GroupKey;
                break;
            }

            if (item is EntryItem entry)
            {
                current = entry.GroupKey;
            }
        }

        return current;
    }
}
