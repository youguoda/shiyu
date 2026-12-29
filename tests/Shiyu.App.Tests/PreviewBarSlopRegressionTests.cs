using System.Windows;
using System.Windows.Controls;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App.Tests;

[Collection(nameof(StaHost))]
public sealed class PreviewBarSlopRegressionTests(StaHost ui)
{
    private static Entry FilesEntry(params string[] paths)
        => new(1, FileEntries.Label(paths, capped: false), null, DateTimeOffset.UnixEpoch)
        {
            Kind = EntryKind.Files,
            Files = paths,
        };

    // Only clipboard writes are expected here; input/capture paths stay unreachable.
    private sealed class RecordingClipboard : IHistoryClipboard, ICapturePlatform
    {
        public string? Text { get; private set; }
        public uint SequenceNumber() => throw new InvalidOperationException();
        public uint ClipboardSequenceNumber() => throw new InvalidOperationException();
        public string? ReadClipboardText() => throw new InvalidOperationException();
        public bool WriteClipboardText(string? text, uint? expectedSequence = null) => throw new InvalidOperationException();
        public ClipboardBackup? Backup() => throw new InvalidOperationException();
        public bool Restore(ClipboardBackup backup, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool OwnsClipboard() => throw new InvalidOperationException();
        public void SendCopyKeystroke() => throw new InvalidOperationException();
        public void SendPasteKeystroke() => throw new InvalidOperationException();
        public bool ModifiersHeld() => throw new InvalidOperationException();
        public void Wait(TimeSpan duration) => throw new InvalidOperationException();
        public bool SetText(string text, uint? expectedSequence = null)
        {
            Text = text;
            return true;
        }
        public bool SetRich(string text, string? html, string? rtf, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetImage(byte[] png, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetFiles(IReadOnlyList<string> paths, uint? expectedSequence = null) => throw new InvalidOperationException();
    }

    [Fact]
    public void Files_tray_folds_open_and_locate_into_a_trailing_more_before_delete()
    {
        var actions = HoverActions.AvailableFor(HoverActions.All, EntryKind.Files, hasOriginal: false);

        Assert.Equal(
            ["copy", "paste", "pin", "favorite", "note", "group", ActionTray.MoreId, "delete"],
            ActionTray.VisibleActions(actions));
    }

    [Fact]
    public void Image_tray_with_original_folds_before_delete()
    {
        var actions = HoverActions.AvailableFor(HoverActions.All, EntryKind.Image, hasOriginal: true);

        Assert.Equal(
            ["copy", "paste", "ocr", "pin", "favorite", "note", "group", ActionTray.MoreId, "delete"],
            ActionTray.VisibleActions(actions));
    }

    [Fact]
    public void Overflow_without_delete_keeps_more_at_the_tail()
    {
        var actions = HoverActions.AvailableFor(
            HoverActions.All, EntryKind.Image, hasOriginal: true, deleteProtected: true);

        Assert.Equal(
            ["copy", "paste", "ocr", "pin", "favorite", "note", "group", ActionTray.MoreId],
            ActionTray.VisibleActions(actions));
    }

    [Fact]
    public void Non_overflowing_tray_and_reordered_actions_keep_their_order()
    {
        var text = HoverActions.AvailableFor(HoverActions.All, EntryKind.Text, hasOriginal: false);
        Assert.DoesNotContain(ActionTray.MoreId, ActionTray.VisibleActions(text));
        Assert.Equal(["copy", "paste", "plain", "pin", "favorite", "note", "group", "delete"],
            ActionTray.VisibleActions(text));

        var reordered = new[] { "open", "copy", "locate", "pin", "favorite", "note", "group", "paste", "delete" };
        Assert.Equal(["copy", "pin", "favorite", "note", "group", "paste", ActionTray.MoreId, "delete"],
            ActionTray.VisibleActions(reordered));
    }

    [Fact]
    public Task Rendered_overflow_tray_places_more_before_the_delete_divider() => ui.Run(() =>
    {
        var card = new BarCard { Id = 1, Kind = EntryKind.Files, Text = "a.txt", Files = [@"C:\a.txt"] };
        var actions = HoverActions.AvailableFor(HoverActions.All, EntryKind.Files, hasOriginal: false);
        var tray = new ActionTray { DataContext = card };
        tray.Configure(card, actions);
        tray.Open();
        StaHost.Layout(tray, 600);

        var row = Assert.Single(tray.Children.OfType<StackPanel>());
        var buttons = row.Children.OfType<Button>().ToArray();
        Assert.Equal(
            ["复制", "粘贴", "置顶", "收藏", "备注", "归组", "更多", "删除"],
            buttons.Select(button => LabelOf(button)).ToArray());
        var delete = Array.FindIndex(row.Children.Cast<UIElement>().ToArray(),
            child => child is Button button && LabelOf(button) == "删除");
        Assert.IsType<Border>(row.Children[delete - 1]);
        Assert.Contains("打开 / 定位", buttons.Single(button => LabelOf(button) == "更多").ToolTip?.ToString());

        static string LabelOf(Button button)
            => button.ToolTip?.ToString()?.Split('（')[0] ?? string.Empty;
    });

    [Fact]
    public void Workbench_copy_uses_stored_file_paths_not_the_display_label()
    {
        var files = FilesEntry(@"C:\docs\report.pdf", @"C:\docs\notes.txt");
        var copied = BarWindow.WorkbenchCopyText(files, "report.pdf 等 2 项");

        Assert.Equal(string.Join(Environment.NewLine, files.Files), copied);
        Assert.DoesNotContain("report.pdf 等 2 项", copied);
        Assert.Null(BarWindow.WorkbenchCopyText(FilesEntry(), "空文件列表"));
        Assert.Equal("draft text", BarWindow.WorkbenchCopyText(null, "draft text"));
        Assert.Equal("draft text", BarWindow.WorkbenchCopyText(
            new Entry(2, "text", null, DateTimeOffset.UnixEpoch), "draft text"));
    }

    [Fact]
    public void Workbench_path_resolution_uses_the_first_alive_stored_path_and_keeps_text_drafts()
    {
        var root = Directory.CreateTempSubdirectory("shiyu-workbench-");
        try
        {
            var file = Path.Combine(root.FullName, "report.pdf");
            var other = Path.Combine(root.FullName, "other.pdf");
            var folder = Path.Combine(root.FullName, "folder");
            var missing = Path.Combine(root.FullName, "missing.txt");
            File.WriteAllText(file, "x");
            File.WriteAllText(other, "y");
            Directory.CreateDirectory(folder);

            var files = FilesEntry(missing, folder, file);
            Assert.Equal(folder, BarWindow.WorkbenchPath(files, files.Text));
            Assert.Equal(file, BarWindow.WorkbenchPath(FilesEntry(missing, file), files.Text));
            Assert.Equal(folder, BarWindow.WorkbenchPath(FilesEntry(folder), files.Text));
            Assert.Equal(folder, BarWindow.WorkbenchPath(FilesEntry(folder), other));
            Assert.Null(BarWindow.WorkbenchPath(FilesEntry(missing), files.Text));

            var text = new Entry(3, "not a path", null, DateTimeOffset.UnixEpoch);
            Assert.Equal(file, BarWindow.WorkbenchPath(text, file));
            Assert.Null(BarWindow.WorkbenchPath(text, missing));
            Assert.Equal(file, BarWindow.WorkbenchPath(null, file));
            Assert.Null(BarWindow.WorkbenchPath(null, missing));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public Task Workbench_copy_action_puts_stored_file_paths_on_the_clipboard() => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        var io = new RecordingClipboard();
        var bar = new BarWindow(store, new AppIconCache(store), io, new SelectionCapture(io),
            new AppSettings(), new FileTypeIcons());
        try
        {
            var files = store.AppendFiles([@"C:\docs\report.pdf", @"C:\docs\notes.txt"], "Explorer",
                DateTimeOffset.UnixEpoch);
            Assert.Equal("report.pdf 等 2 项", files.Text);

            bar.RunWorkbenchAction("copy", files.Id, files.Text);
            Assert.Equal(string.Join(Environment.NewLine, files.Files), io.Text);

            var text = store.Append("draft copy", "fixture", DateTimeOffset.UnixEpoch);
            bar.RunWorkbenchAction("copy", text.Id, "edited draft");
            Assert.Equal("edited draft", io.Text);
        }
        finally { bar.Close(); }
    });

    [Fact]
    public void Drag_filter_keeps_alive_files_and_directories_in_order()
    {
        var root = Directory.CreateTempSubdirectory("shiyu-drag-");
        try
        {
            var file = Path.Combine(root.FullName, "report.pdf");
            var folder = Path.Combine(root.FullName, "folder");
            var missing = Path.Combine(root.FullName, "missing.txt");
            File.WriteAllText(file, "x");
            Directory.CreateDirectory(folder);

            Assert.Equal([folder], BarWindow.DraggedFiles([folder]));
            Assert.Equal([folder, file], BarWindow.DraggedFiles([folder, missing, file]));
            Assert.Empty(BarWindow.DraggedFiles([missing]));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public Task Colour_workbench_is_read_only_and_uses_separate_swatch_and_text_rows()
    {
        var colour = new BarCard { Id = 1, Kind = EntryKind.Text, Text = "#1E90FF", Subtype = EntrySubtype.Color };
        Assert.Equal(PreviewWindow.WorkbenchBody.Colour, PreviewWindow.BodyFor(colour));
        Assert.Equal(PreviewWindow.WorkbenchBody.Editing,
            PreviewWindow.BodyFor(new BarCard { Id = 2, Kind = EntryKind.Text, Text = "plain" }));
        Assert.Equal(PreviewWindow.WorkbenchBody.Reading,
            PreviewWindow.BodyFor(new BarCard { Id = 3, Kind = EntryKind.Files, Text = "a.txt" }));
        Assert.Equal(PreviewWindow.WorkbenchBody.Reading,
            PreviewWindow.BodyFor(new BarCard { Id = 4, Kind = EntryKind.Image, Text = "image" }));
        Assert.Equal(PreviewWindow.WorkbenchBody.Reading, PreviewWindow.BodyFor(null));

        return ui.Run(() =>
        {
            var window = new PreviewWindow(new FileTypeIcons(), new FileExistenceCache())
            {
                TryReservePin = () => true,
            };
            try
            {
                Assert.Equal(0, Grid.GetRow(window.SwatchHost));
                Assert.Equal(1, Grid.GetRow(window.SwatchValueHost));
                Assert.Equal(1, Grid.GetRow(window.EditHost));
                Assert.NotEqual(Grid.GetRow(window.SwatchHost), Grid.GetRow(window.EditHost));
                Assert.False(window.WorkbenchDragStarts(window.SwatchHost));
                Assert.False(window.WorkbenchDragStarts(window.SwatchText));
                Assert.False(window.WorkbenchDragStarts(window.SwatchValueHost));
                Assert.False(window.WorkbenchDragStarts(window.EditHost));
                Assert.True(window.WorkbenchDragStarts(window.TextBody));

                window.ApplyWorkbenchBody(colour);
                Assert.Equal(Visibility.Visible, window.SwatchHost.Visibility);
                Assert.Equal(Visibility.Visible, window.SwatchValueHost.Visibility);
                Assert.Equal("#1E90FF", window.SwatchText.Text);
                Assert.Equal(Visibility.Collapsed, window.EditHost.Visibility);
                Assert.False(window.WorkbenchDragStarts(window.SwatchHost));
                Assert.False(window.WorkbenchDragStarts(window.SwatchText));
                CheckNoOverlap(window);

                window.ApplyWorkbenchBody(new BarCard { Id = 2, Kind = EntryKind.Text, Text = "plain text" });
                Assert.Equal(Visibility.Visible, window.EditHost.Visibility);
                Assert.Equal("plain text", window.EditHost.Text);
                Assert.Equal(Visibility.Collapsed, window.SwatchHost.Visibility);
                Assert.Equal(Visibility.Collapsed, window.SwatchValueHost.Visibility);
                Assert.Equal(string.Empty, window.SwatchText.Text);
                Assert.Null(window.SwatchHost.Background);
                Assert.False(window.WorkbenchDragStarts(window.EditHost));

                window.ApplyWorkbenchBody(new BarCard { Id = 3, Kind = EntryKind.Files, Text = "a.txt" });
                Assert.Equal(Visibility.Collapsed, window.EditHost.Visibility);
                Assert.Equal(Visibility.Collapsed, window.SwatchHost.Visibility);
                Assert.Equal(Visibility.Collapsed, window.SwatchValueHost.Visibility);
                Assert.Equal(string.Empty, window.EditHost.Text);
            }
            finally { window.Close(); }

            static void CheckNoOverlap(PreviewWindow window)
            {
                window.Root.Measure(new Size(360, 240));
                window.Root.Arrange(new Rect(0, 0, 360, 240));
                window.Root.UpdateLayout();
                var swatch = window.SwatchHost.TransformToAncestor(window.Root)
                    .TransformBounds(new Rect(window.SwatchHost.RenderSize));
                var value = window.SwatchValueHost.TransformToAncestor(window.Root)
                    .TransformBounds(new Rect(window.SwatchValueHost.RenderSize));
                Assert.True(swatch.Height > 0 && value.Height > 0);
                Assert.True(swatch.Bottom <= value.Top + 0.5,
                    $"swatch {swatch} overlaps value {value}");
            }
        });
    }
}
