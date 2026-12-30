using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App.Tests;

/// <summary>
/// O-36's image-original half: the render path reads the shared
/// <see cref="FileExistenceCache"/> instead of probing the disk, and the
/// background verdict lands in the card in place so the tray and the preview
/// header follow it.
/// </summary>
[Collection(nameof(StaHost))]
public sealed class FileProbeWiringTests(StaHost ui)
{
    private sealed class NoInput : IHistoryClipboard, ICapturePlatform
    {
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
        public bool SetText(string text, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetRich(string text, string? html, string? rtf, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetImage(byte[] png, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetFiles(IReadOnlyList<string> paths, uint? expectedSequence = null) => throw new InvalidOperationException();
    }

    private static Entry Image(string path)
        => new(1, "picture", null, DateTimeOffset.UtcNow) { Kind = EntryKind.Image, OriginalPath = path };

    private static EntryItem Item(Entry entry, FileExistenceCache? cache)
        => EntryItem.From(entry, null, _ => null, showIcon: false, query: null, cache);

    [Fact]
    public void An_unknown_image_original_renders_as_draggable_when_the_list_row_is_built()
    {
        var (cache, _) = Cache();
        var missingOnDisk = Path.Combine(Path.GetTempPath(), $"shiyu-missing-{Guid.NewGuid():N}.png");

        // No verdict yet: the row trusts the cache's "unknown renders alive"
        // rule and never asks the disk while the list is being built.
        var item = Item(Image(missingOnDisk), cache);

        Assert.Null(cache.Lookup(missingOnDisk));
        Assert.False(File.Exists(missingOnDisk));
        Assert.True(item.CanDrag);
    }

    [Fact]
    public void The_three_cache_states_map_to_the_drag_flag_without_touching_the_disk()
    {
        var (cache, _) = Cache();
        var path = Path.Combine(Path.GetTempPath(), $"shiyu-live-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, [1, 2, 3]);
        try
        {
            // Unknown: allowed (renders as alive).
            Assert.True(Item(Image(path), cache).CanDrag);

            // A fresh present verdict: allowed.
            cache.Record(path, exists: true, isDirectory: false);
            Assert.True(Item(Image(path), cache).CanDrag);

            // A fresh missing verdict — the file may still be on disk from the
            // row's point of view is irrelevant: the cache wins, no disk read.
            cache.Record(path, exists: false, isDirectory: false);
            Assert.False(Item(Image(path), cache).CanDrag);
            Assert.True(File.Exists(path));

            // Expiring the verdict returns to "unknown renders alive".
            cache.Invalidate(path);
            Assert.True(Item(Image(path), cache).CanDrag);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_row_without_an_original_path_cannot_be_dragged()
    {
        var (cache, _) = Cache();

        Assert.False(Item(Image(string.Empty), cache).CanDrag);
        Assert.False(Item(new Entry(2, "text", null, DateTimeOffset.UtcNow), cache).CanDrag);
    }

    [Fact]
    public void The_card_announces_a_background_verdict_so_the_tray_and_preview_follow_it()
    {
        var card = new BarCard { Id = 1, Kind = EntryKind.Image, Text = "picture", HasOriginal = true };
        var changed = new List<string?>();
        ((INotifyPropertyChanged)card).PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        card.HasOriginal = false;

        Assert.Equal([nameof(BarCard.HasOriginal)], changed);
        Assert.False(card.HasOriginal);

        // A second assignment of the same value is silent.
        changed.Clear();
        card.HasOriginal = false;
        Assert.Empty(changed);
    }

    [Fact]
    public Task A_background_verdict_updates_the_actions_a_card_offers() => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        var io = new NoInput();
        var bar = new BarWindow(store, new AppIconCache(store), io, new SelectionCapture(io), new(), new FileTypeIcons());
        try
        {
            var card = new BarCard { Id = 1, Kind = EntryKind.Image, Text = "picture", HasOriginal = true };
            var withOriginal = bar.ActionsFor(card);
            Assert.Contains("open", withOriginal);
            Assert.Contains("locate", withOriginal);

            // What the background probe does: flip the card in place.
            card.HasOriginal = false;
            var withoutOriginal = bar.ActionsFor(card);
            Assert.DoesNotContain("open", withoutOriginal);
            Assert.DoesNotContain("locate", withoutOriginal);
            Assert.Contains("copy", withoutOriginal);
        }
        finally
        {
            bar.Close();
        }
    });

    [Fact]
    public void The_card_container_rebuilds_its_tray_for_the_same_changes_as_protection()
    {
        Assert.True(BarCardContainer.RebuildsTray(nameof(BarCard.HasOriginal)));
        Assert.True(BarCardContainer.RebuildsTray(nameof(BarCard.ProtectionVisibility)));
        Assert.False(BarCardContainer.RebuildsTray(nameof(BarCard.RowKeyText)));
        Assert.False(BarCardContainer.RebuildsTray(nameof(BarCard.Thumbnail)));
        Assert.False(BarCardContainer.RebuildsTray(null));
    }

    [Fact]
    public Task A_card_container_reconfigures_the_tray_when_has_original_flips() => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        var io = new NoInput();
        var bar = new BarWindow(store, new AppIconCache(store), io, new SelectionCapture(io), new(), new FileTypeIcons());
        try
        {
            var template = Assert.IsType<DataTemplate>(bar.Resources["CardTemplate"]);
            var card = new BarCard { Id = 7, Kind = EntryKind.Image, Text = "picture", HasOriginal = true };
            var host = new ContentPresenter { Content = card, ContentTemplate = template };
            StaHost.Layout(host, 300);

            var tray = Assert.Single(StaHost.Visuals<ActionTray>(host));
            tray.Configure(card, bar.ActionsFor(card));
            tray.Open();
            // With the original present the tray offers open/locate, folded
            // into the "more" button once the strip overflows eight slots.
            var before = string.Join(" | ", ButtonTooltips(tray));
            Assert.Contains("打开", before);
            Assert.Contains("定位", before);

            // What OnCardChanged -> PrepareTray -> tray.Configure does when
            // the backfill flips the card: drop the built buttons and rebuild
            // them from the actions the card can honour now.
            card.HasOriginal = false;
            Assert.True(BarCardContainer.RebuildsTray(nameof(BarCard.HasOriginal)));
            tray.Configure(card, bar.ActionsFor(card));
            tray.Open();
            var after = string.Join(" | ", ButtonTooltips(tray));
            Assert.DoesNotContain("打开", after);
            Assert.DoesNotContain("定位", after);
            Assert.Contains("复制", after);
        }
        finally
        {
            bar.Close();
        }
    });

    [Fact]
    public void The_preview_header_shows_the_missing_original_note_and_corrects_it_back()
    {
        var card = new BarCard { Id = 1, Kind = EntryKind.Image, Text = "picture", KindText = "图片 · 800×500", HasOriginal = true };

        Assert.Equal("图片 · 800×500", PreviewWindow.KindHeader(card));

        card.HasOriginal = false;
        Assert.Equal("图片 · 800×500 · 原图已不在，这是缩略图", PreviewWindow.KindHeader(card));

        card.HasOriginal = true;
        Assert.Equal("图片 · 800×500", PreviewWindow.KindHeader(card));

        // Non-image kinds never get the note, whatever the flag says.
        var text = new BarCard { Id = 2, Kind = EntryKind.Text, Text = "word", KindText = "链接", HasOriginal = false };
        Assert.Equal("链接", PreviewWindow.KindHeader(text));
    }

    [Fact]
    public Task The_preview_header_follows_a_background_verdict() => ui.Run(() =>
    {
        var panel = new PreviewWindow(new FileTypeIcons(), new FileExistenceCache()) { TryReservePin = () => true };
        try
        {
            var card = new BarCard { Id = 3, Kind = EntryKind.Image, Text = "picture", KindText = "图片 · 640×480", HasOriginal = true };

            panel.ApplyOriginalVerdict(card, exists: false);
            Assert.Equal("图片 · 640×480 · 原图已不在，这是缩略图", panel.KindText.Text);
            Assert.False(card.HasOriginal);

            panel.ApplyOriginalVerdict(card, exists: true);
            Assert.Equal("图片 · 640×480", panel.KindText.Text);
            Assert.True(card.HasOriginal);
        }
        finally
        {
            panel.Close();
        }
    });

    private static List<string> ButtonTooltips(ActionTray tray)
        => StaHost.Visuals<Button>(tray).Select(button => button.ToolTip?.ToString() ?? string.Empty).ToList();

    private static (FileExistenceCache Cache, Clock Time) Cache()
    {
        var time = new Clock();
        return (new FileExistenceCache(TimeSpan.FromSeconds(15), time.Get), time);
    }

    private sealed class Clock
    {
        public long Now = 1_000;

        public long Get() => Now;
    }
}
