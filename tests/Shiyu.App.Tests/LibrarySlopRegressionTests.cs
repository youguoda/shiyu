using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Shiyu.Core;

namespace Shiyu.App.Tests;

/// <summary>
/// Regressions for the Library/history-window audit group:
/// appa03-F001 (translation-log Shift+↑↓ extension stuck after one row),
/// appa03-F002 (F6 aim at a non-focusable DetailPane),
/// appa03-F003 (history image drag armed without press origin/threshold),
/// appa03-F008 (history copy of a Files entry copied the display label).
/// </summary>
[Collection(nameof(StaHost))]
public sealed class LibrarySlopRegressionTests(StaHost ui)
{
    private static readonly DateTimeOffset Noon = new(2026, 9, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly string NewLine = Environment.NewLine;
    private static readonly string BlankLine = Environment.NewLine + Environment.NewLine;

    private sealed class RecordingClipboard : IHistoryClipboard
    {
        public string? Text { get; private set; }
        public int Writes { get; private set; }

        public void Reset()
        {
            Text = null;
            Writes = 0;
        }

        public uint SequenceNumber() => 0;
        public bool SetText(string text, uint? expectedSequence = null)
        {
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

    private static ImageArchive TempImages() =>
        new(Path.Combine(Path.GetTempPath(), "shiyu-library-slop-" + Guid.NewGuid().ToString("N")));

    private static LibraryWindow NewLibrary(EntryStore store, IHistoryClipboard? clipboard = null) =>
        new(store, clipboard, TempImages(), _ => throw new InvalidOperationException(),
            new AppIconCache(store), () => new AppSettings())
        {
            ShowActivated = false,
            ShowInTaskbar = false,
        };

    private static void PressF6(Window window)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
            Environment.TickCount, Key.F6) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        (Keyboard.FocusedElement as UIElement ?? window).RaiseEvent(args);
    }

    private static EntryItem Row(Entry entry) => EntryItem.From(entry, null, _ => null, false, null);

    private static EntryItem TextRow(long id, string text) =>
        Row(new Entry(id, text, "fixture", Noon));

    private static EntryItem FilesRow(long id, params string[] paths) =>
        Row(new Entry(id, FileEntries.Label(paths, capped: false), "explorer", Noon)
        {
            Kind = EntryKind.Files,
            Files = paths,
        });

    private static EntryItem ImageRow(string? originalPath) =>
        Row(new Entry(9, "image", "fixture", Noon) { Kind = EntryKind.Image, OriginalPath = originalPath });

    // ── appa03-F001: translation-log Shift+↑↓ extension ─────────────────────

    [Fact]
    public void Translation_log_shift_down_extends_past_first_row_and_shift_up_reverses()
    {
        var (anchor, lead) = (-1, -1);

        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, selectedIndex: 0, step: 1, extend: true, count: 5);
        Assert.Equal((0, 1), (anchor, lead));
        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, selectedIndex: 0, step: 1, extend: true, count: 5);
        Assert.Equal((0, 2), (anchor, lead));
        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, selectedIndex: 0, step: 1, extend: true, count: 5);
        Assert.Equal((0, 3), (anchor, lead));

        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, selectedIndex: 0, step: -1, extend: true, count: 5);
        Assert.Equal((0, 2), (anchor, lead));
        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, selectedIndex: 0, step: -1, extend: true, count: 5);
        Assert.Equal((0, 1), (anchor, lead));
        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, selectedIndex: 0, step: -1, extend: true, count: 5);
        Assert.Equal((0, 0), (anchor, lead));
        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, selectedIndex: 0, step: -1, extend: true, count: 5);
        Assert.Equal((0, 0), (anchor, lead));
    }

    [Fact]
    public void Translation_log_plain_arrows_move_single_selection_and_anchor()
    {
        var (anchor, lead) = (0, 0);

        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, 0, step: 1, extend: false, count: 5);
        Assert.Equal((1, 1), (anchor, lead));
        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, 0, step: 1, extend: false, count: 5);
        Assert.Equal((2, 2), (anchor, lead));
        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, 0, step: 1, extend: false, count: 5);
        Assert.Equal((3, 3), (anchor, lead));

        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, 0, step: -1, extend: true, count: 5);
        Assert.Equal((3, 2), (anchor, lead));
        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, 0, step: 1, extend: false, count: 5);
        Assert.Equal((3, 3), (anchor, lead));
    }

    [Fact]
    public void Translation_log_shift_up_extends_from_lower_row_and_reverses()
    {
        var (anchor, lead) = (-1, -1);

        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, selectedIndex: 2, step: -1, extend: true, count: 5);
        Assert.Equal((2, 1), (anchor, lead));
        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, selectedIndex: 2, step: -1, extend: true, count: 5);
        Assert.Equal((2, 0), (anchor, lead));

        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, selectedIndex: 2, step: 1, extend: true, count: 5);
        Assert.Equal((2, 1), (anchor, lead));
        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, selectedIndex: 2, step: 1, extend: true, count: 5);
        Assert.Equal((2, 2), (anchor, lead));
    }

    [Fact]
    public Task Translation_log_selection_range_matches_real_listbox_multi_selection() => ui.Run(() =>
    {
        var list = new ListBox { SelectionMode = SelectionMode.Extended };
        for (var i = 0; i < 5; i++)
        {
            list.Items.Add(i);
        }

        list.SelectedIndex = 0;

        // WPF leaves SelectedIndex on the anchor while SelectedItems.Add grows:
        // that is why anchoring on SelectedIndex froze after the first step.
        list.SelectedItems.Add(list.Items[1]);
        Assert.Equal(0, list.SelectedIndex);
        Assert.Equal(2, list.SelectedItems.Count);

        var (anchor, lead) = (-1, -1);
        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, list.SelectedIndex, 1, extend: true, 5);
        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, list.SelectedIndex, 1, extend: true, 5);
        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, list.SelectedIndex, 1, extend: true, 5);
        TranslationLogSelection.Select(list, anchor, lead);
        Assert.Equal([0, 1, 2, 3], list.SelectedItems.Cast<int>().Order().ToArray());
        Assert.Equal((0, 3), TranslationLogSelection.Range(anchor, lead));

        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, list.SelectedIndex, -1, extend: true, 5);
        TranslationLogSelection.Select(list, anchor, lead);
        Assert.Equal([0, 1, 2], list.SelectedItems.Cast<int>().Order().ToArray());

        // Plain arrow collapses the range and moves from the lead (2 → 3).
        list.SelectedIndex = 0;
        (anchor, lead) = TranslationLogSelection.Move(anchor, lead, list.SelectedIndex, 1, extend: false, 5);
        TranslationLogSelection.Select(list, anchor, lead);
        Assert.Equal([3], list.SelectedItems.Cast<int>().ToArray());
        Assert.Equal((3, 3), (anchor, lead));
    });

    // ── appa03-F002: F6 region cycle ────────────────────────────────────────

    [Theory]
    [InlineData(true, false, true, false, "List")]
    [InlineData(false, true, true, false, "Detail")]
    [InlineData(false, true, false, false, "Search")]
    [InlineData(false, false, true, true, "Search")]
    [InlineData(false, false, false, true, "Search")]
    [InlineData(false, false, true, false, "Detail")]
    [InlineData(false, false, false, false, "Search")]
    public void F6_region_cycle_decides_next_stop_for_wide_and_narrow_layouts(
        bool inSearch, bool inList, bool detailVisible, bool inDetail, string expected)
    {
        Assert.Equal(expected,
            FocusRegionCycle.Next(inSearch, inList, detailVisible, inDetail).ToString());
    }

    [Fact]
    public Task F6_cycles_from_search_to_list_to_detail_to_search_and_back_from_detail_content() => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        store.Append("alpha", "fixture", Noon);
        store.Append("beta", "fixture", Noon.AddSeconds(1));
        var library = NewLibrary(store);
        ShowOffscreen(library);
        try
        {
            Assert.Equal(Visibility.Visible, library.DetailPane.Visibility);
            Assert.True(library.DetailPane.Focusable);
            Assert.False(KeyboardNavigation.GetIsTabStop(library.DetailPane));

            Assert.True(library.SearchBox.Focus());
            Assert.Same(library.SearchBox, Keyboard.FocusedElement);
            PressF6(library);
            Assert.Same(library.EntryList, Keyboard.FocusedElement);
            PressF6(library);
            Assert.Same(library.DetailPane, Keyboard.FocusedElement);
            PressF6(library);
            Assert.Same(library.SearchBox, Keyboard.FocusedElement);

            // F6 from a real control inside the detail pane returns to search too.
            library.EntryList.SelectedIndex = 0;
            library.UpdateLayout();
            var body = library.DetailBody.Children.OfType<TextBox>().First();
            Assert.True(body.Focus());
            Assert.True(library.DetailPane.IsKeyboardFocusWithin);
            PressF6(library);
            Assert.Same(library.SearchBox, Keyboard.FocusedElement);
        }
        finally
        {
            library.Close();
        }
    });

    [Fact]
    public Task F6_skips_the_hidden_detail_pane_in_narrow_layout() => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        store.Append("alpha", "fixture", Noon);
        var library = NewLibrary(store);
        library.Width = 720;
        library.Height = 480;
        ShowOffscreen(library);
        try
        {
            Assert.Equal(Visibility.Collapsed, library.DetailPane.Visibility);

            Assert.True(library.SearchBox.Focus());
            PressF6(library);
            Assert.Same(library.EntryList, Keyboard.FocusedElement);
            PressF6(library);
            Assert.Same(library.SearchBox, Keyboard.FocusedElement);
        }
        finally
        {
            library.Close();
        }
    });

    // ── appa03-F003: image-row drag origin and threshold ────────────────────

    [Fact]
    public void Image_drag_starts_only_after_the_press_moves_beyond_the_system_threshold_once()
    {
        var file = Path.GetTempFileName();
        try
        {
            var item = ImageRow(file);
            Assert.True(item.CanDrag);
            var drag = new HistoryDrag();
            var origin = new Point(10, 10);

            drag.Press(origin, item, grip: true, clickCount: 1, modifiers: ModifierKeys.None);
            Assert.True(drag.Armed);

            var under = new Point(
                origin.X + Math.Max(0, SystemParameters.MinimumHorizontalDragDistance - 1),
                origin.Y + Math.Max(0, SystemParameters.MinimumVerticalDragDistance - 1));
            Assert.Null(drag.Move(pressed: true, under));
            Assert.True(drag.Armed);

            var past = new Point(origin.X + SystemParameters.MinimumHorizontalDragDistance + 1, origin.Y);
            Assert.Same(item, drag.Move(pressed: true, past));
            Assert.False(drag.Armed);
            Assert.Null(drag.Move(pressed: true, new Point(past.X + 40, past.Y)));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Image_drag_ignores_whitespace_checkbox_modifiers_and_non_draggable_rows()
    {
        var file = Path.GetTempFileName();
        try
        {
            var item = ImageRow(file);

            var notGrip = new HistoryDrag();
            notGrip.Press(new Point(10, 10), item, grip: false, clickCount: 1, modifiers: ModifierKeys.None);
            Assert.False(notGrip.Armed);
            Assert.Null(notGrip.Move(pressed: true, new Point(100, 100)));

            var noRow = new HistoryDrag();
            noRow.Press(new Point(10, 10), row: null, grip: true, clickCount: 1, modifiers: ModifierKeys.None);
            Assert.False(noRow.Armed);

            var doubleClick = new HistoryDrag();
            doubleClick.Press(new Point(10, 10), item, grip: true, clickCount: 2, modifiers: ModifierKeys.None);
            Assert.False(doubleClick.Armed);

            var modified = new HistoryDrag();
            modified.Press(new Point(10, 10), item, grip: true, clickCount: 1, modifiers: ModifierKeys.Control);
            Assert.False(modified.Armed);

            var missing = ImageRow(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".png"));
            Assert.False(missing.CanDrag);
            var gone = new HistoryDrag();
            gone.Press(new Point(10, 10), missing, grip: true, clickCount: 1, modifiers: ModifierKeys.None);
            Assert.False(gone.Armed);

            var released = new HistoryDrag();
            released.Press(new Point(10, 10), item, grip: true, clickCount: 1, modifiers: ModifierKeys.None);
            released.Release();
            Assert.False(released.Armed);
            Assert.Null(released.Move(pressed: true, new Point(100, 100)));

            var buttonUp = new HistoryDrag();
            buttonUp.Press(new Point(10, 10), item, grip: true, clickCount: 1, modifiers: ModifierKeys.None);
            Assert.Null(buttonUp.Move(pressed: false, new Point(100, 100)));
            Assert.False(buttonUp.Armed);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Image_drag_rearms_on_the_next_press_but_a_deleted_original_does_not_drag()
    {
        var file = Path.GetTempFileName();
        try
        {
            var item = ImageRow(file);
            var drag = new HistoryDrag();

            drag.Press(new Point(10, 10), item, grip: true, clickCount: 1, modifiers: ModifierKeys.None);
            Assert.Same(item, drag.Move(pressed: true, new Point(100, 100)));
            Assert.False(drag.Armed);

            drag.Press(new Point(10, 10), item, grip: true, clickCount: 1, modifiers: ModifierKeys.None);
            Assert.True(drag.Armed);
            Assert.Null(drag.Move(pressed: true, new Point(11, 11)));
            Assert.True(drag.Armed);
            Assert.Same(item, drag.Move(pressed: true, new Point(100, 100)));
            Assert.False(drag.Armed);

            File.Delete(file);
            drag.Press(new Point(10, 10), item, grip: true, clickCount: 1, modifiers: ModifierKeys.None);
            Assert.False(drag.Armed);
            Assert.Null(drag.Move(pressed: true, new Point(100, 100)));
            Assert.False(drag.Armed);
        }
        finally
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    // ── appa03-F008: history copy of file entries ───────────────────────────

    [Fact]
    public void History_copy_of_a_file_entry_uses_its_stored_paths_not_the_display_label()
    {
        var paths = new[] { @"C:\docs\a.pdf", @"C:\docs\b.txt" };
        var item = FilesRow(1, paths);
        Assert.Equal("a.pdf 等 2 项", item.Text);
        Assert.Equal(paths, item.Files);

        var copy = HistoryCopy.Payload([item]);
        Assert.Equal(1, copy.Included);
        Assert.Equal(0, copy.SkippedImages);
        Assert.True(copy.HasFiles);
        Assert.Equal(string.Join(NewLine, paths), copy.Text);
        Assert.DoesNotContain("等 2 项", copy.Text);
    }

    [Fact]
    public void History_copy_of_a_mixed_selection_keeps_text_and_expands_file_paths_while_skipping_images()
    {
        var text = TextRow(2, "plain text");
        var files = FilesRow(3, @"C:\one\x.log", @"C:\two\y.log");
        var image = ImageRow(null);

        var copy = HistoryCopy.Payload([text, image, files]);

        Assert.Equal(2, copy.Included);
        Assert.Equal(1, copy.SkippedImages);
        Assert.True(copy.HasFiles);
        Assert.Equal("plain text" + BlankLine + @"C:\one\x.log" + NewLine + @"C:\two\y.log", copy.Text);
        Assert.DoesNotContain("x.log 等 2 项", copy.Text);
    }

    [Fact]
    public void History_copy_of_text_only_selection_is_unchanged_and_images_are_skipped()
    {
        var first = TextRow(4, "first");
        var second = TextRow(5, "second");

        var copy = HistoryCopy.Payload([first, second]);
        Assert.Equal("first" + BlankLine + "second", copy.Text);
        Assert.Equal(2, copy.Included);
        Assert.Equal(0, copy.SkippedImages);
        Assert.False(copy.HasFiles);

        var images = HistoryCopy.Payload([ImageRow(null), ImageRow(null)]);
        Assert.Equal(0, images.Included);
        Assert.Equal(2, images.SkippedImages);
        Assert.Equal(string.Empty, images.Text);

        var emptyFiles = HistoryCopy.Payload([FilesRow(6)]);
        Assert.Equal(0, emptyFiles.Included);
        Assert.False(emptyFiles.HasFiles);
    }

    [Fact]
    public void EntryItem_carries_file_paths_from_the_entry_and_no_paths_for_text()
    {
        var paths = new[] { @"C:\docs\a.pdf", @"C:\docs\b.txt" };
        var files = new Entry(7, FileEntries.Label(paths, capped: false), "explorer", Noon)
        {
            Kind = EntryKind.Files,
            Files = paths,
        };
        Assert.Equal(paths, Row(files).Files);
        Assert.Empty(TextRow(8, "text").Files);
    }

    [Fact]
    public Task History_window_copy_writes_file_paths_and_mixed_selection_paths() => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        var text = store.Append("keep this text", "fixture", Noon);
        var files = store.AppendFiles([@"C:\docs\a.pdf", @"C:\docs\b.txt"], "explorer", Noon.AddSeconds(1));
        Assert.Equal("a.pdf 等 2 项", files.Text);

        var clipboard = new RecordingClipboard();
        var library = NewLibrary(store, clipboard);
        ShowOffscreen(library);
        try
        {
            var rows = library.EntryList.Items.OfType<EntryItem>().ToList();
            var fileRow = Assert.Single(rows, row => row.Id == files.Id);
            var textRow = Assert.Single(rows, row => row.Id == text.Id);

            library.EntryList.SelectedItem = fileRow;
            library.UpdateLayout();
            library.CopyButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            Assert.Equal(1, clipboard.Writes);
            Assert.Equal(@"C:\docs\a.pdf" + NewLine + @"C:\docs\b.txt", clipboard.Text);
            Assert.DoesNotContain("等 2 项", clipboard.Text);

            clipboard.Reset();
            library.EntryList.SelectedItems.Clear();
            library.EntryList.SelectedItems.Add(textRow);
            library.EntryList.SelectedItems.Add(fileRow);
            library.CopyButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            Assert.Equal(1, clipboard.Writes);
            Assert.Equal("keep this text" + BlankLine + @"C:\docs\a.pdf" + NewLine + @"C:\docs\b.txt", clipboard.Text);
            Assert.DoesNotContain("等 2 项", clipboard.Text);
        }
        finally
        {
            library.Close();
        }
    });
}
