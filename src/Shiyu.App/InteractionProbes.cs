#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

// 跨窗合同：只操作隔离库里的合成条目，数字只查按键归属，不发送粘贴键。
public partial class App
{
    private async void ProbeInteractions(AppShell shell)
    {
        var log = new StringBuilder();
        void Check(string name, bool ok) => log.AppendLine($"{name}={ok}");
        try
        {
            var store = shell.Store;
            var group = store.CreateGroup("今天");
            var empty = store.CreateGroup("空组");
            var target = store.Append("sample-2026-a", "test", DateTimeOffset.UtcNow);
            var other = store.Append("sample-2026-b", "test", DateTimeOffset.UtcNow);
            var plain = store.Append("sample-2026-c", "test", DateTimeOffset.UtcNow);
            store.SetEntryGroup(target.Id, group);
            store.SetEntryGroup(plain.Id, group);
            store.SetFavorite(target.Id, true);
            store.SetFavorite(other.Id, true);
            var both = new[] { target.Id, other.Id };
            shell.TryUpdateSettings(s => s with { BarEdgeDock = false, PreviewOnHover = false });
            _modules!.Bar.ProbeShowPinned();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var bar = Windows.OfType<BarWindow>().Single(w => w.IsVisible);
            await bar.ProbeInputOwnership(target.Id, Check);

            _modules.Library.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var library = Windows.OfType<LibraryWindow>().Single(w => w.IsVisible);
            Check("libraryPending", library.ProbePendingSearch(target.Id));
            bar.ProbeFilterGroup(group);
            library.ProbeFilterGroup(group);
            bool Agree(params long[] ids) => bar.ProbeMatches(ids) && library.ProbeMatches(ids);
            Check("intersection", Agree(target.Id));
            store.RenameGroup(group, "新的项目名");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check("rename", Agree(target.Id) && library.ProbeGroupName == "新的项目名"
                && bar.ProbeGroupName == "新的项目名");
            store.SetGroupHidden(group, true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check("hidden", Agree(both) && library.ProbeGroupName is null && bar.ProbeGroupName is null);
            bar.ProbeFilterGroup(empty);
            library.ProbeFilterGroup(empty);
            Check("empty", Agree() && library.ProbeGroupName == "空组" && bar.ProbeGroupName == "空组");
            store.DeleteGroup(empty);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check("removed", Agree(both) && library.ProbeGroupName is null && bar.ProbeGroupName is null);
        }
        catch (Exception failure)
        {
            // expected: 脚本把缺失的检查视为失败；不记录窗口里的正文。
            log.AppendLine($"error={failure.GetType().Name}:{failure.TargetSite?.Name}");
        }
        finally
        {
            File.WriteAllText(Path.Combine(DebugOverrides.ProbeDirectory!, "interactions.log"), log.ToString());
        }
    }
}

internal partial class BarWindow
{
    internal async Task ProbeInputOwnership(long targetId, Action<string, bool> check)
    {
        DismissFirstUseHint();
        var quick = KeyFocus == BarKeyboard.Focus.Search && UseRowNumber(ModifierKeys.None);
        FocusSearch();
        var explicitSearch = !UseRowNumber(ModifierKeys.None) && UseRowNumber(ModifierKeys.Control);
        SearchBox.Text = "2026";
        SearchBox.Clear();
        check("digits", quick && explicitSearch && !UseRowNumber(ModifierKeys.None)
            && !UseRowNumber(ModifierKeys.Shift));
        SummonForPaste();
        var reset = UseRowNumber(ModifierKeys.None);
        OnSearchPressed(SearchBox, null!);
        check("click", reset && !UseRowNumber(ModifierKeys.None));
        SearchBox.Text = "2026-a";
        var down = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, Environment.TickCount, Key.Down)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        OnPreviewKeyDown(this, down);
        check("pending", down.Handled && !_searchDebounce.IsEnabled &&
            VisibleRows.Select(x => x.Id).SequenceEqual([targetId]) && _selected?.Id == targetId);
        void Compose(RoutedEvent kind, string text) =>
            SearchBox.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, SearchBox, text)) { RoutedEvent = kind });
        Compose(TextCompositionManager.PreviewTextInputStartEvent, "test");
        var esc = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, Environment.TickCount, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        OnPreviewKeyDown(this, esc);
        var heldByIme = _composingSearch && !esc.Handled;
        Compose(TextCompositionManager.PreviewTextInputUpdateEvent, string.Empty);
        check("ime", heldByIme && !_composingSearch && SearchBox.Text == "2026-a");

        RunPreviewCommand(_previewPolicy.SpaceDown(targetId));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var temporary = NextBarEscape() == BarKeyboard.EscapeAction.ClosePreview;
        PinPreviewFromKey();
        var through = NextBarEscape() == BarKeyboard.EscapeAction.ClearQuery;
        StepEscape();
        check("pinEscape", temporary && through && !HasQuery && _preview is { IsVisible: true, IsPinned: true });
        _preview?.TogglePin();
        await Task.Delay(300);

        SearchBox.Clear();
        ApplyFilter();
        var candidate = _store.Append("temporary undo sample", "test", DateTimeOffset.UtcNow);
        ReloadData();
        var row = VisibleRows.Single(card => card.Id == candidate.Id);
        Select(row);
        StartPicking();
        var held = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, Environment.TickCount, Key.D)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        typeof(KeyEventArgs).GetMethod("SetRepeat", System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Instance)!.Invoke(held, [true]);
        OnPreviewKeyDown(this, held);
        check("repeatDelete", held.Handled && _store.Get(candidate.Id) is not null && VisibleRows.Contains(row));
        PinPreviewFromKey();
        var draft = _preview!;
        draft.ProbeSetDraft("unsaved");
        ExecuteAction("delete", row, null);
        check("draftDelete", draft.IsPinned && draft.IsVisible && draft.ProbeDraftTextIs("unsaved")
            && _store.Get(candidate.Id) is not null && VisibleRows.Contains(row));
        if (draft.IsPinned)
        {
            draft.TogglePin();
            draft.ProbeConfirmDiscard();
            await Task.Delay(300);
            ExecuteAction("delete", row, null);
        }
        var removed = !VisibleRows.Any(card => card.Text == candidate.Text);
        ShowFeedback("普通操作反馈");
        var offered = UndoButton.IsVisible && _undoPending is not null;
        RestoreUndo();
        check("undo", removed && offered && VisibleRows.Count(card => card.Text == candidate.Text) == 1);
    }

    internal void ProbeFilterGroup(long id)
    {
        SearchBox.Text = "sample-2026";
        FavoriteOnly.IsChecked = true;
        SelectGroup(id);
    }

    internal bool ProbeMatches(long[] ids) => VisibleRows.Select(x => x.Id).Order().SequenceEqual(ids.Order())
        && _browser.Filter.Favorite == true && _browser.Query == "sample-2026";
    internal string? ProbeGroupName => _selectedGroup is { } id ? _groupsById[id].Name : null;
}

