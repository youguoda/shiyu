#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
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
            var now = DateTimeOffset.UtcNow;
            var exact = store.Append("beta-17", "test", now.AddDays(-2));
            var partial = store.Append("beta-170 release", "test", now);
            var newer = store.Append("beta-171 release", "test", now);
            var pinned = store.Append("beta-17 pinned", "test", now.AddDays(-3));
            store.SetPinned(pinned.Id, true);
            var cross = store.Append("计划周五提交", "ms-teams", now);
            store.SetNote(cross.Id, "客户验收");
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
            bool Ordered(string query, params long[] ids) =>
                bar.ProbeSearchOrder(query).SequenceEqual(ids) && library.ProbeSearchOrder(query).SequenceEqual(ids);
            Check("searchOrder", Ordered("beta-17", pinned.Id, exact.Id, newer.Id, partial.Id));
            Check("searchFields", Ordered("客户 周五 teams", cross.Id));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            bool Highlighted(FrameworkElement? row, string image)
            {
                if (row is not { IsVisible: true } || Tree.FindDescendant<SearchHintText>(row)
                    is not { IsVisible: true, ActualWidth: > 0 } label) return false;
                var terms = label.Inlines.OfType<Run>().Where(run => run.TextDecorations?.Count > 0)
                    .Select(run => run.Text);
                App.RenderToPng(row, Path.Combine(DebugOverrides.ProbeDirectory!, image));
                return terms.SequenceEqual(["客户", "周五", "teams"]);
            }
            var barRow = bar.Cards.ItemContainerGenerator.ContainerFromIndex(0) as FrameworkElement;
            Check("searchHints", Highlighted(barRow, "bar-hit.png")
                && Highlighted(Tree.FindDescendant<ListBoxItem>(library.EntryList), "history-hit.png")
                && barRow?.DataContext is BarCard { Face: "计划周五提交" }
                && store.Get(cross.Id)?.Text == "计划周五提交");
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
            await BarWindow.ProbeCardBodies(shell, Check);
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
    private static bool OnlyBody(DependencyObject root, EntryKind kind) =>
        (Tree.FindDescendant<EntryBodyText>(root) is not null) == (kind == EntryKind.Text)
        && (Named(root, "ImageBody") is not null) == (kind == EntryKind.Image)
        && (Named(root, "FilesBody") is not null) == (kind == EntryKind.Files);

    internal static async Task ProbeCardBodies(AppShell shell, Action<string, bool> check)
    {
        var io = new PasteFixture();
        var folder = DebugOverrides.ProbeDirectory!;
        var file = Path.Combine(folder, "missing.txt");
        var item = shell.Store.AppendFiles([file, folder], "fixture", DateTimeOffset.UtcNow.AddMinutes(1));
        // The previous generation finishes checking a folder after the row's
        // cache read but before the batch decides which paths need checking.
        long now = 0;
        Action? finish = null;
        var cache = new FileExistenceCache(clock: () =>
        {
            var notify = finish;
            finish = null;
            notify?.Invoke();
            return now;
        });
        cache.Record(folder, true, false);
        now = 30_000;
        finish = () => cache.Record(folder, true, true);
        var bar = new BarWindow(shell.Store, shell.Icons, io, new SelectionCapture(io),
            shell.Settings with { BarPinned = true, PreviewOnHover = false, BarFileCount = 2 },
            shell.FileIcons, cache) { ShowActivated = false, Topmost = false, IsHitTestVisible = false };
        var preview = new PreviewWindow(shell.FileIcons, cache) { IsHitTestVisible = false, TryReservePin = () => false };
        try
        {
            bar.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var files = bar.VisibleRows.Single(row => row.Id == item.Id);
            var rows = files.FileRows;
            var anchor = new ScreenRect(120, 120, 200, 140);
            preview.ShowFor(files, anchor, false, ZBand.Topmost);
            var icons = preview.FilesBody.Children.OfType<StackPanel>().Select(panel => (Image)panel.Children[0]).ToArray();
            var folderIcon = await shell.FileIcons.ForAsync(folder, true).WaitAsync(TimeSpan.FromSeconds(3));
            await ExpressionFlow.Wait(() => rows[0].Dead && rows.All(row => row.Icon is not null)
                && icons.All(image => image.Source is not null) && cache.Lookup(folder)?.IsDirectory == true);
            check("fileStatus", rows.Count == 2 && rows[0].Dead && !rows[1].Dead && !files.AllPathsDead
                && rows.All(row => row.Icon is { IsFrozen: true }));
            var visible = ProbeVisuals(bar.Cards).OfType<Image>().Where(image => image.IsVisible
                && image.DataContext is FileRow row && rows.Contains(row)).ToArray();
            check("fileIcons", finish is null && icons.Length == 2 && rows[1].Icon == folderIcon
                && icons.Select(image => image.Source).SequenceEqual(rows.Select(row => row.Icon))
                && visible.Select(image => image.Source).SequenceEqual(rows.Select(row => row.Icon)));
            preview.TakeDown();
            await ExpressionFlow.Wait(() => !preview.IsVisible);
            check("fileRelease", preview.ProbeBodyReleased);
            preview.ShowFor(files, anchor, false, ZBand.Topmost);
            preview.TakeDown();
            var text = bar.VisibleRows.First(row => row.Kind == EntryKind.Text);
            preview.ShowFor(text, anchor, false, ZBand.Topmost);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            check("retarget", preview.IsVisible && preview.CardId == text.Id && preview.TextBody.Text == text.Text
                && preview.FilesBody.Children.Count == 0);
            preview.TakeDown();
            await ExpressionFlow.Wait(() => !preview.IsVisible);
            check("textRelease", preview.ProbeBodyReleased);

            var valid = true;
            foreach (var kind in new[] { EntryKind.Text, EntryKind.Image, EntryKind.Files, EntryKind.Text })
            {
                bar.SetKindIndex(kind == EntryKind.Text ? 1 : kind == EntryKind.Image ? 2 : 3);
                bar.ApplyFilter();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                valid &= bar.Cards.ItemContainerGenerator.ContainerFromIndex(0) is FrameworkElement
                    { IsVisible: true, ActualHeight: > 0, DataContext: BarCard card } container
                    && card.Kind == kind && OnlyBody(container, kind);
            }
            check("cardBodies", valid && io.Writes == 0 && io.Pastes == 0);
        }
        finally
        {
            preview.Close();
            bar.Close();
        }
    }

    private void ProbeTrayLifecycle(Action<string, bool> check)
    {
        var row = RealizedContainers().First(c => !c.IsMouseOver &&
            c.DataContext is BarCard { Kind: EntryKind.Text, IsPinned: false, Favorite: false });
        var card = (BarCard)row.DataContext;
        var tray = Tree.FindDescendant<ActionTray>(row)!;
        List<Button> Buttons() => Tree.FindDescendant<StackPanel>(tray)?.Children.OfType<Button>().ToList() ?? [];
        var height = row.ActualHeight;
        check("idleTray", Buttons().Count == 0 && !tray.IsHitTestVisible);
        SetKeyHints(true);
        tray.Open();
        UpdateLayout();
        var initial = Buttons();
        var actions = ActionsFor(card);
        var expected = actions.Select(id => BarKeys.TrayKey(id) ?? HoverActions.IconGlyph(id));
        var hints = initial.Select(b => (b.Content as TextBlock)?.Text);
        check("trayHints", initial.Count > 0 && hints.SequenceEqual(expected)
            && initial.Zip(actions).All(pair => KeyMap.HintKey(pair.Second, KeySurface.Bar) is not { } key
                || (pair.First.ToolTip?.ToString()?.Contains(key) == true
                    && System.Windows.Automation.AutomationProperties.GetAcceleratorKey(pair.First) == key))
            && tray.IsHitTestVisible && Math.Abs(height - row.ActualHeight) < 0.01);
        SetKeyHints(false);
        var favorite = initial.Single(b => b.ToolTip?.ToString()?.StartsWith("收藏") == true);
        favorite.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        tray.Open();
        UpdateLayout();
        var starred = Buttons();
        var protectedNow = _store.Get(card.Id)?.Favorite == true && starred.Count == initial.Count - 1
            && starred.All(b => b.ToolTip?.ToString()?.StartsWith("删除") != true);
        favorite.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); // no longer belongs to this tray
        check("trayRebind", protectedNow && _store.Get(card.Id)?.Favorite == true);
        var settings = _settings;
        var lockShown = card.ProtectionVisibility == Visibility.Visible;
        ApplySettings(settings with { ProtectFavorites = false });
        tray.Open();
        var unlocked = card.ProtectionVisibility == Visibility.Collapsed
            && Buttons().Any(b => b.ToolTip?.ToString()?.StartsWith("删除") == true);
        ApplySettings(settings);
        tray.Open();
        var relocked = card.ProtectionVisibility == Visibility.Visible && Buttons().Count == starred.Count;
        if (card.Favorite) ExecuteAction("favorite", card, null);
        check("trayProtection", lockShown && unlocked && relocked && card.ProtectionVisibility == Visibility.Collapsed
            && _store.Get(card.Id)?.Favorite == false && VisibleRows.Contains(card));
        tray.Close();

        ExecuteAction("favorite", card, null);
        ApplySettings(settings with { BarActions = ["favorite", "copy", "delete"] });
        UpdateLayout();
        var rebuilt = VisibleRows.Single(c => c.Id == card.Id);
        var stillLocked = rebuilt.Favorite && rebuilt.IsProtected
            && ActionsFor(rebuilt).SequenceEqual(["favorite", "copy"]);
        ExecuteAction("delete", rebuilt, null);
        check("trayLayout", stillLocked && _store.Get(card.Id)?.Favorite == true);
        if (_store.Get(card.Id) is null) RestoreUndo();
        else ExecuteAction("favorite", rebuilt, null);
        ApplySettings(settings);
    }

    internal async Task ProbeInputOwnership(long targetId, Action<string, bool> check)
    {
        DismissFirstUseHint();
        ProbeTrayLifecycle(check);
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

        FocusSearch();
        SearchBox.Text = "2026";
        Compose(TextCompositionManager.PreviewTextInputStartEvent, "pending");
        SearchBox.Text = "uncommitted";
        await Task.Delay(SearchDelay + TimeSpan.FromMilliseconds(80));
        var paused = !_searchDebounce.IsEnabled && _browser.Query == "2026-a";
        SearchBox.Text = "2026-b";
        Compose(TextCompositionManager.PreviewTextInputUpdateEvent, string.Empty);
        await Task.Delay(SearchDelay + TimeSpan.FromMilliseconds(80));
        check("imeFilter", paused && _browser.Query == "2026-b" && VisibleRows.SingleOrDefault()?.Text == "sample-2026-b");
        ProbeSearchOrder("2026-a");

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

        // Use only the recognised words to find the image. Without an original
        // file a failed restore cannot be masked by a background OCR retry.
        const string words = "窄条撤销验收";
        var image = _store.Recent(50).First(entry => entry.Kind == EntryKind.Image && !entry.Favorite && !entry.IsPinned);
        _store.SetOcrText(image.Id, words);
        _store.ClearOriginal(image.Id);
        var found = ProbeSearchOrder(words).SequenceEqual([image.Id]);
        if (found)
        {
            ExecuteAction("delete", VisibleRows.Single(), null);
            var gone = _store.Get(image.Id) is null && !VisibleRows.Any() && UndoButton.IsVisible;
            UndoButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var back = VisibleRows.SingleOrDefault();
            check("imageUndo", gone && back is not null && back.Id != image.Id && SearchBox.Text == words
                && _store.Get(back.Id) is { OriginalPath: null, OcrText: words, ThumbnailPng.Length: > 0 });
            if (back is not null) await ProbeOcrOwnership(back, check);
        }
        else check("imageUndo", false);
    }

    private async Task ProbeOcrOwnership(BarCard card, Action<string, bool> check)
    {
        var original = OcrTextOf;
        var writes = new List<string>();
        bool Write(string text) { writes.Add(text); return true; }
        int Uses() => _store.Get(card.Id)!.UseCount;
        try
        {
            await CopyImageTextAsync(card, null, Write);
            check("ocrCache", writes.SequenceEqual(["窄条撤销验收"]));
            writes.Clear();
            var previous = new TaskCompletionSource<OcrRead>(TaskCreationOptions.RunContinuationsAsynchronously);
            OcrTextOf = _ => previous.Task;
            var before = Uses();
            var first = CopyImageTextAsync(card, null, Write);
            var pendingShown = FeedbackLabel.Text.Contains("正在识别");
            OcrTextOf = _ => Task.FromResult(new OcrRead("new"));
            await CopyImageTextAsync(card, null, Write);
            previous.SetResult(new("late"));
            await first;
            check("ocrLatest", pendingShown && writes.SequenceEqual(["new"]) && Uses() == before + 1);

            before = Uses();
            await CopyImageTextAsync(card, null, _ => false);
            var refused = Uses() == before && FeedbackLabel.Text.Contains("未复制");
            await CopyImageTextAsync(card, null, _ => throw new InvalidOperationException());
            check("ocrSkipped", refused && Uses() == before && FeedbackLabel.Text.Contains("未复制"));

            writes.Clear();
            var filtered = new TaskCompletionSource<OcrRead>(TaskCreationOptions.RunContinuationsAsynchronously);
            OcrTextOf = _ => filtered.Task;
            var pending = CopyImageTextAsync(card, null, Write);
            ProbeSearchOrder("no-results-for-pending-image");
            ProbeSearchOrder("窄条撤销验收");
            filtered.SetResult(new("filtered"));
            await pending;
            check("ocrHidden", writes.Count == 0);
        }
        finally
        {
            OcrTextOf = original;
        }
    }

    internal long[] ProbeSearchOrder(string query)
    {
        SearchBox.Text = query;
        ApplyFilter();
        return VisibleRows.Select(card => card.Id).ToArray();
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
    internal long[] ProbeSearchOrder(string query)
    {
        SearchBox.Text = query;
        ApplyFilter();
        return EntryList.Items.Cast<EntryItem>().Select(item => item.Id).ToArray();
    }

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
