using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Shiyu.App;

/// <summary>
/// The history list's row collection with a bulk replace that raises one
/// <c>Reset</c> instead of one <c>Remove</c> per deleted row.
///
/// The list is bound to a grouped, custom-sorted <c>ListCollectionView</c>
/// (see <see cref="LibraryWindow.SetupList"/>). Removing rows one at a time
/// made that view re-group and re-sort after every removed row: deleting 2,000
/// of 20,000 loaded entries spent ~49s inside the view alone (10WH). A single
/// Reset lets the view rebuild once.
/// </summary>
internal sealed class EntryItemCollection : ObservableCollection<EntryItem>
{
    /// <summary>
    /// Replaces the whole content with <paramref name="items"/> in a single
    /// Reset notification. Callers pass the surviving rows in their existing
    /// order; a Reset clears selection, so the window sets the selected row
    /// after calling this.
    /// </summary>
    internal void ReplaceAll(IReadOnlyList<EntryItem> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items)
        {
            Items.Add(item);
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