public partial class LibraryWindow
{
    internal bool ProbePendingSearch(long id)
    {
        SearchBox.Focus();
        SearchBox.Text = "sample-2026-a";
        var down = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, Environment.TickCount, Key.Down)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        OnPreviewKeyDown(this, down);
        return down.Handled && !_searchDebounce.IsEnabled && _items.Count == 1
            && _items[0].Id == id && EntryList.SelectedIndex == 0;
    }

    internal void ProbeFilterGroup(long id)
    {
        SearchBox.Text = "sample-2026";
        FilterButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        _favoriteChip.IsChecked = true;
        _favoriteChip.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        var chip = _groupFilterPanel.Children.OfType<ToggleButton>().Single(c => Equals(c.Tag, id));
        chip.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        if (_filterPopup?.Child is FrameworkElement popup && _groupFilter?.Name == "今天")
        {
            popup.UpdateLayout();
            App.RenderToPng(popup, Path.Combine(DebugOverrides.ProbeDirectory!, "group-filter.png"));
        }
        CloseAllMenus();
    }

    internal bool ProbeMatches(long[] ids) => _items.Select(x => x.Id).Order().SequenceEqual(ids.Order())
        && _browser.Filter.Favorite == true && _browser.Query == "sample-2026";
    internal string? ProbeGroupName => _groupFilter?.Name;
}
#endif
