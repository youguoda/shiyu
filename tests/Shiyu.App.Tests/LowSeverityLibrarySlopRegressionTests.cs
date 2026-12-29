using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App.Tests;

/// <summary>
/// Regressions for the Library/history low-severity audit group:
/// appa03-F004 (copy bumped UseCount before verifying anything was copied),
/// appa03-F005 (a second delete replaced the pending undo without committing its kept originals),
/// appa03-F007 (batch organize actions dropped the selection and its order),
/// appa03-F006 (bulk clear/range ignored a failed original delete and still dropped the row).
/// </summary>
[Collection(nameof(StaHost))]
public sealed class LowSeverityLibrarySlopRegressionTests(StaHost ui)
{
    private static readonly DateTimeOffset Noon = new(2026, 9, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly string NewLine = Environment.NewLine;
    private static readonly string BlankLine = Environment.NewLine + Environment.NewLine;

    private sealed class FakeClipboard : IHistoryClipboard
    {
        public string? Text { get; private set; }
        public int Writes { get; private set; }
        public bool Refuse { get; set; }

        public uint SequenceNumber() => 0;

        public bool SetText(string text, uint? expectedSequence = null)
        {
            if (Refuse)
            {
                return false;
            }

            Text = text;
            Writes++;
            return true;
        }

        public bool SetRich(string text, string? html, string? rtf, uint? expectedSequence = null)
            => throw new InvalidOperationException();
        public bool SetImage(byte[] png, uint? expectedSequence = null)
            => throw new InvalidOperationException();
        public bool SetFiles(IReadOnlyList<string> paths, uint? expectedSequence = null)
            => throw new InvalidOperationException();
    }

    private sealed class TempFolder : IDisposable
    {
        public TempFolder()
        {
            Path_ = Path.Combine(Path.GetTempPath(), "shiyu-library-low-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path_);
        }

        public string Path_ { get; }

        public void Dispose()
        {
            try { Directory.Delete(Path_, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class Bench : IDisposable
    {
        public TempFolder Folder { get; } = new();
        public EntryStore Store { get; } = EntryStore.Open(":memory:");
        public FakeClipboard Clipboard { get; } = new();
        public ImageArchive Archive => new(Folder.Path_);

        public LibraryWindow Library { get; private set; } = null!;

        public LibraryWindow Open(AppSettings? settings = null)
        {
            Library = new LibraryWindow(
                Store, Clipboard, Archive, _ => throw new InvalidOperationException(),
                new AppIconCache(Store), () => settings ?? new AppSettings())
            {
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            ShowOffscreen(Library);
            return Library;
        }

        public string WriteOriginal(string name)
        {
            var path = Path.Combine(Folder.Path_, name);
            File.WriteAllBytes(path, [9, 9, 9]);
            return path;
        }

        public void Dispose()
        {
            if (Library is { IsLoaded: true })
            {
                Library.Close();
            }

            Store.Dispose();
            Folder.Dispose();
        }
    }

    private static void ShowOffscreen(Window window)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -32000;
        window.Top = -32000;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Show();
        window.UpdateLayout();
    }

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var deeper in Visuals<T>(child))
            {
                yield return deeper;
            }
        }
    }

    private static void SelectRows(LibraryWindow library, params long[] ids)
    {
        library.EntryList.SelectedItems.Clear();
        foreach (var id in ids)
        {
            var row = library.EntryList.Items.OfType<EntryItem>().Single(item => item.Id == id);
            library.EntryList.SelectedItems.Add(row);
        }

        library.UpdateLayout();
    }

    private static List<Button> DetailButtons(LibraryWindow library)
        => library.DetailBody.Children.OfType<WrapPanel>()
            .SelectMany(panel => panel.Children.OfType<Button>())
            .ToList();

    /// <summary>
    /// The batch action kept the current selection set and the click order: the
    /// detail batch panel is still showing, and "粘贴全部" reads back the same
    /// order the user clicked in.
    /// </summary>
    private static void AssertBatchSelectionKept(
        LibraryWindow library, FakeClipboard clipboard, (long Id, string Text)[] clickOrder)
    {
        var expectedIds = clickOrder.Select(pair => pair.Id).ToHashSet();
        var selectedIds = library.EntryList.SelectedItems.OfType<EntryItem>().Select(item => item.Id).ToHashSet();
        Assert.Equal(expectedIds.Order().ToArray(), selectedIds.Order().ToArray());
        Assert.True(library.EntryList.SelectedItems.Count == clickOrder.Length,
            $"expected {clickOrder.Length} selected, got {library.EntryList.SelectedItems.Count}");
        Assert.Contains("已选 " + clickOrder.Length + " 条", DetailTexts(library));

        var paste = DetailButtons(library).Single(button =>
            button.Content is string label && label.StartsWith("粘贴全部", StringComparison.Ordinal));
        Click(paste);
        Assert.Equal(string.Join("\r\n", clickOrder.Select(pair => pair.Text)), clipboard.Text);
    }

    private static string DetailTexts(LibraryWindow library)
        => string.Join("\n", Visuals<TextBlock>(library.DetailBody).Select(block => block.Text));

    // ── appa03-F004: copy use counts ──────────────────────────────────────────

    [Fact]
    public Task Copy_of_single_image_does_not_bump_use_count_or_write_clipboard() => ui.Run(() =>
    {
        using var bench = new Bench();
        var image = bench.Store.AppendImage("image", [9], @"C:\not-there.png", "fixture", Noon);
        var library = bench.Open();

        SelectRows(library, image.Id);
        Click(library.CopyButton);

        Assert.Equal(0, bench.Clipboard.Writes);
        Assert.Equal(0, bench.Store.Get(image.Id)!.UseCount);
        Assert.Contains("图片条目请直接拖出", library.ToastText.Text);
    });

    [Fact]
    public Task Copy_of_multi_image_selection_does_not_bump_use_count() => ui.Run(() =>
    {
        using var bench = new Bench();
        var first = bench.Store.AppendImage("first", [9], @"C:\a.png", "fixture", Noon);
        var second = bench.Store.AppendImage("second", [9], @"C:\b.png", "fixture", Noon.AddSeconds(1));
        var library = bench.Open();

        SelectRows(library, second.Id, first.Id);
        Click(library.CopyButton);

        Assert.Equal(0, bench.Clipboard.Writes);
        Assert.Equal(0, bench.Store.Get(first.Id)!.UseCount);
        Assert.Equal(0, bench.Store.Get(second.Id)!.UseCount);
        Assert.Contains("所选都是图片", library.ToastText.Text);
    });

    [Fact]
    public Task Copy_of_mixed_selection_bumps_only_entries_that_reached_the_clipboard() => ui.Run(() =>
    {
        using var bench = new Bench();
        var text = bench.Store.Append("first", "fixture", Noon);
        var unselected = bench.Store.Append("not selected", "fixture", Noon.AddSeconds(1));
        var files = bench.Store.AppendFiles([@"C:\docs\a.pdf", @"C:\docs\b.pdf"], "explorer", Noon.AddSeconds(2));
        var image = bench.Store.AppendImage("image", [9], @"C:\c.png", "fixture", Noon.AddSeconds(3));
        var library = bench.Open();

        SelectRows(library, text.Id, image.Id, files.Id);
        Click(library.CopyButton);

        Assert.Equal(1, bench.Clipboard.Writes);
        Assert.Equal(
            "first" + BlankLine + @"C:\docs\a.pdf" + NewLine + @"C:\docs\b.pdf",
            bench.Clipboard.Text);
        Assert.Equal(1, bench.Store.Get(text.Id)!.UseCount);
        Assert.Equal(1, bench.Store.Get(files.Id)!.UseCount);
        Assert.Equal(0, bench.Store.Get(image.Id)!.UseCount);
        Assert.Equal(0, bench.Store.Get(unselected.Id)!.UseCount);
        Assert.Contains("已复制 2 条", library.ToastText.Text);
    });

    [Fact]
    public Task Copy_failure_on_busy_clipboard_bumps_no_entry_and_shows_error() => ui.Run(() =>
    {
        using var bench = new Bench();
        var first = bench.Store.Append("first", "fixture", Noon);
        var second = bench.Store.Append("second", "fixture", Noon.AddSeconds(1));
        bench.Clipboard.Refuse = true;
        var library = bench.Open();

        SelectRows(library, first.Id);
        Click(library.CopyButton);

        Assert.Equal(0, bench.Clipboard.Writes);
        Assert.Equal(0, bench.Store.Get(first.Id)!.UseCount);
        Assert.True(library.DetailNotice.IsOpen);
        Assert.Equal(InfoBarSeverity.Danger, library.DetailNotice.Severity);
        Assert.Equal("复制失败", library.DetailNotice.Title);

        SelectRows(library, first.Id, second.Id);
        Click(library.CopyButton);

        Assert.Equal(0, bench.Clipboard.Writes);
        Assert.Equal(0, bench.Store.Get(first.Id)!.UseCount);
        Assert.Equal(0, bench.Store.Get(second.Id)!.UseCount);
        Assert.Equal("复制失败", library.DetailNotice.Title);
    });

    [Fact]
    public Task Single_text_and_file_copy_still_bump_use_and_touch_the_entry() => ui.Run(() =>
    {
        using var bench = new Bench();
        var text = bench.Store.Append("keep this text", "fixture", Noon);
        var files = bench.Store.AppendFiles([@"C:\docs\a.pdf", @"C:\docs\b.pdf"], "explorer", Noon.AddSeconds(1));
        var library = bench.Open();

        SelectRows(library, text.Id);
        Click(library.CopyButton);

        Assert.Equal("keep this text", bench.Clipboard.Text);
        Assert.Equal(1, bench.Store.Get(text.Id)!.UseCount);
        Assert.True(bench.Store.Get(text.Id)!.CreatedAt > Noon);
        Assert.Contains("已复制", library.ToastText.Text);

        SelectRows(library, files.Id);
        Click(library.CopyButton);

        Assert.Equal(@"C:\docs\a.pdf" + NewLine + @"C:\docs\b.pdf", bench.Clipboard.Text);
        Assert.Equal(1, bench.Store.Get(files.Id)!.UseCount);
        Assert.True(bench.Store.Get(files.Id)!.CreatedAt > Noon);
    });

    // ── appa03-F005: pending undo / kept originals ────────────────────────────

    [Fact]
    public Task Second_delete_commits_previous_kept_originals_and_current_undo_still_restores() => ui.Run(() =>
    {
        using var bench = new Bench();
        var original = bench.WriteOriginal("kept.png");
        var image = bench.Store.AppendImage("image", [9], original, "fixture", Noon);
        var text = bench.Store.Append("second", "fixture", Noon.AddSeconds(1));
        var library = bench.Open();

        SelectRows(library, image.Id);
        Click(library.DeleteButton);
        Assert.Null(bench.Store.Get(image.Id));
        Assert.True(File.Exists(original), "the undo window keeps the original while it is open");
        Assert.Equal(Visibility.Visible, library.ToastUndoButton.Visibility);

        SelectRows(library, text.Id);
        Click(library.DeleteButton);

        // The second delete replaced the undo bar; the first batch's undo
        // window closed, so its kept original is committed instead of leaked.
        Assert.False(File.Exists(original));
        Assert.Null(bench.Store.Get(text.Id));
        Assert.Null(bench.Store.Get(image.Id));
        Assert.Equal(Visibility.Visible, library.ToastUndoButton.Visibility);

        Click(library.ToastUndoButton);
        var restored = Assert.Single(bench.Store.Page(10));
        Assert.Equal("second", restored.Text);
        Assert.Null(bench.Store.Get(image.Id));
        Assert.Contains("已恢复 1 条", library.ToastText.Text);
    });

    [Fact]
    public Task Pending_kept_original_is_retried_after_unlock_on_the_next_commit() => ui.Run(() =>
    {
        using var bench = new Bench();
        var original = bench.WriteOriginal("kept.png");
        var image = bench.Store.AppendImage("image", [9], original, "fixture", Noon);
        var second = bench.Store.Append("second", "fixture", Noon.AddSeconds(1));
        var third = bench.Store.Append("third", "fixture", Noon.AddSeconds(2));
        var library = bench.Open();

        using (new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            SelectRows(library, image.Id);
            Click(library.DeleteButton);
            SelectRows(library, second.Id);
            Click(library.DeleteButton);
        }

        // The original was held when the first undo window closed: it stays
        // pending instead of being forgotten, and the next commit retries it.
        Assert.True(File.Exists(original));
        SelectRows(library, third.Id);
        Click(library.DeleteButton);
        Assert.False(File.Exists(original));
        Assert.Null(bench.Store.Get(image.Id));
        Assert.Null(bench.Store.Get(third.Id));

        Click(library.ToastUndoButton);
        Assert.Equal("third", Assert.Single(bench.Store.Page(10)).Text);
    });

    [Fact]
    public Task Pending_kept_original_is_retried_when_the_window_closes() => ui.Run(() =>
    {
        using var bench = new Bench();
        var original = bench.WriteOriginal("kept.png");
        var image = bench.Store.AppendImage("image", [9], original, "fixture", Noon);
        var second = bench.Store.Append("second", "fixture", Noon.AddSeconds(1));
        var library = bench.Open();
        var closed = false;
        try
        {
            using (new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                SelectRows(library, image.Id);
                Click(library.DeleteButton);
                SelectRows(library, second.Id);
                Click(library.DeleteButton);
            }

            Assert.True(File.Exists(original));
            library.Close();
            closed = true;
            Assert.False(File.Exists(original));
            Assert.Null(bench.Store.Get(image.Id));
        }
        finally
        {
            if (!closed && library.IsLoaded)
            {
                library.Close();
            }
        }
    });

    [Fact]
    public Task Undo_restores_every_entry_of_the_current_batch() => ui.Run(() =>
    {
        using var bench = new Bench();
        var first = bench.Store.Append("first", "fixture", Noon);
        var second = bench.Store.Append("second", "fixture", Noon.AddSeconds(1));
        var library = bench.Open();

        SelectRows(library, first.Id, second.Id);
        Click(library.DeleteButton);
        Assert.Equal(0, bench.Store.Count());
        Assert.Equal(Visibility.Visible, library.ToastUndoButton.Visibility);

        Click(library.ToastUndoButton);
        Assert.Equal(["first", "second"], bench.Store.Recent(10).Select(entry => entry.Text).Order().ToArray());
        Assert.Contains("已恢复 2 条", library.ToastText.Text);
    });

    // ── appa03-F007: batch organize keeps selection and order ─────────────────

    private static (long A, long B, long C) AddThreeTexts(EntryStore store)
    {
        var a = store.Append("oldest", "fixture", Noon);
        var b = store.Append("middle", "fixture", Noon.AddSeconds(1));
        var c = store.Append("newest", "fixture", Noon.AddSeconds(2));
        return (a.Id, b.Id, c.Id);
    }

    [Fact]
    public Task Pin_batch_preserves_selection_and_click_order() => ui.Run(() =>
    {
        using var bench = new Bench();
        var (a, b, _) = AddThreeTexts(bench.Store);
        var library = bench.Open();

        SelectRows(library, b, a);
        Click(library.PinButton);

        Assert.True(bench.Store.Get(a)!.IsPinned);
        Assert.True(bench.Store.Get(b)!.IsPinned);
        Assert.Contains("已置顶 2 条", library.ToastText.Text);
        AssertBatchSelectionKept(library, bench.Clipboard, [(b, "middle"), (a, "oldest")]);
    });

    [Fact]
    public Task Favorite_batch_preserves_selection_and_click_order() => ui.Run(() =>
    {
        using var bench = new Bench();
        var (a, b, _) = AddThreeTexts(bench.Store);
        var library = bench.Open();

        SelectRows(library, b, a);
        Click(library.FavoriteButton);

        Assert.True(bench.Store.Get(a)!.Favorite);
        Assert.True(bench.Store.Get(b)!.Favorite);
        Assert.Contains("已收藏 2 条", library.ToastText.Text);
        AssertBatchSelectionKept(library, bench.Clipboard, [(b, "middle"), (a, "oldest")]);
    });

    [Fact]
    public Task Add_tag_batch_preserves_selection_and_click_order() => ui.Run(() =>
    {
        using var bench = new Bench();
        var (a, b, _) = AddThreeTexts(bench.Store);
        var library = bench.Open();

        SelectRows(library, b, a);
        library.AddTagToSelection("work");

        Assert.Contains("work", bench.Store.TagsOf(a));
        Assert.Contains("work", bench.Store.TagsOf(b));
        Assert.Contains("已把「work」加到 2 条", library.ToastText.Text);
        AssertBatchSelectionKept(library, bench.Clipboard, [(b, "middle"), (a, "oldest")]);
    });

    [Fact]
    public Task Remove_tag_batch_preserves_selection_and_click_order() => ui.Run(() =>
    {
        using var bench = new Bench();
        var (a, b, _) = AddThreeTexts(bench.Store);
        bench.Store.AddTag(a, "work");
        bench.Store.AddTag(b, "work");
        var library = bench.Open();

        SelectRows(library, b, a);
        library.RemoveTagFromSelection("work");

        Assert.DoesNotContain("work", bench.Store.TagsOf(a));
        Assert.DoesNotContain("work", bench.Store.TagsOf(b));
        Assert.Contains("已从 2 条去掉「work」", library.ToastText.Text);
        AssertBatchSelectionKept(library, bench.Clipboard, [(b, "middle"), (a, "oldest")]);
    });

    [Fact]
    public Task Assign_group_and_ungroup_batches_preserve_selection_and_click_order() => ui.Run(() =>
    {
        using var bench = new Bench();
        var (a, b, _) = AddThreeTexts(bench.Store);
        var group = bench.Store.CreateGroup("工作");
        var library = bench.Open();

        SelectRows(library, b, a);
        library.AssignGroup(group);

        Assert.Equal(group, bench.Store.Get(a)!.GroupId);
        Assert.Equal(group, bench.Store.Get(b)!.GroupId);
        Assert.Contains("已把 2 条归入", library.ToastText.Text);
        AssertBatchSelectionKept(library, bench.Clipboard, [(b, "middle"), (a, "oldest")]);

        library.AssignGroup(null);
        Assert.Null(bench.Store.Get(a)!.GroupId);
        Assert.Null(bench.Store.Get(b)!.GroupId);
        Assert.Contains("已把 2 条移出分组", library.ToastText.Text);
        AssertBatchSelectionKept(library, bench.Clipboard, [(b, "middle"), (a, "oldest")]);
    });

    private static void InteractWithOwnedDialog(LibraryWindow library, Action<Window> act)
    {
        library.Dispatcher.InvokeAsync(new Action(() =>
        {
            var dialog = library.OwnedWindows.OfType<Window>().LastOrDefault()
                ?? throw new InvalidOperationException("the dialog did not open");
            try
            {
                act(dialog);
            }
            finally
            {
                if (dialog.IsVisible)
                {
                    dialog.Close();
                }
            }
        }), DispatcherPriority.ContextIdle);
    }

    private static void ClickNoteDialogButton(Window dialog, string? note, string label)
    {
        var panel = Assert.IsType<StackPanel>(dialog.Content);
        var box = panel.Children.OfType<TextBox>().Single();
        if (note is not null)
        {
            box.Text = note;
        }

        var buttons = panel.Children.OfType<StackPanel>().Single().Children.OfType<Button>().ToList();
        Click(buttons.Single(button => Equals(button.Content, label)));
    }

    [Fact]
    public Task Note_save_and_remove_batches_preserve_selection_and_click_order() => ui.Run(() =>
    {
        using var bench = new Bench();
        var (a, b, _) = AddThreeTexts(bench.Store);
        var library = bench.Open();

        SelectRows(library, b, a);
        InteractWithOwnedDialog(library, dialog => ClickNoteDialogButton(dialog, "batch note", "保存"));
        library.EditNoteSelection();

        Assert.Equal("batch note", bench.Store.Get(a)!.Note);
        Assert.Equal("batch note", bench.Store.Get(b)!.Note);
        Assert.Contains("已保存备注（2 条）", library.ToastText.Text);
        AssertBatchSelectionKept(library, bench.Clipboard, [(b, "middle"), (a, "oldest")]);

        InteractWithOwnedDialog(library, dialog => ClickNoteDialogButton(dialog, null, "删除备注"));
        library.EditNoteSelection();

        Assert.Null(bench.Store.Get(a)!.Note);
        Assert.Null(bench.Store.Get(b)!.Note);
        Assert.Contains("已删除备注", library.ToastText.Text);
        AssertBatchSelectionKept(library, bench.Clipboard, [(b, "middle"), (a, "oldest")]);
    });

    [Fact]
    public Task Single_selection_pin_and_favorite_still_work_without_changing_selection() => ui.Run(() =>
    {
        using var bench = new Bench();
        var (a, b, _) = AddThreeTexts(bench.Store);
        var library = bench.Open();

        SelectRows(library, a);
        Click(library.PinButton);

        Assert.True(bench.Store.Get(a)!.IsPinned);
        Assert.False(bench.Store.Get(b)!.IsPinned);
        Assert.Equal([a], library.EntryList.SelectedItems.OfType<EntryItem>().Select(item => item.Id));
        Assert.Contains("已置顶 1 条", library.ToastText.Text);

        Click(library.FavoriteButton);
        Assert.True(bench.Store.Get(a)!.Favorite);
        Assert.False(bench.Store.Get(b)!.Favorite);
        Assert.Equal([a], library.EntryList.SelectedItems.OfType<EntryItem>().Select(item => item.Id));
        Assert.Contains("已收藏 1 条", library.ToastText.Text);
    });

    // ── appa03-F006: locked originals keep their rows / accurate feedback ─────

    private static void ConfirmingDialog(
        LibraryWindow library, string title, Action<Window> prepare, string buttonLabel)
    {
        InteractWithOwnedDialog(library, dialog =>
        {
            Assert.Equal(title, dialog.Title);
            prepare(dialog);
            var button = Visuals<Button>(dialog).Single(candidate => Equals(candidate.Content, buttonLabel));
            Click(button);
        });
    }

    [Fact]
    public Task Clear_all_keeps_rows_whose_original_is_locked_reports_partial_and_retries() => ui.Run(() =>
    {
        using var bench = new Bench();
        var lockedPath = bench.WriteOriginal("locked.png");
        var freePath = bench.WriteOriginal("free.png");
        var favoritePath = bench.WriteOriginal("favorite.png");
        var locked = bench.Store.AppendImage("locked", [9], lockedPath, "fixture", Noon);
        var free = bench.Store.AppendImage("free", [9], freePath, "fixture", Noon.AddSeconds(1));
        // An image whose original path was already cleared (archived only).
        var archived = bench.Store.AppendImage("archived", [9], Path.Combine(bench.Folder.Path_, "gone.png"),
            "fixture", Noon.AddSeconds(2));
        bench.Store.ClearOriginal(archived.Id);
        var favorite = bench.Store.AppendImage("favorite", [9], favoritePath, "fixture", Noon.AddSeconds(3));
        bench.Store.SetFavorite(favorite.Id, true);
        var text = bench.Store.Append("plain text", "fixture", Noon.AddSeconds(4));
        var library = bench.Open();
        using (new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            ConfirmingDialog(library, "清空全部历史", _ => { }, "清空 4 条");
            library.AskClearAll();
        }

        Assert.False(File.Exists(freePath));
        Assert.True(File.Exists(lockedPath));
        Assert.True(File.Exists(favoritePath));
        Assert.Null(bench.Store.Get(free.Id));
        Assert.Null(bench.Store.Get(archived.Id));
        Assert.Null(bench.Store.Get(text.Id));
        Assert.NotNull(bench.Store.Get(locked.Id));
        Assert.NotNull(bench.Store.Get(favorite.Id));
        Assert.Equal(2, bench.Store.Count());

        Assert.True(library.DetailNotice.IsOpen);
        Assert.Equal(InfoBarSeverity.Danger, library.DetailNotice.Severity);
        Assert.Equal("部分记录未能删除", library.DetailNotice.Title);
        Assert.Contains("已删除 3 条", library.DetailNotice.Message);
        Assert.Contains("1 条的原图文件无法删除", library.DetailNotice.Message);
        Assert.Equal(Visibility.Collapsed, library.ToastHost.Visibility);

        // Unlocked retry removes the kept row and its original; the
        // protected favourite keeps both.
        ConfirmingDialog(library, "清空全部历史", _ => { }, "清空 1 条");
        library.AskClearAll();

        Assert.False(File.Exists(lockedPath));
        Assert.Null(bench.Store.Get(locked.Id));
        Assert.NotNull(bench.Store.Get(favorite.Id));
        Assert.True(File.Exists(favoritePath));
        Assert.Equal(1, bench.Store.Count());
        Assert.False(library.DetailNotice.IsOpen);
        Assert.Equal(Visibility.Visible, library.ToastHost.Visibility);
        Assert.Contains("已删除 1 条", library.ToastText.Text);
        Assert.Contains("保留 1 条受保护", library.ToastText.Text);
    });

    [Fact]
    public Task Delete_range_keeps_rows_whose_original_is_locked_reports_partial_and_retries() => ui.Run(() =>
    {
        using var bench = new Bench();
        var day = new DateTime(2026, 9, 25);
        var offset = TimeZoneInfo.Local.GetUtcOffset(day.AddHours(12));
        var inRange = new DateTimeOffset(day.AddHours(12), offset);
        var outsideRange = new DateTimeOffset(day.AddDays(-2).AddHours(12), offset);
        var lockedPath = bench.WriteOriginal("locked.png");
        var freePath = bench.WriteOriginal("free.png");
        var favoritePath = bench.WriteOriginal("favorite.png");
        var locked = bench.Store.AppendImage("locked", [9], lockedPath, "fixture", inRange);
        var free = bench.Store.AppendImage("free", [9], freePath, "fixture", inRange.AddMinutes(1));
        var text = bench.Store.Append("in range text", "fixture", inRange.AddMinutes(2));
        var favorite = bench.Store.AppendImage("favorite", [9], favoritePath, "fixture", inRange.AddMinutes(3));
        bench.Store.SetFavorite(favorite.Id, true);
        var archived = bench.Store.AppendImage("archived", [9], Path.Combine(bench.Folder.Path_, "gone.png"),
            "fixture", inRange.AddMinutes(4));
        bench.Store.ClearOriginal(archived.Id);
        var outside = bench.Store.Append("outside text", "fixture", outsideRange);
        var library = bench.Open();

        void PickDay(Window dialog)
        {
            var pickers = Visuals<DatePicker>(dialog).ToArray();
            Assert.Equal(2, pickers.Length);
            pickers[0].SelectedDate = day;
            pickers[1].SelectedDate = day;
        }

        using (new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            ConfirmingDialog(library, "按时间段删除", PickDay, "删除该时间段");
            library.AskDeleteRange();
        }

        Assert.False(File.Exists(freePath));
        Assert.True(File.Exists(lockedPath));
        Assert.True(File.Exists(favoritePath));
        Assert.Null(bench.Store.Get(free.Id));
        Assert.Null(bench.Store.Get(text.Id));
        Assert.Null(bench.Store.Get(archived.Id));
        Assert.NotNull(bench.Store.Get(locked.Id));
        Assert.NotNull(bench.Store.Get(favorite.Id));
        Assert.NotNull(bench.Store.Get(outside.Id));
        Assert.Equal(3, bench.Store.Count());

        Assert.True(library.DetailNotice.IsOpen);
        Assert.Equal(InfoBarSeverity.Danger, library.DetailNotice.Severity);
        Assert.Equal("部分记录未能删除", library.DetailNotice.Title);
        Assert.Contains("已删除 3 条", library.DetailNotice.Message);
        Assert.Contains("1 条的原图文件无法删除", library.DetailNotice.Message);
        Assert.Equal(Visibility.Collapsed, library.ToastHost.Visibility);

        ConfirmingDialog(library, "按时间段删除", PickDay, "删除该时间段");
        library.AskDeleteRange();

        Assert.False(File.Exists(lockedPath));
        Assert.Null(bench.Store.Get(locked.Id));
        Assert.NotNull(bench.Store.Get(favorite.Id));
        Assert.NotNull(bench.Store.Get(outside.Id));
        Assert.True(File.Exists(favoritePath));
        Assert.Equal(2, bench.Store.Count());
        Assert.False(library.DetailNotice.IsOpen);
        Assert.Equal(Visibility.Visible, library.ToastHost.Visibility);
        Assert.Contains("已删除该时间段", library.ToastText.Text);
        Assert.Contains("保留 1 条受保护", library.ToastText.Text);
    });
}
