using System.Collections.Specialized;
using System.Windows.Data;
using Shiyu.Core;
using static Shiyu.App.Tests.StaHost;

namespace Shiyu.App.Tests;

// 10WH: the history list's row collection replaces a batch-deleted selection
// with one Reset instead of one Remove per row. Bound to the same grouped,
// custom-sorted view the window installs, a single Reset must leave the view
// holding exactly the surviving rows in order, with the count correct.
[Collection(nameof(StaHost))]
public sealed class EntryItemCollectionTests(StaHost ui)
{
    private static EntryItem Row(int id, DateTimeOffset at, string groupKey, bool pinned = false)
        => EntryItem.From(
            new Entry(id, $"entry {id}", "fixture", at) { IsPinned = pinned },
            null, _ => null, false, null) with { GroupKey = groupKey };

    private static List<EntryItem> Rows()
    {
        var now = DateTimeOffset.Now;
        return
        [
            Row(1, now.AddMinutes(-1), HistoryGroups.Pinned, pinned: true),
            Row(2, now.AddMinutes(-2), HistoryGroups.Today),
            Row(3, now.AddMinutes(-3), HistoryGroups.Today),
            Row(4, now.AddDays(-1), HistoryGroups.Yesterday),
            Row(5, now.AddDays(-1).AddMinutes(-1), HistoryGroups.Yesterday),
            Row(6, now.AddDays(-10), HistoryGroups.Earlier),
        ];
    }

    [Fact]
    public Task ReplaceAll_raises_one_Reset_and_keeps_the_surviving_rows_in_order() => ui.Run(() =>
    {
        var items = new EntryItemCollection();
        foreach (var row in Rows())
        {
            items.Add(row);
        }

        var view = (ListCollectionView)CollectionViewSource.GetDefaultView(items);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(EntryItem.GroupKey)));
        view.CustomSort = EntryRowOrder.Instance;

        var changes = new List<NotifyCollectionChangedAction>();
        items.CollectionChanged += (_, e) => changes.Add(e.Action);
        var properties = new List<string?>();
        ((System.ComponentModel.INotifyPropertyChanged)items).PropertyChanged += (_, e) => properties.Add(e.PropertyName);

        // Drop the pinned row and the first Yesterday row, as DeleteSelection does.
        var doomed = new HashSet<long> { 1, 4 };
        var survivors = items.Where(item => !doomed.Contains(item.Id)).ToList();
        changes.Clear();
        properties.Clear();
        items.ReplaceAll(survivors);

        Assert.Equal([NotifyCollectionChangedAction.Reset], changes);
        Assert.Contains(nameof(EntryItemCollection.Count), properties);
        Assert.Equal(4, items.Count);
        Assert.Equal([2L, 3L, 5L, 6L], items.Select(item => item.Id));
        Assert.Equal([2L, 3L, 5L, 6L], view.Cast<EntryItem>().Select(item => item.Id));

        // A view with no rows left also rebuilds cleanly on Reset.
        items.ReplaceAll([]);
        Assert.Empty(items);
        Assert.Empty(view.Cast<EntryItem>());
        Assert.Equal(2, changes.Count(action => action == NotifyCollectionChangedAction.Reset));
    });

    [Fact]
    public Task ReplaceAll_matches_remove_one_by_one_on_the_grouped_view() => ui.Run(() =>
    {
        var incremental = new EntryItemCollection();
        var bulk = new EntryItemCollection();
        foreach (var row in Rows())
        {
            incremental.Add(row);
            bulk.Add(row);
        }

        var incrementalView = (ListCollectionView)CollectionViewSource.GetDefaultView(incremental);
        incrementalView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(EntryItem.GroupKey)));
        incrementalView.CustomSort = EntryRowOrder.Instance;
        var bulkView = (ListCollectionView)CollectionViewSource.GetDefaultView(bulk);
        bulkView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(EntryItem.GroupKey)));
        bulkView.CustomSort = EntryRowOrder.Instance;

        var doomed = new HashSet<long> { 2, 5 };
        foreach (var row in incremental.Where(item => doomed.Contains(item.Id)).ToList())
        {
            incremental.Remove(row);
        }

        bulk.ReplaceAll(bulk.Where(item => !doomed.Contains(item.Id)).ToList());

        Assert.Equal(
            incrementalView.Cast<EntryItem>().Select(item => item.Id),
            bulkView.Cast<EntryItem>().Select(item => item.Id));
        Assert.Equal(incrementalView.Groups?.Count, bulkView.Groups?.Count);
    });
}
